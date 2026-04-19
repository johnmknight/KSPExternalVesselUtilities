using System.Collections.Generic;
using UnityEngine;

namespace KSPEVU.Export
{
    /// <summary>
    /// Plain-data snapshot of one part, captured on the Unity main
    /// thread so it can be safely processed (hashed, written to glTF)
    /// from a background worker. Holds nothing that touches the live
    /// KSP API after capture.
    /// </summary>
    public class PartData
    {
        public uint PersistentId;
        public uint ParentPersistentId;   // 0 if root part
        public string PartName;           // partInfo.name (e.g. "fuelTank")
        public int InverseStage;          // for stage-tagging in the glTF
        public Vector3 OrgPos;            // construction-frame position from vessel root
        public Quaternion OrgRot;         // construction-frame rotation
        public List<MeshPrimitive> Meshes = new List<MeshPrimitive>();

        /// <summary>One MeshFilter's contribution: vertex/index buffers
        /// in part-local coordinates.</summary>
        public class MeshPrimitive
        {
            public Vector3[] Vertices;    // already transformed into the
                                          // part's local frame (so the part
                                          // node in glTF only needs the
                                          // part's own orgPos/orgRot)
            public int[] Triangles;       // standard 3-per-triangle index list
            public string MeshName;       // for debugging

            // Shroud metadata. v0.8 always includes shroud geometry in
            // the glb so the user can toggle individual shrouds on/off
            // in the viewer. The viewer uses these flags + a per-design
            // overrides file to compute the effective visibility.
            public bool IsShroud;             // mesh sits under a ModuleJettison root
            public string JettisonName;       // ModuleJettison.jettisonName, "" if none
            public bool HeuristicallyHidden;  // what the v0.7 ModuleJettison logic
                                              // would say: true => hide by default
        }
    }

    /// <summary>
    /// Bundle of all parts captured from one vessel snapshot, plus
    /// the bookkeeping needed for hashing and notification.
    /// </summary>
    public class VesselSnapshot
    {
        public string VesselId;           // Vessel.id Guid as string
        public uint VesselPersistentId;   // Vessel.persistentId
        public string VesselName;
        public List<PartData> Parts = new List<PartData>();
    }
}
