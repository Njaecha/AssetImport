using System;
using System.Collections.Generic;
using System.Linq;
using MessagePack;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace AssetImport
{
    /// <summary>
    /// A Unity <see cref="Mesh"/> (plus the bone names of its renderer) in a form that can be stored in cards and scenes.
    /// Stored as <see cref="PackedMesh"/> (LZ4) in the RAM cache / Files list, referenced by hash from <see cref="MeshSwapRecord.MeshHash"/>.
    /// Blendshape deltas are stored sparsely (only vertices that move).
    /// </summary>
    public class SerializedMesh
    {
        internal const string FileExtension = ".aimesh";

        public string Name;
        public bool IndexFormat32;
        public float[] Vertices;  // xyz
        public float[] Normals;   // xyz or null
        public float[] Tangents;  // xyzw or null
        public float[] Colors;    // rgba or null
        public List<UvChannel> Uvs = new List<UvChannel>();
        public List<SubMesh> SubMeshes = new List<SubMesh>();
        public float[] Bindposes; // 16 per bone, column-major, or null
        public byte[] BonesPerVertex; // or null
        public int[] BoneWeightIndices;
        public float[] BoneWeightValues;
        public string[] BoneNames; // bone names of the renderer, matching the bindposes; or null
        public string RootBoneName;
        public List<BlendShape> BlendShapes = new List<BlendShape>();
        public float[] Bounds; // center xyz, size xyz

        public class UvChannel
        {
            public int Channel;
            public int Dimension; // 2-4
            public float[] Values;
        }

        public class SubMesh
        {
            public int Topology;
            public int[] Indices;
        }

        public class BlendShape
        {
            public string Name;
            public List<BlendShapeFrame> Frames = new List<BlendShapeFrame>();
        }

        public class BlendShapeFrame
        {
            public float Weight;
            public int[] VertexIndices; // vertices with a non-zero delta
            public float[] DeltaVertices; // xyz per entry in VertexIndices
            public float[] DeltaNormals; // xyz per entry, or null
            public float[] DeltaTangents; // xyz per entry, or null
        }

        public int VertexCount => Vertices == null ? 0 : Vertices.Length / 3;

        // ==== capture ====

        /// <summary>
        /// Captures a mesh. Works for meshes marked as not readable too (KKAPI MeshUtils).
        /// </summary>
        /// <param name="bones">Bones of the renderer the mesh is meant for (same order as the bindposes); null for static meshes.</param>
        /// <param name="rootBone">Root bone of that renderer, if any.</param>
        public static SerializedMesh FromMesh(Mesh mesh, Transform[] bones = null, Transform rootBone = null)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            using (KKAPI.Utilities.MeshUtils.ForceReadable())
                return Capture(mesh, bones, rootBone);
        }

        private static SerializedMesh Capture(Mesh mesh, Transform[] bones, Transform rootBone)
        {
            int vertexCount = mesh.vertexCount;
            var sm = new SerializedMesh
            {
                Name = mesh.name,
                IndexFormat32 = mesh.indexFormat == IndexFormat.UInt32,
                Vertices = Flatten(mesh.vertices),
                Normals = mesh.normals.Length == vertexCount ? Flatten(mesh.normals) : null,
                Tangents = mesh.tangents.Length == vertexCount ? Flatten(mesh.tangents) : null,
                Colors = mesh.colors.Length == vertexCount ? Flatten(mesh.colors) : null,
                RootBoneName = rootBone ? rootBone.name : null,
                Bounds = new[] { mesh.bounds.center.x, mesh.bounds.center.y, mesh.bounds.center.z, mesh.bounds.size.x, mesh.bounds.size.y, mesh.bounds.size.z }
            };

            // uvs
            for (int ch = 0; ch < 8; ch++)
            {
                var attribute = (VertexAttribute)((int)VertexAttribute.TexCoord0 + ch);
                if (!mesh.HasVertexAttribute(attribute)) continue;
                int dim = mesh.GetVertexAttributeDimension(attribute);
                var uvs = new List<Vector4>();
                mesh.GetUVs(ch, uvs);
                var values = new float[uvs.Count * dim];
                for (int i = 0; i < uvs.Count; i++)
                    for (int d = 0; d < dim; d++)
                        values[i * dim + d] = uvs[i][d];
                sm.Uvs.Add(new UvChannel { Channel = ch, Dimension = dim, Values = values });
            }

            // submeshes
            for (int i = 0; i < mesh.subMeshCount; i++)
                sm.SubMeshes.Add(new SubMesh { Topology = (int)mesh.GetTopology(i), Indices = mesh.GetIndices(i) });

            // skinning
            if (mesh.bindposes.Length > 0)
            {
                sm.Bindposes = mesh.bindposes.SelectMany(m => new[]
                {
                    m.m00, m.m10, m.m20, m.m30, m.m01, m.m11, m.m21, m.m31,
                    m.m02, m.m12, m.m22, m.m32, m.m03, m.m13, m.m23, m.m33
                }).ToArray();
                sm.BoneNames = bones?.Select(b => b ? b.name : null).ToArray();
                if (sm.BoneNames != null && sm.BoneNames.Length != mesh.bindposes.Length)
                    throw new ArgumentException($"Mesh {mesh.name} has {mesh.bindposes.Length} bindposes but {sm.BoneNames.Length} bones were given.");
            }
            NativeArray<byte> bonesPerVertex = mesh.GetBonesPerVertex();
            if (bonesPerVertex.Length > 0)
            {
                sm.BonesPerVertex = bonesPerVertex.ToArray();
                NativeArray<BoneWeight1> weights = mesh.GetAllBoneWeights();
                sm.BoneWeightIndices = new int[weights.Length];
                sm.BoneWeightValues = new float[weights.Length];
                for (int i = 0; i < weights.Length; i++)
                {
                    sm.BoneWeightIndices[i] = weights[i].boneIndex;
                    sm.BoneWeightValues[i] = weights[i].weight;
                }
            }

            // blendshapes (sparse)
            var dv = new Vector3[vertexCount];
            var dn = new Vector3[vertexCount];
            var dt = new Vector3[vertexCount];
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                var bs = new BlendShape { Name = mesh.GetBlendShapeName(shape) };
                for (int frame = 0; frame < mesh.GetBlendShapeFrameCount(shape); frame++)
                {
                    mesh.GetBlendShapeFrameVertices(shape, frame, dv, dn, dt);
                    bs.Frames.Add(SparseFrame(mesh.GetBlendShapeFrameWeight(shape, frame), dv, dn, dt));
                }
                sm.BlendShapes.Add(bs);
            }

            return sm;
        }

        private static BlendShapeFrame SparseFrame(float weight, Vector3[] dv, Vector3[] dn, Vector3[] dt)
        {
            var indices = new List<int>();
            bool anyNormals = false, anyTangents = false;
            for (int i = 0; i < dv.Length; i++)
            {
                bool n = dn[i] != Vector3.zero, t = dt[i] != Vector3.zero;
                anyNormals |= n;
                anyTangents |= t;
                if (dv[i] != Vector3.zero || n || t) indices.Add(i);
            }
            return new BlendShapeFrame
            {
                Weight = weight,
                VertexIndices = indices.ToArray(),
                DeltaVertices = Gather(dv, indices),
                DeltaNormals = anyNormals ? Gather(dn, indices) : null,
                DeltaTangents = anyTangents ? Gather(dt, indices) : null
            };
        }

        // ==== rebuild ====

        /// <summary>
        /// Builds a new Unity mesh from this data.
        /// </summary>
        public Mesh ToMesh()
        {
            var mesh = new Mesh { name = Name };
            int vertexCount = Vertices.Length / 3;
            mesh.indexFormat = IndexFormat32 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            mesh.vertices = ToVector3(Vertices);
            if (Normals != null) mesh.normals = ToVector3(Normals);
            if (Tangents != null) mesh.tangents = ToVector4(Tangents);
            if (Colors != null) mesh.colors = ToVector4(Colors).Select(v => (Color)v).ToArray();

            foreach (UvChannel uv in Uvs)
            {
                var values = new List<Vector4>(vertexCount);
                for (int i = 0; i < vertexCount; i++)
                {
                    var v = new Vector4();
                    for (int d = 0; d < uv.Dimension; d++) v[d] = uv.Values[i * uv.Dimension + d];
                    values.Add(v);
                }
                switch (uv.Dimension)
                {
                    case 2: mesh.SetUVs(uv.Channel, values.Select(v => (Vector2)v).ToList()); break;
                    case 3: mesh.SetUVs(uv.Channel, values.Select(v => (Vector3)v).ToList()); break;
                    default: mesh.SetUVs(uv.Channel, values); break;
                }
            }

            mesh.subMeshCount = SubMeshes.Count;
            for (int i = 0; i < SubMeshes.Count; i++)
                mesh.SetIndices(SubMeshes[i].Indices, (MeshTopology)SubMeshes[i].Topology, i, false);

            if (Bindposes != null)
            {
                var bindposes = new Matrix4x4[Bindposes.Length / 16];
                for (int b = 0; b < bindposes.Length; b++)
                {
                    var m = new Matrix4x4();
                    for (int c = 0; c < 4; c++)
                        m.SetColumn(c, new Vector4(Bindposes[b * 16 + c * 4], Bindposes[b * 16 + c * 4 + 1], Bindposes[b * 16 + c * 4 + 2], Bindposes[b * 16 + c * 4 + 3]));
                    bindposes[b] = m;
                }
                mesh.bindposes = bindposes;
            }
            if (BonesPerVertex != null)
            {
                var weights = new BoneWeight1[BoneWeightIndices.Length];
                for (int i = 0; i < weights.Length; i++)
                    weights[i] = new BoneWeight1 { boneIndex = BoneWeightIndices[i], weight = BoneWeightValues[i] };
                using (var perVertex = new NativeArray<byte>(BonesPerVertex, Allocator.Temp))
                using (var weightArray = new NativeArray<BoneWeight1>(weights, Allocator.Temp))
                {
                    mesh.SetBoneWeights(perVertex, weightArray);
                }
            }

            var dv = new Vector3[vertexCount];
            var dn = new Vector3[vertexCount];
            var dt = new Vector3[vertexCount];
            foreach (BlendShape bs in BlendShapes)
            {
                foreach (BlendShapeFrame frame in bs.Frames)
                {
                    Array.Clear(dv, 0, vertexCount);
                    Array.Clear(dn, 0, vertexCount);
                    Array.Clear(dt, 0, vertexCount);
                    for (int k = 0; k < frame.VertexIndices.Length; k++)
                    {
                        int i = frame.VertexIndices[k];
                        dv[i] = new Vector3(frame.DeltaVertices[k * 3], frame.DeltaVertices[k * 3 + 1], frame.DeltaVertices[k * 3 + 2]);
                        if (frame.DeltaNormals != null) dn[i] = new Vector3(frame.DeltaNormals[k * 3], frame.DeltaNormals[k * 3 + 1], frame.DeltaNormals[k * 3 + 2]);
                        if (frame.DeltaTangents != null) dt[i] = new Vector3(frame.DeltaTangents[k * 3], frame.DeltaTangents[k * 3 + 1], frame.DeltaTangents[k * 3 + 2]);
                    }
                    mesh.AddBlendShapeFrame(bs.Name, frame.Weight, dv, frame.DeltaNormals != null ? dn : null, frame.DeltaTangents != null ? dt : null);
                }
            }

            if (Bounds != null) mesh.bounds = new Bounds(new Vector3(Bounds[0], Bounds[1], Bounds[2]), new Vector3(Bounds[3], Bounds[4], Bounds[5]));
            else mesh.RecalculateBounds();

            return mesh;
        }

        // ==== storage ====

        public byte[] ToBytes() => LZ4MessagePackSerializer.Serialize(PackedMesh.Pack(this));

        public static SerializedMesh FromBytes(byte[] bytes) => LZ4MessagePackSerializer.Deserialize<PackedMesh>(bytes).Unpack();

        /// <summary>Stores the mesh in the RAM cache and returns its hash (identical meshes share one entry).</summary>
        internal string ToCache()
        {
            byte[] bytes = ToBytes();
            AssetImport.Logger.LogDebug($"Stored mesh {Name}: {VertexCount} vertices, {BlendShapes.Count} blendshapes, {bytes.Length / 1024f:F1} KB");
            return RamCacheUtility.ToCache(bytes, (Name ?? "mesh") + FileExtension, null);
        }

        private static readonly Dictionary<string, SerializedMesh> DeserializedCache = new Dictionary<string, SerializedMesh>();

        /// <summary>Reads a mesh from the RAM cache by hash. Deserialized meshes are kept, cleared with <see cref="ClearDeserializedCache"/>.</summary>
        internal static SerializedMesh FromCache(string hash)
        {
            if (hash == null) return null;
            if (DeserializedCache.TryGetValue(hash, out SerializedMesh cached)) return cached;
            byte[] bytes = RamCacheUtility.GetFileBlob(hash);
            if (bytes == null) return null;
            SerializedMesh mesh;
            try
            {
                mesh = FromBytes(bytes);
            }
            catch (Exception ex)
            {
                AssetImport.Logger.LogError($"Could not read stored mesh {RamCacheUtility.GetFileName(hash)}: {ex.Message}");
                return null;
            }
            DeserializedCache[hash] = mesh;
            return mesh;
        }

        internal static void ClearDeserializedCache() => DeserializedCache.Clear();

        // ==== helpers ====

        private static float[] Flatten(Vector3[] a)
        {
            var r = new float[a.Length * 3];
            for (int i = 0; i < a.Length; i++) { r[i * 3] = a[i].x; r[i * 3 + 1] = a[i].y; r[i * 3 + 2] = a[i].z; }
            return r;
        }

        private static float[] Flatten(Vector4[] a)
        {
            var r = new float[a.Length * 4];
            for (int i = 0; i < a.Length; i++) { r[i * 4] = a[i].x; r[i * 4 + 1] = a[i].y; r[i * 4 + 2] = a[i].z; r[i * 4 + 3] = a[i].w; }
            return r;
        }

        private static float[] Flatten(Color[] a) => Flatten(a.Select(c => (Vector4)c).ToArray());

        private static float[] Gather(Vector3[] a, List<int> indices)
        {
            var r = new float[indices.Count * 3];
            for (int k = 0; k < indices.Count; k++) { Vector3 v = a[indices[k]]; r[k * 3] = v.x; r[k * 3 + 1] = v.y; r[k * 3 + 2] = v.z; }
            return r;
        }

        private static Vector3[] ToVector3(float[] f)
        {
            var r = new Vector3[f.Length / 3];
            for (int i = 0; i < r.Length; i++) r[i] = new Vector3(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]);
            return r;
        }

        private static Vector4[] ToVector4(float[] f)
        {
            var r = new Vector4[f.Length / 4];
            for (int i = 0; i < r.Length; i++) r[i] = new Vector4(f[i * 4], f[i * 4 + 1], f[i * 4 + 2], f[i * 4 + 3]);
            return r;
        }
    }
}
