using System;
using System.Collections.Generic;
using MessagePack;

namespace AssetImport
{
    /// <summary>
    /// Representation of an Asset (Accessory/StudioItem) for saving.
    /// </summary>
    [MessagePackObject]
    public class Asset
    {
        [Key("SourceFile")]
        public string SourceFile { get; set; }
        [Key("BoneIndices")]
        public List<int> DynamicBoneIndices { get; set; }
        [Key("ObjectKey")]
        public int Identifier { get; set; } // in Studio: dictKey | on Character: AccessorySlot
        [Key("Scale")]
        public float[] Scale { get; set; } = new float[3];
        [Key("HasBones")]
        public bool HasBones { get; set; }
        [Key("perRendererMaterials")]
        public bool PerRendererMaterials { get; set; } = false;
        [Key("doFbxTranslation")]
        [Obsolete] public bool DoFbxTranslation { get; set; } = false;

        /// <summary>
        /// Creates the save representation of a finished load process.
        /// </summary>
        internal static Asset FromLoadProcess(LoadProcess loadProcess, int identifier)
        {
            Import import = loadProcess.Import;
            var asset = new Asset
            {
                SourceFile = import.SourceIdentifier,
                DynamicBoneIndices = new List<int>(),
                Identifier = identifier,
                Scale = new[] { loadProcess.Scale.x, loadProcess.Scale.y, loadProcess.Scale.z },
                HasBones = import.HasBones,
                PerRendererMaterials = import.PerRendererMaterials
            };
            for (int i = 0; i < import.BoneNodes.Count; i++)
            {
                if (import.BoneNodes[i].IsDynamicRoot) asset.DynamicBoneIndices.Add(i);
            }
            return asset;
        }

        internal UnityEngine.Vector3 ScaleVector => new UnityEngine.Vector3(Scale[0], Scale[1], Scale[2]);
    }
}
