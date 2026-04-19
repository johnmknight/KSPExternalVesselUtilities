using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using KSPEVU.Mqtt;
using UnityEngine;

namespace KSPEVU.Export
{
    /// <summary>
    /// Watches the active vessel and keeps an exported glTF in sync.
    ///
    /// Hooks KSP's GameEvents for vessel-change and part-modification
    /// events. On each event, snapshots the vessel on the main thread
    /// (required — Unity APIs are main-thread only), computes a
    /// structural hash (content-addressable key), and dispatches the
    /// heavy glTF serialisation + file I/O to a background task so
    /// Unity's frame timing isn't hurt by it.
    ///
    /// Emits <c>{prefix}/ready</c> MQTT notifications (retained) on
    /// completion, regardless of whether the file was freshly exported
    /// or reused from cache. Consumer sees the same shape either way.
    /// </summary>
    public class VesselExporter : IDisposable
    {
        private readonly Settings _settings;
        private readonly MqttBridge _bridge;
        private readonly CacheIndex _index;
        private readonly string _cacheDir;
        private readonly MonoBehaviour _host;  // for StartCoroutine

        private bool _hooked;
        private bool _disposed;

        // How many frames to wait after onVesselChange before taking
        // the snapshot. Empirically, KSP needs at least one full
        // FixedUpdate to spawn part models and let ModuleJettison
        // resolve its jettisonTransform. Two frames is a safety
        // margin that's still imperceptible to the user.
        private const int SnapshotDeferFrames = 2;

        // Remember the last hash we published for quick dedupe — a
        // vessel-modified event that doesn't change structure (fuel
        // drained, gear deployed if not a rigid part) shouldn't cause
        // a re-publish.
        private string _lastPublishedHash;

        public VesselExporter(Settings settings, MqttBridge bridge, MonoBehaviour host)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _cacheDir = settings.CacheDir;
            Directory.CreateDirectory(_cacheDir);
            _index = new CacheIndex(Path.Combine(_cacheDir, "index.json"));
        }

        /// <summary>Subscribe to KSP events. Safe to call once; idempotent.</summary>
        public void Hook()
        {
            if (_hooked) return;
            GameEvents.onVesselChange.Add(OnVesselChange);
            GameEvents.onVesselWasModified.Add(OnVesselModified);
            _hooked = true;
            Debug.Log($"{KSPEVUPlugin.LogPrefix} vessel exporter hooked into GameEvents");
        }

        /// <summary>Unsubscribe. Idempotent.</summary>
        public void Unhook()
        {
            if (!_hooked) return;
            GameEvents.onVesselChange.Remove(OnVesselChange);
            GameEvents.onVesselWasModified.Remove(OnVesselModified);
            _hooked = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Unhook();
        }

        // ─── Event handlers (Unity main thread) ────────────────────

        private void OnVesselChange(Vessel v)
        {
            if (v == null) return;
            // Defer the snapshot by a couple of frames. KSP fires
            // onVesselChange before part models have been instantiated
            // under the part transform, so ModuleJettison can't resolve
            // its jettisonTransform yet and our shroud-detection walks
            // come up empty. Waiting for a couple of FixedUpdate frames
            // lets KSP finish spawning the meshes.
            _host.StartCoroutine(DeferredExport(v, "vessel_change"));
        }

        private void OnVesselModified(Vessel v)
        {
            if (v == null) return;
            // Modifications happen AFTER the scene is fully loaded
            // (and the vessel is actively being flown), so we don't
            // need the defer here. Fire the snapshot immediately.
            TriggerExport(v, "vessel_modified");
        }

        private System.Collections.IEnumerator DeferredExport(Vessel v, string reason)
        {
            for (int i = 0; i < SnapshotDeferFrames; i++)
                yield return new WaitForFixedUpdate();
            if (v == null) yield break;
            TriggerExport(v, reason);
        }

        // ─── Export pipeline ──────────────────────────────────────

        private void TriggerExport(Vessel vessel, string reason)
        {
            try
            {
                var snap = Snapshot(vessel);
                if (snap == null || snap.Parts.Count == 0) return;

                string hash = ComputeStructureHash(snap);
                if (hash == _lastPublishedHash)
                    return; // same structure as last publish, no-op

                string glbPath = Path.Combine(_cacheDir, $"{hash}.glb");
                bool cacheHit = File.Exists(glbPath);

                Debug.Log(
                    $"{KSPEVUPlugin.LogPrefix} {reason}: vessel '{snap.VesselName}' " +
                    $"({snap.Parts.Count} parts), hash={hash.Substring(0, 12)}..., " +
                    $"{(cacheHit ? "cache hit" : "cache miss")}");

                if (cacheHit)
                {
                    // Cache hit: record mapping + publish notification
                    // immediately. No background work needed.
                    _index.Put(snap.VesselId, hash, snap.VesselName);
                    PublishReady(snap, hash, exported: false);
                    _lastPublishedHash = hash;
                    return;
                }

                // Cache miss: run the heavy glTF export on a worker
                // thread so Unity's frame doesn't stutter. Publish and
                // update the index once the file hits disk.
                Task.Run(() =>
                {
                    bool ok = GlbWriter.Write(snap, glbPath);
                    if (!ok) return;

                    _index.Put(snap.VesselId, hash, snap.VesselName);
                    PublishReady(snap, hash, exported: true);
                    _lastPublishedHash = hash;
                });
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVUPlugin.LogPrefix} export trigger failed: " +
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // Build a plain-data snapshot of the vessel. Must run on the
        // Unity main thread — reads `vessel.parts`, part transforms,
        // and each part's MeshFilter children. After this call, the
        // returned VesselSnapshot holds no Unity references; it can
        // be handed to a worker thread safely.
        private VesselSnapshot Snapshot(Vessel vessel)
        {
            var snap = new VesselSnapshot
            {
                VesselId = vessel.id.ToString(),
                VesselPersistentId = vessel.persistentId,
                VesselName = vessel.vesselName ?? "",
            };

            if (vessel.parts == null) return snap;

            // v0.8 diagnostic: count how many ModuleJettison modules
            // we see across the whole vessel, separate from how many
            // we resolve to a real transform. Mismatch tells us we're
            // running the snapshot before ModuleJettison has cached
            // its jettisonTransform (or that FindModelTransform can't
            // resolve the name yet).
            int totalJettisonModules = 0;
            int resolvedShroudTransforms = 0;
            int totalShroudPrimitives = 0;

            foreach (var part in vessel.parts)
            {
                if (part == null) continue;

                var data = new PartData
                {
                    PersistentId = part.persistentId,
                    ParentPersistentId = part.parent != null ? part.parent.persistentId : 0,
                    PartName = part.partInfo != null ? part.partInfo.name : part.name,
                    InverseStage = part.inverseStage,
                    OrgPos = part.orgPos,
                    OrgRot = part.orgRot,
                };

                // Walk MeshFilters under the part's transform tree,
                // filtering down to the ones that actually represent
                // the part's visible hull. Without filters we pick up:
                //   - Disabled renderers (in-editor vs in-flight geometry
                //     sometimes leaves both on the part object)
                //   - Particle-system mesh emitters with huge bounding
                //     volumes (hundreds of metres across)
                //   - FX layer meshes (flames, plumes, engine glow)
                //   - Lower-LOD or collider meshes
                // Taking all of them produced a 1098-metre bounding box
                // for a 20-m rocket and 45 meshes per part.
                //
                // Rules that cut to just visible hull geometry:
                //   1. MeshRenderer must exist and be enabled
                //   2. GameObject must be active in hierarchy
                //   3. Layer must be a known visible-part layer (KSP uses
                //      0 default for most visible geometry; layer 1 is
                //      TransparentFX, layer 15 is PartListIcons, etc.)
                //   4. Mesh's local bounds size must be under a sanity
                //      threshold - an FX volume with a 500 m radius
                //      bounding box isn't hull geometry even if its
                //      renderer is enabled.
                //   5. NEW v0.9: also reject meshes with absurd vertex
                //      counts. Some mod parts (SSPX stations, etc.)
                //      carry meshes with 50k+ verts that produced the
                //      85 MB glb we saw earlier. A KSP part mesh above
                //      ~20k verts is almost certainly FX or a merged
                //      visualisation mesh, not part hull geometry.
                const float MESH_BOUNDS_SANITY_METERS = 25f;
                const int MESH_VERT_COUNT_CAP = 20000;

                // Build a transform -> ShroudInfo map for every
                // ModuleJettison-controlled shroud on this part.
                // v0.8 INCLUDES every shroud in the export and tags
                // it so the viewer can toggle them; the heuristic
                // (same logic v0.7 used to filter) becomes a default
                // visibility hint instead of a hard cut.
                var shroudInfoMap = BuildShroudInfoMap(part);

                // v0.9 Option A: if this part has any deployable
                // module (solar panel / antenna / radiator), sample
                // its deploy animation to the END so the vertices
                // we capture next are in their "deployed" pose. We
                // keep the saved state so we can put the animation
                // back exactly where it was after capture - the live
                // part never notices.
                var deployRestore = ForceDeployableOnPart(part);
                // Filter relaxation is keyed on ANY deployable
                // module (solar / antenna / radiator), not just
                // solar. KSP parks the connecting boom meshes with
                // SetActive(false) across the whole deployable
                // family until an AnimationEvent activates them -
                // our Sample() doesn't dispatch events, so we have
                // to override the active / renderer checks to keep
                // those meshes in the export. Sampling (the part
                // that moves transforms) is narrower - solar only -
                // because antenna animations produce floaters when
                // baked into part-local coords.
                bool isDeployablePart = HasAnyDeployablePart(part);

                // Diagnostic: tally raw ModuleJettison count too so
                // we can tell "no shrouds" from "shrouds present but
                // not resolved". Logged at vessel scope below.
                if (part.Modules != null)
                {
                    foreach (var module in part.Modules)
                    {
                        if (module is ModuleJettison) totalJettisonModules++;
                    }
                }
                resolvedShroudTransforms += shroudInfoMap.Count;

                if (part.transform != null)
                {
                    // includeInactive = true so shrouds whose
                    // GameObject KSP has SetActive(false) on are still
                    // captured. The viewer needs them to be present
                    // in the glb in order to make them clickable.
                    var filters = part.transform.GetComponentsInChildren<MeshFilter>(true);
                    foreach (var mf in filters)
                    {
                        if (mf == null || mf.sharedMesh == null) continue;

                        var mesh = mf.sharedMesh;
                        if (!mesh.isReadable) continue;

                        // Is this mesh part of a ModuleJettison shroud?
                        // Returns the shroud root transform or null.
                        Transform shroudRoot = FindShroudAncestor(
                            mf.transform, shroudInfoMap, part.transform);
                        bool isShroud = shroudRoot != null;

                        if (!isShroud && !isDeployablePart)
                        {
                            // Non-shroud, non-deployable geometry:
                            // apply the original hull-only filter
                            // including the size / vert-count caps.
                            // These caps kept the SSPX station from
                            // exploding into an 85MB export but they
                            // also reject legitimate large meshes
                            // (extended solar panel arrays, long
                            // truss segments), which is why they're
                            // gated here rather than earlier.
                            if (mesh.bounds.size.magnitude > MESH_BOUNDS_SANITY_METERS)
                                continue;
                            if (mesh.vertexCount > MESH_VERT_COUNT_CAP)
                                continue;

                            if (!mf.gameObject.activeInHierarchy) continue;

                            var renderer = mf.GetComponent<MeshRenderer>();
                            if (renderer == null || !renderer.enabled) continue;

                            int layer = mf.gameObject.layer;
                            // Layer 0 = Default; skip FX, UI, Water,
                            // IgnoreRaycast, PartListIcons.
                            if (layer == 1 || layer == 2 || layer == 4 ||
                                layer == 5 || layer == 15)
                                continue;
                        }
                        // Shroud and deployable-part meshes: include
                        // regardless of current active / enabled
                        // state. Shrouds may be SetActive(false) when
                        // KSP hides them; deployable connectors may
                        // be inactive until an AnimationEvent
                        // activates them (our Sample() doesn't
                        // dispatch events, so they stay "stowed"
                        // inactive even after we move the transforms).

                        ShroudInfo info = isShroud
                            ? shroudInfoMap[shroudRoot]
                            : default(ShroudInfo);

                        // Transform this MeshFilter's vertices INTO the
                        // part's local frame so the part-level node's
                        // orgPos/orgRot is all we need to place it.
                        var worldToPart = part.transform.worldToLocalMatrix;
                        var meshToWorld = mf.transform.localToWorldMatrix;
                        var meshToPart = worldToPart * meshToWorld;

                        var src = mesh.vertices;
                        var dst = new Vector3[src.Length];
                        for (int i = 0; i < src.Length; i++)
                            dst[i] = meshToPart.MultiplyPoint3x4(src[i]);

                        data.Meshes.Add(new PartData.MeshPrimitive
                        {
                            Vertices = dst,
                            Triangles = mesh.triangles,
                            MeshName = mesh.name,
                            IsShroud = isShroud,
                            JettisonName = isShroud ? info.JettisonName : "",
                            HeuristicallyHidden = isShroud && info.HeuristicallyHidden,
                        });
                        if (isShroud) totalShroudPrimitives++;
                    }
                }

                // Restore any deploy-animation state we touched
                // above so the live game sees no change.
                if (deployRestore != null) deployRestore();

                snap.Parts.Add(data);
            }

            Debug.Log(
                $"{KSPEVUPlugin.LogPrefix} snapshot diag: " +
                $"jettisonModules={totalJettisonModules} " +
                $"resolvedTransforms={resolvedShroudTransforms} " +
                $"shroudPrimitives={totalShroudPrimitives}");

            return snap;
        }

        // Bookkeeping for one ModuleJettison-controlled shroud on a
        // part. Used to tag every mesh that sits under the shroud
        // root with a stable identifier (jettisonName) and a default
        // visibility hint (HeuristicallyHidden).
        private struct ShroudInfo
        {
            public string JettisonName;
            public bool HeuristicallyHidden;
        }

        // Build a transform => ShroudInfo map for every ModuleJettison
        // instance on the part. v0.8 INCLUDES all shrouds in the glb
        // (so the viewer can toggle them) but still computes the
        // "what would KSP show right now?" decision so the viewer can
        // start with a sensible default.
        //
        // Rules (per module):
        //   - IsJettisoned == true       => HeuristicallyHidden = true
        //   - bottomNodeName has no attached part => HeuristicallyHidden = true
        //   - otherwise => HeuristicallyHidden = false (KSP shows it)
        private static Dictionary<Transform, ShroudInfo> BuildShroudInfoMap(Part part)
        {
            var map = new Dictionary<Transform, ShroudInfo>();
            if (part == null || part.Modules == null) return map;

            foreach (var module in part.Modules)
            {
                var jet = module as ModuleJettison;
                if (jet == null) continue;

                // Resolve the shroud transform. Try three strategies
                // in order of preference:
                //   1. ModuleJettison.jettisonTransform - the cached
                //      field the game itself uses. Usually populated
                //      by OnStart.
                //   2. Part.FindModelTransform(name) - KSP's helper
                //      that searches under part.partTransform.Find("model").
                //      Fails if the "model" child hasn't been mounted
                //      yet (timing race at vessel-change events).
                //   3. Direct recursive walk over every descendant of
                //      part.transform looking for one whose name
                //      matches. This is the bulletproof fallback -
                //      works even if the "model" child pivot isn't
                //      set up yet, which is what we hit on fresh
                //      vessel loads.
                Transform shroudRoot = jet.jettisonTransform;
                if (shroudRoot == null && !string.IsNullOrEmpty(jet.jettisonName))
                {
                    if (part.transform != null)
                        shroudRoot = part.FindModelTransform(jet.jettisonName);
                    if (shroudRoot == null && part.transform != null)
                        shroudRoot = FindTransformByName(part.transform, jet.jettisonName);
                }
                if (shroudRoot == null)
                {
                    Debug.LogWarning(
                        $"{KSPEVUPlugin.LogPrefix} could not resolve shroud transform " +
                        $"for part '{part.partInfo?.name}' jettisonName='{jet.jettisonName}' " +
                        $"(jettisonTransform null={jet.jettisonTransform == null})");
                    continue;
                }

                bool hidden;
                if (jet.isJettisoned)
                {
                    hidden = true;
                }
                else
                {
                    string nodeName = !string.IsNullOrEmpty(jet.bottomNodeName)
                        ? jet.bottomNodeName
                        : "bottom";
                    AttachNode node = part.FindAttachNode(nodeName);
                    bool hasAttachedAbove = node != null && node.attachedPart != null;
                    hidden = !hasAttachedAbove;
                }

                // Don't overwrite if two modules point at the same
                // transform (rare, but defensive).
                if (!map.ContainsKey(shroudRoot))
                {
                    map[shroudRoot] = new ShroudInfo
                    {
                        JettisonName = jet.jettisonName ?? shroudRoot.name,
                        HeuristicallyHidden = hidden,
                    };
                }
            }

            return map;
        }

        // Quick existence check for any ModuleDeployablePart-derived
        // module. Used by the mesh filter to know "this is a
        // deployable part, relax the active/renderer/layer checks on
        // its children" even if we're not force-sampling its
        // animation (solar-only sampling to avoid antenna floaters).
        private static bool HasAnyDeployablePart(Part part)
        {
            if (part == null || part.Modules == null) return false;
            foreach (var module in part.Modules)
            {
                if (module is ModuleDeployablePart) return true;
            }
            return false;
        }

        // Find every ModuleDeployableSolarPanel on the part and
        // sample its deploy animation to the end-frame so the
        // MeshFilter transforms we snapshot next are in the
        // "deployed" pose. Returns a restore delegate the caller
        // should invoke once the capture is done to put the
        // animation state back exactly where it was; the live game
        // sees no net change.
        //
        // v0.9.2: narrowed from the ModuleDeployablePart BASE class
        // to ModuleDeployableSolarPanel only. Antennas and radiators
        // also derive from ModuleDeployablePart but their deploy
        // animations sometimes author transforms that, when sampled
        // and baked into part-local coordinates, place the mesh far
        // from where it should render (floater artifact). Sampling
        // just the solar panel subclass keeps the visual win where
        // it's most noticeable without affecting antennas.
        //
        // If the part has no solar panel modules we return null so
        // the caller can cheaply skip the restore call.
        private static Action ForceDeployableOnPart(Part part)
        {
            if (part == null || part.Modules == null) return null;

            var deployables = new List<ModuleDeployablePart>();
            foreach (var module in part.Modules)
            {
                // Only the solar panel subclass. Not the base class,
                // not the antenna or radiator siblings.
                var dp = module as ModuleDeployableSolarPanel;
                if (dp != null) deployables.Add(dp);
            }
            if (deployables.Count == 0) return null;

            // Each deploy animation lives on an Animation component
            // somewhere under the part model. Find them all (one
            // Animation component per part is typical; defensive
            // GetComponentsInChildren catches the unusual case).
            if (part.transform == null) return null;
            var animComps = part.transform.GetComponentsInChildren<Animation>(true);
            if (animComps == null || animComps.Length == 0) return null;

            // Remember the pre-sample state of every clip we're
            // about to touch, keyed by (Animation, clip-name).
            var savedStates = new List<(Animation anim, string name, float time, float weight, bool enabled)>();

            foreach (var dp in deployables)
            {
                string clipName = dp.animationName;
                if (string.IsNullOrEmpty(clipName)) continue;

                foreach (var anim in animComps)
                {
                    var st = anim[clipName];
                    if (st == null) continue;  // this anim doesn't own this clip

                    float preTime = st.time;
                    savedStates.Add((anim, clipName, st.time, st.weight, st.enabled));

                    // Jump to the clip's end. ModuleDeployableSolarPanel
                    // treats time=length as "fully deployed".
                    st.time = st.length;
                    st.weight = 1f;
                    st.enabled = true;
                    anim.Sample();

                    Debug.Log(
                        $"{KSPEVUPlugin.LogPrefix} force-deploy: " +
                        $"part='{part.partInfo?.name}' clip='{clipName}' " +
                        $"length={st.length:F3}s time {preTime:F3}->{st.time:F3}");
                }
            }

            if (savedStates.Count == 0) return null;

            // Caller invokes this to restore pre-capture state.
            // Writes the saved time/weight/enabled back and samples
            // the animation so the visible transforms snap back too.
            return () =>
            {
                foreach (var s in savedStates)
                {
                    var st = s.anim[s.name];
                    if (st == null) continue;
                    st.time = s.time;
                    st.weight = s.weight;
                    st.enabled = s.enabled;
                    s.anim.Sample();
                }
            };
        }

        // Unbounded recursive descendant search by transform name.
        // Used as a last-resort fallback when ModuleJettison hasn't
        // cached its jettisonTransform and Part.FindModelTransform's
        // "model" child-pivot isn't mounted yet (happens at vessel-
        // change time on fresh loads).
        //
        // Returns the first matching transform in a depth-first walk,
        // or null if none. Safe on cyclic hierarchies because Unity's
        // Transform tree is by construction acyclic.
        private static Transform FindTransformByName(Transform root, string name)
        {
            if (root == null || string.IsNullOrEmpty(name)) return null;
            if (root.name == name) return root;
            int n = root.childCount;
            for (int i = 0; i < n; i++)
            {
                var found = FindTransformByName(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }

        // Walk up from the mesh transform to the part transform and
        // return the FIRST shroud root we encounter (or null if none).
        // We stop at the part boundary so we never cross into a parent
        // part's hierarchy.
        private static Transform FindShroudAncestor(
            Transform meshTransform,
            Dictionary<Transform, ShroudInfo> shroudMap,
            Transform partTransform)
        {
            if (shroudMap == null || shroudMap.Count == 0) return null;

            var t = meshTransform;
            int safety = 64;  // guard against pathological hierarchies
            while (t != null && t != partTransform && safety-- > 0)
            {
                if (shroudMap.ContainsKey(t)) return t;
                t = t.parent;
            }
            return null;
        }

        // Schema version for the structural hash. Bump this whenever
        // the mesh-extraction logic changes meaningfully — every
        // vessel's hash will flip, forcing a clean re-export without
        // anyone having to manually clear the cache.
        //   v1 — initial version, no filtering, picked up 40+
        //        meshes per part including FX and colliders
        //   v2 — filter to enabled MeshRenderers on non-FX layers,
        //        drop meshes with bounds > 50 m
        //   v3 — also skip engine shroud / fairing / jettison
        //        sub-transforms on stock engines (name-based, too
        //        aggressive: hid shrouds on legitimately-stacked
        //        engines too)
        //   v4 — state-aware shroud filter via ModuleJettison: keep
        //        shrouds whose owning module has IsJettisoned=false
        //        AND a part attached to the bottom node; drop the
        //        rest. Restores stacked-engine shrouds without
        //        re-introducing the exposed-bottom shroud bug.
        //   v5 — include ALL ModuleJettison shrouds in the export,
        //        tagged with IsShroud / JettisonName /
        //        HeuristicallyHidden. Viewer chooses visibility based
        //        on the heuristic plus a per-design overrides file.
        //   v6 — bug fix in v0.8.3: defer snapshot by 2 FixedUpdates
        //        after onVesselChange so part models are instantiated
        //        and ModuleJettison can resolve jettisonTransform.
        //        Bumping the schema discards v5 glbs that were
        //        produced before the fix (they had zero shroud tags
        //        because resolution silently failed).
        //   v7 — tighter mesh filter (bounds 25 m, 20k vert cap) +
        //        content-addressed primitive dedup in GlbWriter.
        //        Mesh set shrinks on mod-heavy vessels; dedup gives
        //        big savings on radially-mounted repeats and stations.
        //   v8 — Option A deploy sampling: force-deploy animations
        //        before mesh capture, AND relax active/renderer/layer
        //        filter for children of deployable parts (matches the
        //        shroud treatment). Fixes "floater" endpieces on
        //        solar panels where connecting meshes were inactive
        //        until AnimationEvents (which Sample() doesn't fire).
        //   v9 — narrow force-deploy to ModuleDeployableSolarPanel
        //        only. Antenna / radiator animations produced floater
        //        artifacts after transform baking; leaving them in
        //        their natural state (usually already deployed in
        //        flight) avoids the issue without losing the solar
        //        panel win.
        //   v10 — split concerns: filter relaxation covers ANY
        //         ModuleDeployablePart (so panel connector meshes
        //         survive the active/renderer checks) while sampling
        //         stays solar-only. Regression fix for v9 which
        //         collapsed both checks into one flag and deleted
        //         panels from the export.
        //   v11 — bounds + vert-cap caps now apply only to the
        //         non-shroud, non-deployable hull branch. Deployed
        //         solar panel arrays and shrouds can legitimately
        //         exceed 25 m bounds; caps were rejecting their
        //         connecting geometry as floaters.
        private const string HashSchemaVersion = "v11";

        // Deterministic SHA256 over a sorted per-part tuple. See
        // docs/ARCHITECTURE.md for the rationale: hash captures what
        // affects the visual result (part set, construction-frame
        // positions and rotations, parent attachments) and ignores
        // transient flight state (fuel, staging order, attitude).
        private static string ComputeStructureHash(VesselSnapshot snap)
        {
            // Copy + sort by persistentId so the hash is independent
            // of the order parts appear in vessel.parts. Without this,
            // two logically-identical vessels could hash differently
            // just because KSP enumerated them in a different order.
            var sorted = snap.Parts.ToArray();
            Array.Sort(sorted, (a, b) => a.PersistentId.CompareTo(b.PersistentId));

            using (var sha = SHA256.Create())
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                // Prefix the schema version so any change in our mesh
                // extraction / hash contents automatically invalidates
                // every cached file.
                bw.Write(HashSchemaVersion);

                foreach (var p in sorted)
                {
                    bw.Write(p.PersistentId);
                    bw.Write(p.ParentPersistentId);
                    bw.Write(p.PartName ?? "");
                    // Round positions/rotations to 4 decimals so
                    // float-point jitter doesn't invalidate the cache
                    // between identical loads. 1e-4 m precision is
                    // plenty — nobody notices sub-millimetre offsets.
                    bw.Write((float)Math.Round(p.OrgPos.x, 4));
                    bw.Write((float)Math.Round(p.OrgPos.y, 4));
                    bw.Write((float)Math.Round(p.OrgPos.z, 4));
                    bw.Write((float)Math.Round(p.OrgRot.x, 4));
                    bw.Write((float)Math.Round(p.OrgRot.y, 4));
                    bw.Write((float)Math.Round(p.OrgRot.z, 4));
                    bw.Write((float)Math.Round(p.OrgRot.w, 4));
                }
                bw.Flush();
                ms.Position = 0;
                byte[] digest = sha.ComputeHash(ms);
                var sb = new StringBuilder(digest.Length * 2);
                foreach (byte b in digest) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        // Publish the ready notification on MQTT. Retained so late
        // subscribers immediately see the latest model URL for this
        // plugin session.
        private void PublishReady(VesselSnapshot snap, string hash, bool exported)
        {
            string host = !string.IsNullOrEmpty(_settings.HttpPublicHost)
                ? _settings.HttpPublicHost
                : "localhost";
            string url = $"http://{host}:{_settings.HttpPort}/vessel/{hash}.glb";

            long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string payload = "{" +
                $"\"id\":\"{Esc(snap.VesselId)}\"," +
                $"\"persistentId\":{snap.VesselPersistentId}," +
                $"\"vesselName\":\"{Esc(snap.VesselName)}\"," +
                $"\"structureHash\":\"{hash}\"," +
                $"\"url\":\"{Esc(url)}\"," +
                $"\"partCount\":{snap.Parts.Count}," +
                $"\"exported\":{(exported ? "true" : "false")}," +
                $"\"generatedAt\":{ts}" +
                "}";

            _bridge.Publish("ready", payload, retain: true);
            Debug.Log(
                $"{KSPEVUPlugin.LogPrefix} published ready for '{snap.VesselName}' " +
                $"({(exported ? "exported" : "cache hit")}) url={url}");
        }

        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
