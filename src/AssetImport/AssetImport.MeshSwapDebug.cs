#if DEBUG
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using KKAPI.Maker;
using KKAPI.Studio;
using UnityEngine;

namespace AssetImport
{
    /// <summary>
    /// Debug builds only: toggles a test mesh swap on the body, face and top of the Maker character
    /// (or the first selected Studio character). The test mesh is the current mesh plus one unused vertex,
    /// so it looks identical but changes the vertex count. Goes through <see cref="MeshSwapApi"/> only.
    /// </summary>
    internal class MeshSwapDebug : MonoBehaviour
    {
        private const string TestGuid = "org.njaecha.plugins.assetimport.meshswaptest";

        private static ConfigEntry<KeyboardShortcut> _toggleKey;

        internal static void Init(AssetImport plugin)
        {
            _toggleKey = plugin.Config.Bind("Debug", "Toggle test mesh swap", new KeyboardShortcut(KeyCode.M, KeyCode.LeftControl, KeyCode.LeftAlt),
                "Debug builds only: toggles a test swap (current mesh + 1 unused vertex) on body, face and top of the Maker / selected Studio character.");
            plugin.gameObject.AddComponent<MeshSwapDebug>();

            MeshSwapApi.MeshSwapApplied += (s, e) => AssetImport.Logger.LogInfo($"[MeshSwapTest] applied {e.Swap} on {e.Renderer?.name}");
            MeshSwapApi.MeshSwapSkipped += (s, e) => AssetImport.Logger.LogWarning($"[MeshSwapTest] skipped {e.Swap}: {e.Status}");
            MeshSwapApi.MeshSwapRemoved += (s, e) => AssetImport.Logger.LogInfo($"[MeshSwapTest] removed {e.Swap}");
        }

        private void Update()
        {
            if (_toggleKey == null || !_toggleKey.Value.IsDown()) return;

            ChaControl chaControl = MakerAPI.InsideAndLoaded
                ? MakerAPI.GetCharacterControl()
                : StudioAPI.InsideStudio ? StudioAPI.GetSelectedCharacters().FirstOrDefault()?.GetChaControl() : null;
            if (!chaControl)
            {
                AssetImport.Logger.LogMessage("[MeshSwapTest] no character (Maker character or selected Studio character)");
                return;
            }

            foreach (Renderer renderer in TestRenderers(chaControl))
                Toggle(chaControl, renderer);
        }

        private static IEnumerable<Renderer> TestRenderers(ChaControl chaControl)
        {
            Renderer body = chaControl.objBody
                ? chaControl.objBody.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == "o_body_a")
                : null;
            if (body) yield return body;
            if (chaControl.rendFace) yield return chaControl.rendFace;
            GameObject top = chaControl.objClothes[0];
            Renderer topRenderer = top ? top.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault() : null;
            if (topRenderer) yield return topRenderer;
        }

        private static void Toggle(ChaControl chaControl, Renderer renderer)
        {
            if (MeshSwapApi.GetSwap(chaControl, renderer) != null)
            {
                bool removed = MeshSwapApi.RemoveSwap(chaControl, renderer);
                AssetImport.Logger.LogMessage($"[MeshSwapTest] {renderer.name}: removed = {removed}");
                return;
            }

            Mesh current = MeshSwapper.GetMesh(renderer);
            if (!current) return;
            if (!current.isReadable)
            {
                AssetImport.Logger.LogMessage($"[MeshSwapTest] {renderer.name}: mesh {current.name} is not readable");
                return;
            }

            Transform[] bones = renderer is SkinnedMeshRenderer smr ? smr.bones : null;
            SerializedMesh data = SerializedMesh.FromMesh(current, current.bindposes.Length > 0 ? bones : null);
            AddUnusedVertex(data);
            Mesh testMesh = data.ToMesh();
            testMesh.name = current.name;

            int driven = MeshSwapApi.GetGameDrivenBlendShapeCount(renderer);
            MeshSwapResult result = MeshSwapApi.SwapMesh(chaControl, renderer, testMesh, BlendShapeMode.Preserve, TestGuid, new byte[] { 1, 2, 3 });
            Destroy(testMesh);
            AssetImport.Logger.LogMessage($"[MeshSwapTest] {renderer.name}: {current.vertexCount} -> {data.VertexCount} vertices, " +
                                          $"{current.blendShapeCount} blendshapes ({driven} game-driven): {result}");
        }

        /// <summary>Appends a copy of vertex 0 that no triangle uses.</summary>
        private static void AddUnusedVertex(SerializedMesh data)
        {
            data.Vertices = Append(data.Vertices, 3);
            if (data.Normals != null) data.Normals = Append(data.Normals, 3);
            if (data.Tangents != null) data.Tangents = Append(data.Tangents, 4);
            if (data.Colors != null) data.Colors = Append(data.Colors, 4);
            foreach (SerializedMesh.UvChannel uv in data.Uvs) uv.Values = Append(uv.Values, uv.Dimension);
            if (data.BonesPerVertex != null && data.BonesPerVertex.Length > 0)
            {
                int first = data.BonesPerVertex[0];
                data.BonesPerVertex = data.BonesPerVertex.Concat(new[] { data.BonesPerVertex[0] }).ToArray();
                data.BoneWeightIndices = data.BoneWeightIndices.Concat(data.BoneWeightIndices.Take(first)).ToArray();
                data.BoneWeightValues = data.BoneWeightValues.Concat(data.BoneWeightValues.Take(first)).ToArray();
            }
            // blendshape frames are sparse: the new vertex simply has no delta
        }

        private static float[] Append(float[] values, int stride) => values.Concat(values.Take(stride)).ToArray();
    }
}
#endif
