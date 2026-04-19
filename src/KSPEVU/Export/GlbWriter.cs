using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace KSPEVU.Export
{
    /// <summary>
    /// Hand-rolled minimal glTF 2.0 binary (.glb) writer.
    ///
    /// Why not SharpGLTF? Its System.Text.Json / System.Memory
    /// transitive deps don't load cleanly in KSP's Mono runtime
    /// (ReflectionTypeLoadException at startup). The .glb container
    /// format is simple enough — 12-byte header, JSON chunk, BIN
    /// chunk — that a focused custom writer is smaller, faster to
    /// iterate, and dependency-free.
    ///
    /// We emit only what KSPEVU needs:
    ///   - One scene
    ///   - One node per part (translation + rotation + mesh ref)
    ///   - One mesh per part (one or more primitives)
    ///   - Each primitive: POSITION accessor + indices accessor
    ///
    /// No materials beyond an implicit default; no normals, UVs,
    /// textures, animations, skins. The viewer applies its own
    /// schematic-style fill + wireframe at render time, so the glTF
    /// is purely geometric.
    ///
    /// Coordinate-system convention: Unity world (left-handed Y-up)
    /// → glTF (right-handed Y-up). Convert by negating Z on
    /// vertex positions and remapping rotation quaternions
    /// (x, y, z, w) → (-x, -y, z, w).
    /// </summary>
    public static class GlbWriter
    {
        // glTF accessor componentType constants
        private const int CT_UNSIGNED_SHORT = 5123;
        private const int CT_UNSIGNED_INT = 5125;
        private const int CT_FLOAT = 5126;

        // glTF bufferView target constants
        private const int TARGET_ARRAY_BUFFER = 34962;          // vertex data
        private const int TARGET_ELEMENT_ARRAY_BUFFER = 34963;  // index data

        // glTF primitive mode
        private const int MODE_TRIANGLES = 4;

        /// <summary>
        /// Write the snapshot as a .glb file at <paramref name="outputPath"/>.
        /// Creates parent directories as needed. Returns true on success.
        /// </summary>
        public static bool Write(VesselSnapshot snap, string outputPath)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath));

                var bin = new MemoryStream();
                var bufferViews = new List<BufferView>();
                var accessors = new List<Accessor>();
                var meshes = new List<Mesh>();
                var nodes = new List<Node>();

                // Track which node indices are scene roots (the part
                // root nodes, not their shroud children). The scene
                // node list only references these.
                var sceneRoots = new List<int>();

                // Content-addressed primitive cache. Key is a hash of
                // (vertex bytes + index bytes); value is the Primitive
                // we emitted for that data. Hitting the cache returns
                // the same accessors (re-using the already-packed
                // buffer range) so identical meshes on different parts
                // share one glTF primitive. Huge win on stations with
                // repeated truss segments or designs with identical
                // boosters mounted radially.
                var primCache = new Dictionary<string, Primitive>(StringComparer.Ordinal);
                int primCacheHits = 0;

                foreach (var part in snap.Parts)
                {
                    if (part.Meshes == null || part.Meshes.Count == 0) continue;

                    // Bucket the part's primitives:
                    //   nonShroudPrims  -> the part's hull mesh
                    //   shroudGroups    -> one group per ModuleJettison
                    //                       (keyed by JettisonName)
                    // The viewer addresses shrouds as individual nodes
                    // so each ModuleJettison gets its own child node
                    // under the part. That node is what gets toggled.
                    var nonShroudPrims = new List<Primitive>();
                    var shroudGroups = new Dictionary<string, ShroudGroup>();

                    foreach (var primData in part.Meshes)
                    {
                        var prim = AppendPrimitive(
                            primData, bin, bufferViews, accessors,
                            primCache, ref primCacheHits);
                        if (prim == null) continue;

                        if (primData.IsShroud && !string.IsNullOrEmpty(primData.JettisonName))
                        {
                            ShroudGroup g;
                            if (!shroudGroups.TryGetValue(primData.JettisonName, out g))
                            {
                                g = new ShroudGroup
                                {
                                    JettisonName = primData.JettisonName,
                                    HeuristicallyHidden = primData.HeuristicallyHidden,
                                    Primitives = new List<Primitive>(),
                                };
                                shroudGroups[primData.JettisonName] = g;
                            }
                            g.Primitives.Add(prim);
                        }
                        else
                        {
                            nonShroudPrims.Add(prim);
                        }
                    }

                    if (nonShroudPrims.Count == 0 && shroudGroups.Count == 0) continue;

                    // Add child shroud nodes FIRST so we can record
                    // their indices into the part-root's Children
                    // list. glTF requires children to be specified by
                    // index, and the indices are assigned at Add time.
                    var childIndices = new List<int>();
                    foreach (var kv in shroudGroups)
                    {
                        var g = kv.Value;
                        int shroudMeshIndex = meshes.Count;
                        meshes.Add(new Mesh { Primitives = g.Primitives });

                        int childIdx = nodes.Count;
                        nodes.Add(new Node
                        {
                            Name = $"shroud_{SanitizeName(g.JettisonName)}",
                            // No translation/rotation: the child
                            // inherits the part-root's transform and
                            // the shroud vertices are already in
                            // part-local coordinates.
                            MeshIndex = shroudMeshIndex,
                            Extras = new NodeExtras
                            {
                                Shroud = true,
                                JettisonName = g.JettisonName,
                                HeuristicallyHidden = g.HeuristicallyHidden,
                            },
                        });
                        childIndices.Add(childIdx);
                    }

                    // Part root node. Always emitted (even if it has
                    // no non-shroud mesh of its own) so the shroud
                    // children have a placement parent.
                    int rootMeshIndex = -1;
                    if (nonShroudPrims.Count > 0)
                    {
                        rootMeshIndex = meshes.Count;
                        meshes.Add(new Mesh { Primitives = nonShroudPrims });
                    }

                    int rootIdx = nodes.Count;
                    nodes.Add(new Node
                    {
                        // Format: part_<persistentId>_<inverseStage>_<sanitizedName>
                        // The viewer parses this for stage tagging.
                        Name = $"part_{part.PersistentId}_{part.InverseStage}_{SanitizeName(part.PartName)}",
                        Translation = new[] { part.OrgPos.x, part.OrgPos.y, -part.OrgPos.z },
                        Rotation = new[] { -part.OrgRot.x, -part.OrgRot.y, part.OrgRot.z, part.OrgRot.w },
                        MeshIndex = rootMeshIndex,
                        Children = childIndices.Count > 0 ? childIndices : null,
                    });
                    sceneRoots.Add(rootIdx);
                }

                if (nodes.Count == 0)
                {
                    Debug.LogWarning(
                        $"{KSPEVUPlugin.LogPrefix} GlbWriter: vessel '{snap.VesselName}' " +
                        "had no usable mesh data to export");
                    return false;
                }

                byte[] binBytes = bin.ToArray();
                string json = BuildJson(snap, bufferViews, accessors, meshes, nodes, sceneRoots, binBytes.Length);

                WriteGlbFile(outputPath, json, binBytes);

                Debug.Log(
                    $"{KSPEVUPlugin.LogPrefix} GlbWriter: " +
                    $"unique-prims={primCache.Count} cache-hits={primCacheHits} " +
                    $"bin={binBytes.Length / 1024}KB");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVUPlugin.LogPrefix} GlbWriter failed for '{outputPath}': " +
                    $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return false;
            }
        }

        // ─── Per-primitive packing ─────────────────────────────────

        private static Primitive AppendPrimitive(
            PartData.MeshPrimitive primData,
            MemoryStream bin,
            List<BufferView> bufferViews,
            List<Accessor> accessors,
            Dictionary<string, Primitive> cache,
            ref int cacheHits)
        {
            var verts = primData.Vertices;
            var tris = primData.Triangles;
            if (verts == null || tris == null) return null;
            if (verts.Length == 0 || tris.Length < 3) return null;

            // Content-addressed dedup: hash the raw vertex + index
            // bytes. If we've already emitted this exact mesh, return
            // the previous Primitive's accessor pair so the new node
            // references the same buffer range. SHA-256 keyed by raw
            // bytes is collision-proof for this use; the hash bytes
            // we hex-encode become the dictionary key.
            string contentKey = ComputePrimContentHash(verts, tris);
            if (cache.TryGetValue(contentKey, out Primitive cached))
            {
                cacheHits++;
                return cached;
            }

            // ── Vertex positions ──────────────────────────────────
            // Pack as float32 [x, y, -z] for each vertex (Z negated
            // for handedness conversion). Track min/max for the
            // accessor — required by the glTF spec for POSITION.
            int posOffset = (int)bin.Length;
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
            using (var bw = new BinaryWriter(bin, Encoding.UTF8, leaveOpen: true))
            {
                foreach (var v in verts)
                {
                    float x = v.x, y = v.y, z = -v.z;
                    bw.Write(x); bw.Write(y); bw.Write(z);
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                }
                bw.Flush();
            }
            int posLength = (int)bin.Length - posOffset;
            PadTo4(bin);

            int posViewIndex = bufferViews.Count;
            bufferViews.Add(new BufferView
            {
                ByteOffset = posOffset,
                ByteLength = posLength,
                Target = TARGET_ARRAY_BUFFER,
            });

            int posAccessorIndex = accessors.Count;
            accessors.Add(new Accessor
            {
                BufferView = posViewIndex,
                ComponentType = CT_FLOAT,
                Count = verts.Length,
                Type = "VEC3",
                Min = new[] { minX, minY, minZ },
                Max = new[] { maxX, maxY, maxZ },
            });

            // ── Indices ───────────────────────────────────────────
            // uint16 if vertices fit, else uint32. KSP parts almost
            // always fit in 16 bits but we handle both.
            bool useUint16 = verts.Length <= ushort.MaxValue;
            int triCount = (tris.Length / 3) * 3;  // round down to multiple of 3
            int idxOffset = (int)bin.Length;
            using (var bw = new BinaryWriter(bin, Encoding.UTF8, leaveOpen: true))
            {
                if (useUint16)
                {
                    for (int i = 0; i < triCount; i++)
                    {
                        int v = tris[i];
                        if (v < 0 || v >= verts.Length) v = 0;
                        bw.Write((ushort)v);
                    }
                }
                else
                {
                    for (int i = 0; i < triCount; i++)
                    {
                        int v = tris[i];
                        if (v < 0 || v >= verts.Length) v = 0;
                        bw.Write((uint)v);
                    }
                }
                bw.Flush();
            }
            int idxLength = (int)bin.Length - idxOffset;
            PadTo4(bin);

            int idxViewIndex = bufferViews.Count;
            bufferViews.Add(new BufferView
            {
                ByteOffset = idxOffset,
                ByteLength = idxLength,
                Target = TARGET_ELEMENT_ARRAY_BUFFER,
            });

            int idxAccessorIndex = accessors.Count;
            accessors.Add(new Accessor
            {
                BufferView = idxViewIndex,
                ComponentType = useUint16 ? CT_UNSIGNED_SHORT : CT_UNSIGNED_INT,
                Count = triCount,
                Type = "SCALAR",
            });

            var prim = new Primitive
            {
                PositionAccessor = posAccessorIndex,
                IndicesAccessor = idxAccessorIndex,
            };
            cache[contentKey] = prim;
            return prim;
        }

        // Hash the raw bytes of positions (after our Z-flip) +
        // triangles. Two identical source meshes produce the same
        // hash and therefore share one set of accessors + one
        // BufferView range.
        private static string ComputePrimContentHash(UnityEngine.Vector3[] verts, int[] tris)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var ms = new MemoryStream(verts.Length * 12 + tris.Length * 4 + 8))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(verts.Length);
                bw.Write(tris.Length);
                foreach (var v in verts)
                {
                    bw.Write(v.x); bw.Write(v.y); bw.Write(-v.z);
                }
                foreach (var t in tris) bw.Write(t);
                bw.Flush();
                ms.Position = 0;
                byte[] digest = sha.ComputeHash(ms);
                var sb = new StringBuilder(digest.Length * 2);
                foreach (byte b in digest) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static void PadTo4(MemoryStream s)
        {
            int rem = (int)(s.Length % 4);
            if (rem == 0) return;
            for (int i = 0; i < 4 - rem; i++) s.WriteByte(0);
        }

        // ─── JSON construction ─────────────────────────────────────
        // Hand-rolled. Compact (no whitespace) so the JSON chunk
        // stays small and the byte offsets in the BIN chunk line
        // up cleanly after our 4-byte alignment passes.

        private static string BuildJson(
            VesselSnapshot snap,
            List<BufferView> bufferViews,
            List<Accessor> accessors,
            List<Mesh> meshes,
            List<Node> nodes,
            List<int> sceneRoots,
            int binByteLength)
        {
            var sb = new StringBuilder();
            sb.Append("{");

            // Asset block. v0.8 adds "extras.hiddenByDefault" - the
            // list of jettisonNames the heuristic recommends hiding
            // out of the box. Viewer reads this for the initial
            // visibility state, then layers per-design overrides on
            // top.
            sb.Append("\"asset\":{\"version\":\"2.0\",\"generator\":\"KSPEVU/")
              .Append(KSPEVUPlugin.Version).Append("\"");

            // Build the hiddenByDefault list from node extras. We
            // dedupe by jettisonName; the same shroud appearing on
            // multiple parts (different engines, same fairing name)
            // shares an entry.
            var hiddenSet = new HashSet<string>();
            foreach (var n in nodes)
            {
                if (n.Extras != null &&
                    n.Extras.Shroud &&
                    n.Extras.HeuristicallyHidden &&
                    !string.IsNullOrEmpty(n.Extras.JettisonName))
                {
                    hiddenSet.Add(n.Extras.JettisonName);
                }
            }
            sb.Append(",\"extras\":{\"hiddenByDefault\":[");
            bool firstHidden = true;
            foreach (var name in hiddenSet)
            {
                if (!firstHidden) sb.Append(",");
                firstHidden = false;
                sb.Append("\"").Append(JsonEscape(name)).Append("\"");
            }
            sb.Append("]}");
            sb.Append("},");

            sb.Append("\"scene\":0,");

            // Scene root list - only part-root nodes, not their
            // shroud children. Children are reachable through their
            // parent's "children" array.
            sb.Append("\"scenes\":[{\"nodes\":[");
            for (int i = 0; i < sceneRoots.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(sceneRoots[i]);
            }
            sb.Append("]}],");

            // Nodes
            sb.Append("\"nodes\":[");
            for (int i = 0; i < nodes.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var n = nodes[i];
                sb.Append("{\"name\":\"").Append(JsonEscape(n.Name)).Append("\"");
                if (n.Translation != null)
                {
                    sb.Append(",\"translation\":[")
                      .Append(F(n.Translation[0])).Append(",")
                      .Append(F(n.Translation[1])).Append(",")
                      .Append(F(n.Translation[2])).Append("]");
                }
                if (n.Rotation != null)
                {
                    sb.Append(",\"rotation\":[")
                      .Append(F(n.Rotation[0])).Append(",")
                      .Append(F(n.Rotation[1])).Append(",")
                      .Append(F(n.Rotation[2])).Append(",")
                      .Append(F(n.Rotation[3])).Append("]");
                }
                if (n.MeshIndex >= 0)
                {
                    sb.Append(",\"mesh\":").Append(n.MeshIndex);
                }
                if (n.Children != null && n.Children.Count > 0)
                {
                    sb.Append(",\"children\":[");
                    for (int c = 0; c < n.Children.Count; c++)
                    {
                        if (c > 0) sb.Append(",");
                        sb.Append(n.Children[c]);
                    }
                    sb.Append("]");
                }
                if (n.Extras != null)
                {
                    sb.Append(",\"extras\":{\"shroud\":")
                      .Append(n.Extras.Shroud ? "true" : "false")
                      .Append(",\"jettisonName\":\"")
                      .Append(JsonEscape(n.Extras.JettisonName ?? ""))
                      .Append("\",\"heuristicallyHidden\":")
                      .Append(n.Extras.HeuristicallyHidden ? "true" : "false")
                      .Append("}");
                }
                sb.Append("}");
            }
            sb.Append("],");

            // Meshes
            sb.Append("\"meshes\":[");
            for (int i = 0; i < meshes.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var m = meshes[i];
                sb.Append("{\"primitives\":[");
                for (int p = 0; p < m.Primitives.Count; p++)
                {
                    if (p > 0) sb.Append(",");
                    var prim = m.Primitives[p];
                    sb.Append("{\"attributes\":{\"POSITION\":")
                      .Append(prim.PositionAccessor)
                      .Append("},\"indices\":")
                      .Append(prim.IndicesAccessor)
                      .Append(",\"mode\":").Append(MODE_TRIANGLES)
                      .Append("}");
                }
                sb.Append("]}");
            }
            sb.Append("],");

            // Accessors
            sb.Append("\"accessors\":[");
            for (int i = 0; i < accessors.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var a = accessors[i];
                sb.Append("{\"bufferView\":").Append(a.BufferView)
                  .Append(",\"componentType\":").Append(a.ComponentType)
                  .Append(",\"count\":").Append(a.Count)
                  .Append(",\"type\":\"").Append(a.Type).Append("\"");
                if (a.Min != null && a.Max != null)
                {
                    sb.Append(",\"min\":[");
                    for (int k = 0; k < a.Min.Length; k++)
                    {
                        if (k > 0) sb.Append(",");
                        sb.Append(F(a.Min[k]));
                    }
                    sb.Append("],\"max\":[");
                    for (int k = 0; k < a.Max.Length; k++)
                    {
                        if (k > 0) sb.Append(",");
                        sb.Append(F(a.Max[k]));
                    }
                    sb.Append("]");
                }
                sb.Append("}");
            }
            sb.Append("],");

            // BufferViews
            sb.Append("\"bufferViews\":[");
            for (int i = 0; i < bufferViews.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var bv = bufferViews[i];
                sb.Append("{\"buffer\":0")
                  .Append(",\"byteOffset\":").Append(bv.ByteOffset)
                  .Append(",\"byteLength\":").Append(bv.ByteLength)
                  .Append(",\"target\":").Append(bv.Target)
                  .Append("}");
            }
            sb.Append("],");

            // Single buffer covering the entire BIN chunk.
            sb.Append("\"buffers\":[{\"byteLength\":").Append(binByteLength).Append("}]");
            sb.Append("}");

            return sb.ToString();
        }

        // Round trip-safe float formatting that's invariant-culture
        // (no locale-dependent decimal separators sneaking into JSON).
        private static string F(float v)
        {
            return v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string SanitizeName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "unnamed";
            var buf = new StringBuilder(s.Length);
            foreach (char c in s)
                buf.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            return buf.ToString();
        }

        // ─── .glb container assembly ───────────────────────────────

        private static void WriteGlbFile(string path, string json, byte[] binBytes)
        {
            // glTF 2.0 .glb format:
            //   12-byte header: magic "glTF", version 2, total length
            //   JSON chunk: 4-byte length, 4-byte type "JSON", payload (4-byte aligned with spaces)
            //   BIN  chunk: 4-byte length, 4-byte type "BIN\0", payload (already 4-byte aligned)

            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
            int jsonChunkPayloadLen = jsonBytes.Length + jsonPad;

            int binPad = (4 - (binBytes.Length % 4)) % 4;
            int binChunkPayloadLen = binBytes.Length + binPad;

            int totalLength = 12                          // header
                            + 8 + jsonChunkPayloadLen    // JSON chunk header + payload
                            + 8 + binChunkPayloadLen;    // BIN chunk header + payload

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                // Header
                bw.Write((uint)0x46546C67);  // "glTF" little-endian
                bw.Write((uint)2);           // version
                bw.Write((uint)totalLength);

                // JSON chunk
                bw.Write((uint)jsonChunkPayloadLen);
                bw.Write((uint)0x4E4F534A);  // "JSON"
                bw.Write(jsonBytes);
                for (int i = 0; i < jsonPad; i++) bw.Write((byte)0x20);  // space

                // BIN chunk
                bw.Write((uint)binChunkPayloadLen);
                bw.Write((uint)0x004E4942);  // "BIN\0"
                bw.Write(binBytes);
                for (int i = 0; i < binPad; i++) bw.Write((byte)0x00);
            }
        }

        // ─── Internal POCOs ───────────────────────────────────────

        private class Node
        {
            public string Name;
            public float[] Translation;       // null on child shroud nodes
            public float[] Rotation;          // null on child shroud nodes
            public int MeshIndex = -1;        // -1 means "no mesh on this node"
            public List<int> Children;        // null/empty if no children
            public NodeExtras Extras;         // null if no extras
        }

        // Per-node metadata that the viewer reads to decide
        // visibility and click behaviour. Emitted as glTF "extras"
        // (free-form per-node JSON, ignored by loaders that don't
        // care).
        private class NodeExtras
        {
            public bool Shroud;
            public string JettisonName;
            public bool HeuristicallyHidden;
        }

        private class Mesh
        {
            public List<Primitive> Primitives;
        }

        private class Primitive
        {
            public int PositionAccessor;
            public int IndicesAccessor;
        }

        private class Accessor
        {
            public int BufferView;
            public int ComponentType;
            public int Count;
            public string Type;
            public float[] Min;
            public float[] Max;
        }

        private class BufferView
        {
            public int ByteOffset;
            public int ByteLength;
            public int Target;
        }

        // Per-shroud bucket built up during snapshot iteration.
        // Holds the primitives that belong to one ModuleJettison
        // instance, plus the metadata that becomes glTF "extras"
        // on the corresponding child node.
        private class ShroudGroup
        {
            public string JettisonName;
            public bool HeuristicallyHidden;
            public List<Primitive> Primitives;
        }
    }
}
