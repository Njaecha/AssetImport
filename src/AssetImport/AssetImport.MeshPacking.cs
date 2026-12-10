using System;
using System.Collections.Generic;
using System.Linq;
using MessagePack;

namespace AssetImport
{
    /// <summary>
    /// Storage format of <see cref="SerializedMesh"/>. Arrays are stored as raw little-endian byte blocks, "shuffled" by byte
    /// position (all first bytes of every value, then all second bytes, ...) so LZ4 can compress them; integers use the
    /// smallest width that fits. Lossless.
    /// </summary>
    [MessagePackObject]
    public class PackedMesh
    {
        internal const int CurrentVersion = 2;

        [Key(0)] public int Version = CurrentVersion;
        [Key(1)] public string Name;
        [Key(2)] public bool IndexFormat32;
        [Key(3)] public int VertexCount;
        [Key(4)] public byte[] Vertices;
        [Key(5)] public byte[] Normals;
        [Key(6)] public byte[] Tangents;
        [Key(7)] public byte[] Colors;
        [Key(8)] public List<PackedUv> Uvs = new List<PackedUv>();
        [Key(9)] public int IndexWidth; // bytes per vertex index (triangles, blendshape vertices)
        [Key(10)] public List<PackedSubMesh> SubMeshes = new List<PackedSubMesh>();
        [Key(11)] public byte[] Bindposes;
        [Key(12)] public byte[] BonesPerVertex;
        [Key(13)] public int BoneIndexWidth;
        [Key(14)] public byte[] BoneWeightIndices;
        [Key(15)] public byte[] BoneWeightValues;
        [Key(16)] public string[] BoneNames;
        [Key(17)] public string RootBoneName;
        [Key(18)] public List<PackedBlendShape> BlendShapes = new List<PackedBlendShape>();
        [Key(19)] public float[] Bounds;

        [MessagePackObject]
        public class PackedUv
        {
            [Key(0)] public int Channel;
            [Key(1)] public int Dimension;
            [Key(2)] public byte[] Values;
        }

        [MessagePackObject]
        public class PackedSubMesh
        {
            [Key(0)] public int Topology;
            [Key(1)] public byte[] Indices;
        }

        [MessagePackObject]
        public class PackedBlendShape
        {
            [Key(0)] public string Name;
            [Key(1)] public List<PackedFrame> Frames = new List<PackedFrame>();
        }

        [MessagePackObject]
        public class PackedFrame
        {
            [Key(0)] public float Weight;
            [Key(1)] public byte[] VertexIndices; // ascending, stored as differences to the previous index
            [Key(2)] public byte[] DeltaVertices;
            [Key(3)] public byte[] DeltaNormals;
            [Key(4)] public byte[] DeltaTangents;
        }

        // ==== conversion ====

        internal static PackedMesh Pack(SerializedMesh m)
        {
            int vertexCount = m.VertexCount;
            int indexWidth = vertexCount <= 0x10000 ? 2 : 4;
            int maxBoneIndex = m.BoneWeightIndices == null || m.BoneWeightIndices.Length == 0 ? 0 : m.BoneWeightIndices.Max();
            int boneIndexWidth = maxBoneIndex < 0x100 ? 1 : maxBoneIndex < 0x10000 ? 2 : 4;

            return new PackedMesh
            {
                Name = m.Name,
                IndexFormat32 = m.IndexFormat32,
                VertexCount = vertexCount,
                Vertices = PackFloats(m.Vertices),
                Normals = PackFloats(m.Normals),
                Tangents = PackFloats(m.Tangents),
                Colors = PackFloats(m.Colors),
                Uvs = m.Uvs.Select(uv => new PackedUv { Channel = uv.Channel, Dimension = uv.Dimension, Values = PackFloats(uv.Values) }).ToList(),
                IndexWidth = indexWidth,
                SubMeshes = m.SubMeshes.Select(s => new PackedSubMesh { Topology = s.Topology, Indices = PackInts(s.Indices, indexWidth) }).ToList(),
                Bindposes = PackFloats(m.Bindposes),
                BonesPerVertex = m.BonesPerVertex,
                BoneIndexWidth = boneIndexWidth,
                BoneWeightIndices = PackInts(m.BoneWeightIndices, boneIndexWidth),
                BoneWeightValues = PackFloats(m.BoneWeightValues),
                BoneNames = m.BoneNames,
                RootBoneName = m.RootBoneName,
                BlendShapes = m.BlendShapes.Select(bs => new PackedBlendShape
                {
                    Name = bs.Name,
                    Frames = bs.Frames.Select(f => new PackedFrame
                    {
                        Weight = f.Weight,
                        VertexIndices = PackInts(Differences(f.VertexIndices), indexWidth),
                        DeltaVertices = PackFloats(f.DeltaVertices),
                        DeltaNormals = PackFloats(f.DeltaNormals),
                        DeltaTangents = PackFloats(f.DeltaTangents)
                    }).ToList()
                }).ToList(),
                Bounds = m.Bounds
            };
        }

        internal SerializedMesh Unpack()
        {
            if (Version != CurrentVersion) throw new NotSupportedException($"mesh data version {Version} is not supported");

            return new SerializedMesh
            {
                Name = Name,
                IndexFormat32 = IndexFormat32,
                Vertices = UnpackFloats(Vertices),
                Normals = UnpackFloats(Normals),
                Tangents = UnpackFloats(Tangents),
                Colors = UnpackFloats(Colors),
                Uvs = Uvs.Select(uv => new SerializedMesh.UvChannel { Channel = uv.Channel, Dimension = uv.Dimension, Values = UnpackFloats(uv.Values) }).ToList(),
                SubMeshes = SubMeshes.Select(s => new SerializedMesh.SubMesh { Topology = s.Topology, Indices = UnpackInts(s.Indices, IndexWidth) }).ToList(),
                Bindposes = UnpackFloats(Bindposes),
                BonesPerVertex = BonesPerVertex,
                BoneWeightIndices = UnpackInts(BoneWeightIndices, BoneIndexWidth),
                BoneWeightValues = UnpackFloats(BoneWeightValues),
                BoneNames = BoneNames,
                RootBoneName = RootBoneName,
                BlendShapes = BlendShapes.Select(bs => new SerializedMesh.BlendShape
                {
                    Name = bs.Name,
                    Frames = bs.Frames.Select(f => new SerializedMesh.BlendShapeFrame
                    {
                        Weight = f.Weight,
                        VertexIndices = Accumulate(UnpackInts(f.VertexIndices, IndexWidth)),
                        DeltaVertices = UnpackFloats(f.DeltaVertices),
                        DeltaNormals = UnpackFloats(f.DeltaNormals),
                        DeltaTangents = UnpackFloats(f.DeltaTangents)
                    }).ToList()
                }).ToList(),
                Bounds = Bounds
            };
        }

        // ==== byte blocks ====

        private static byte[] PackFloats(float[] values)
        {
            if (values == null) return null;
            var raw = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, raw, 0, raw.Length);
            return Shuffle(raw, 4);
        }

        private static float[] UnpackFloats(byte[] packed)
        {
            if (packed == null) return null;
            byte[] raw = Unshuffle(packed, 4);
            var values = new float[raw.Length / 4];
            Buffer.BlockCopy(raw, 0, values, 0, raw.Length);
            return values;
        }

        private static byte[] PackInts(int[] values, int width)
        {
            if (values == null) return null;
            var raw = new byte[values.Length * width];
            for (int i = 0; i < values.Length; i++)
            {
                int v = values[i];
                for (int b = 0; b < width; b++) raw[i * width + b] = (byte)(v >> (8 * b));
            }
            return Shuffle(raw, width);
        }

        private static int[] UnpackInts(byte[] packed, int width)
        {
            if (packed == null) return null;
            byte[] raw = Unshuffle(packed, width);
            var values = new int[raw.Length / width];
            for (int i = 0; i < values.Length; i++)
            {
                int v = 0;
                for (int b = 0; b < width; b++) v |= raw[i * width + b] << (8 * b);
                values[i] = v;
            }
            return values;
        }

        /// <summary>Groups the bytes of fixed-size values by byte position.</summary>
        private static byte[] Shuffle(byte[] raw, int stride)
        {
            if (stride <= 1) return raw;
            int count = raw.Length / stride;
            var shuffled = new byte[raw.Length];
            for (int i = 0; i < count; i++)
                for (int b = 0; b < stride; b++)
                    shuffled[b * count + i] = raw[i * stride + b];
            return shuffled;
        }

        private static byte[] Unshuffle(byte[] shuffled, int stride)
        {
            if (stride <= 1) return shuffled;
            int count = shuffled.Length / stride;
            var raw = new byte[shuffled.Length];
            for (int i = 0; i < count; i++)
                for (int b = 0; b < stride; b++)
                    raw[i * stride + b] = shuffled[b * count + i];
            return raw;
        }

        private static int[] Differences(int[] ascending)
        {
            if (ascending == null) return null;
            var d = new int[ascending.Length];
            for (int i = 0; i < d.Length; i++) d[i] = i == 0 ? ascending[0] : ascending[i] - ascending[i - 1];
            return d;
        }

        private static int[] Accumulate(int[] differences)
        {
            if (differences == null) return null;
            var a = new int[differences.Length];
            for (int i = 0; i < a.Length; i++) a[i] = i == 0 ? differences[0] : a[i - 1] + differences[i];
            return a;
        }
    }
}
