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
        private static ConfigEntry<KeyboardShortcut> _probeKey;

        internal static void Init(AssetImport plugin)
        {
            _toggleKey = plugin.Config.Bind("Debug", "Toggle test mesh swap", new KeyboardShortcut(KeyCode.M, KeyCode.LeftControl, KeyCode.LeftAlt),
                "Debug builds only: toggles a test swap (current mesh + 1 unused vertex) on body, face and top of the Maker / selected Studio character.");
            _probeKey = plugin.Config.Bind("Debug", "Probe mesh readability", new KeyboardShortcut(KeyCode.R, KeyCode.LeftControl, KeyCode.LeftAlt),
                "Debug builds only: reads body, face and top mesh without and with MeshUtils.ForceReadable and logs what comes back.");
            plugin.gameObject.AddComponent<MeshSwapDebug>();

            MeshSwapApi.MeshSwapApplied += (s, e) => AssetImport.Logger.LogInfo($"[MeshSwapTest] applied {e.Swap} on {e.Renderer?.name}");
            MeshSwapApi.MeshSwapSkipped += (s, e) => AssetImport.Logger.LogWarning($"[MeshSwapTest] skipped {e.Swap}: {e.Status}");
            MeshSwapApi.MeshSwapRemoved += (s, e) => AssetImport.Logger.LogInfo($"[MeshSwapTest] removed {e.Swap} ({e.RemovalReason})");
        }

        private void Update()
        {
            bool toggle = _toggleKey != null && _toggleKey.Value.IsDown();
            bool probe = _probeKey != null && _probeKey.Value.IsDown();
            if (!toggle && !probe) return;

            ChaControl chaControl = MakerAPI.InsideAndLoaded
                ? MakerAPI.GetCharacterControl()
                : StudioAPI.InsideStudio ? StudioAPI.GetSelectedCharacters().FirstOrDefault()?.GetChaControl() : null;
            if (!chaControl)
            {
                AssetImport.Logger.LogMessage("[MeshSwapTest] no character (Maker character or selected Studio character)");
                return;
            }

            foreach (Renderer renderer in TestRenderers(chaControl))
            {
                if (probe) Probe(renderer);
                else Toggle(chaControl, renderer);
            }
        }

        /// <summary>Reads the renderer's mesh without and with <see cref="KKAPI.Utilities.MeshUtils.ForceReadable"/> and logs what comes back.</summary>
        private static void Probe(Renderer renderer)
        {
            Mesh mesh = MeshSwapper.GetMesh(renderer);
            if (!mesh) return;
            string Read(string label)
            {
                try
                {
                    int shapes = mesh.blendShapeCount;
                    float shapeDelta = 0f;
                    if (shapes > 0)
                    {
                        var dv = new Vector3[mesh.vertexCount];
                        mesh.GetBlendShapeFrameVertices(0, 0, dv, null, null);
                        shapeDelta = dv.Sum(v => v.magnitude);
                    }
                    Vector3[] vertices = mesh.vertices;
                    float checksum = vertices.Sum(v => v.x + v.y + v.z);
                    return $"{label}: vertices {vertices.Length}, normals {mesh.normals.Length}, tangents {mesh.tangents.Length}, uv {mesh.uv.Length}, " +
                           $"indices(0) {(mesh.subMeshCount > 0 ? mesh.GetIndices(0).Length : 0)}, boneWeights {mesh.boneWeights.Length}, " +
                           $"bonesPerVertex {mesh.GetBonesPerVertex().Length}, shapes {shapes} ('{(shapes > 0 ? mesh.GetBlendShapeName(0) : "-")}' delta sum {shapeDelta:F4}), " +
                           $"vertex checksum {checksum:F4}";
                }
                catch (System.Exception ex)
                {
                    return $"{label}: exception {ex.GetType().Name}: {ex.Message}";
                }
            }

            string without = Read("plain ");
            string with;
            using (KKAPI.Utilities.MeshUtils.ForceReadable()) with = Read("forced");
            string after = Read("after ");
            AssetImport.Logger.LogMessage($"[ReadProbe] {renderer.name} / mesh '{mesh.name}' isReadable={mesh.isReadable} vertexCount={mesh.vertexCount} subMeshes={mesh.subMeshCount}");
            AssetImport.Logger.LogInfo($"[ReadProbe]   {without}");
            AssetImport.Logger.LogInfo($"[ReadProbe]   {with}");
            AssetImport.Logger.LogInfo($"[ReadProbe]   {after}");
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
