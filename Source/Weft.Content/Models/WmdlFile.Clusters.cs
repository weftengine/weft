using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Formats;

namespace Weft.Content.Models;

/// <summary>The meshes' cluster hierarchies in a model file (version 5): two counts a mesh at the end of <c>META</c>, the levels' indices after the mesh's own in its index block, and the clusters in <c>CLUS</c>.</summary>
public sealed partial class WmdlFile
{
    /// <summary>The kind of the block that holds the clusters of every mesh that has a hierarchy, mesh after mesh: <c>CLUS</c>.</summary>
    public static readonly uint ClusterKindId = BinaryAsset.Fourcc("CLUS");

    /// <summary>
    /// The size of a cluster in <c>CLUS</c>: its first index and its index count (two <c>u32</c>), its level (<c>i32</c>), its sphere (four <c>f32</c>), its error (<c>f32</c>), its parent's sphere (four <c>f32</c>) and its
    /// parent's error (<c>f32</c>, infinite for a cluster nothing replaces), little-endian.
    /// </summary>
    public const int ClusterRecordSize = 52;

    /// <summary>Reads each mesh's count of level-of-detail indices and of clusters (both 0 for a mesh without a hierarchy).</summary>
    private static void ReadClusterCounts(MetaReader meta, Mesh[] meshes)
    {
        for (int i = 0; i < meshes.Length; i++)
        {
            Mesh mesh = meshes[i] with { LodIndexCount = meta.ToInt(meta.U32()), ClusterCount = meta.ToInt(meta.U32()) };
            if (mesh.ClusterCount == 0 && mesh.LodIndexCount != 0)
            {
                throw Wrong(meta.Origin, $"has mesh '{Clean(mesh.Name)}' with indices of levels of detail and no clusters");
            }

            meshes[i] = mesh;
        }
    }

    /// <summary>The bytes of <c>CLUS</c> when decoded: 0 when no mesh has a hierarchy.</summary>
    private static long ClusterBlockBytes(Mesh[] meshes)
    {
        long clusters = 0;
        foreach (Mesh mesh in meshes)
        {
            clusters += mesh.ClusterCount;
        }

        return clusters * ClusterRecordSize;
    }

    /// <summary>Checks the <c>CLUS</c> block against the size the counts imply, and returns the bytes it decodes to.</summary>
    private static long CheckClusterBlock(BinaryBlock block, long bytes, string name)
    {
        if (block.Kind != ClusterKindId)
        {
            throw Wrong(name, $"has the block '{block.KindName}' where 'CLUS' belongs");
        }

        if (block.RawSize != bytes || block.Codec is not (BlockCodec.None or BlockCodec.Zstd) || block.Stride != 0 || block.Flags != 0)
        {
            throw Wrong(name, $"has a block 'CLUS' that is not the {bytes} bytes of its clusters, stored as they are or in zstd");
        }

        if (block.RawSize > ExpansionFloorBytes && block.RawSize / MaxExpansion > block.StoredSize)
        {
            throw Wrong(name, $"has block 'CLUS' of {block.StoredSize} bytes that decodes to {block.RawSize}: more than {MaxExpansion} times its size, which no clusters do");
        }

        return block.RawSize;
    }

    /// <summary>The <c>CLUS</c> block: the clusters of each mesh that has a hierarchy, in the order of the meshes.</summary>
    private static byte[] ClusterBlock(IReadOnlyList<MeshData> meshes)
    {
        var records = new List<ClusterData>();
        foreach (MeshData mesh in meshes)
        {
            records.AddRange(mesh.Clusters?.Clusters ?? []);
        }

        byte[] bytes = new byte[records.Count * ClusterRecordSize];
        for (int i = 0; i < records.Count; i++)
        {
            ClusterData cluster = records[i];
            Span<byte> record = bytes.AsSpan(i * ClusterRecordSize, ClusterRecordSize);
            BinaryPrimitives.WriteUInt32LittleEndian(record, cluster.FirstIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(record[4..], cluster.IndexCount);
            BinaryPrimitives.WriteInt32LittleEndian(record[8..], cluster.Level);
            WriteVector(record[12..], cluster.Bounds);
            BinaryPrimitives.WriteSingleLittleEndian(record[28..], cluster.Error);
            WriteVector(record[32..], cluster.ParentBounds);
            BinaryPrimitives.WriteSingleLittleEndian(record[48..], cluster.ParentError);
        }

        return bytes;

        static void WriteVector(Span<byte> to, Vector4 v)
        {
            BinaryPrimitives.WriteSingleLittleEndian(to, v.X);
            BinaryPrimitives.WriteSingleLittleEndian(to[4..], v.Y);
            BinaryPrimitives.WriteSingleLittleEndian(to[8..], v.Z);
            BinaryPrimitives.WriteSingleLittleEndian(to[12..], v.W);
        }
    }

    /// <summary>Hands out each mesh's hierarchy from the decoded <c>CLUS</c> block, mesh after mesh, checked.</summary>
    private sealed class ClusterReader(string name, ReadOnlyMemory<byte> block)
    {
        private int _offset;

        /// <summary>The reader of a file's clusters: the block is decoded (and its checksum verified) here, when the file has one.</summary>
        public static ClusterReader Open(WmdlFile file) =>
            new(file.Name, ClusterBlockBytes(file._meshes) > 0 ? file._asset.ReadBlock(ClusterKindId) : ReadOnlyMemory<byte>.Empty);

        /// <summary>The next mesh's hierarchy, with <paramref name="lodIndices"/> (what its index block holds after its own indices); null for a mesh without one.</summary>
        public ClusterHierarchy? Next(Mesh mesh, ReadOnlySpan<uint> lodIndices)
        {
            if (mesh.ClusterCount == 0)
            {
                return null;
            }

            ReadOnlySpan<byte> bytes = block.Span.Slice(_offset, mesh.ClusterCount * ClusterRecordSize);
            _offset += bytes.Length;
            var clusters = new ClusterData[mesh.ClusterCount];
            for (int i = 0; i < clusters.Length; i++)
            {
                ReadOnlySpan<byte> record = bytes.Slice(i * ClusterRecordSize, ClusterRecordSize);
                clusters[i] = new ClusterData(
                    BinaryPrimitives.ReadUInt32LittleEndian(record),
                    BinaryPrimitives.ReadUInt32LittleEndian(record[4..]),
                    BinaryPrimitives.ReadInt32LittleEndian(record[8..]),
                    ReadVector(record[12..]),
                    BinaryPrimitives.ReadSingleLittleEndian(record[28..]),
                    ReadVector(record[32..]),
                    BinaryPrimitives.ReadSingleLittleEndian(record[48..]));
            }

            var hierarchy = new ClusterHierarchy(clusters, lodIndices.ToArray());
            if (hierarchy.Problem(mesh.IndexCount) is { } problem)
            {
                throw Wrong(name, $"has mesh '{Clean(mesh.Name)}' with a cluster hierarchy whose {problem}");
            }

            return hierarchy;

            static Vector4 ReadVector(ReadOnlySpan<byte> from) => new(
                BinaryPrimitives.ReadSingleLittleEndian(from),
                BinaryPrimitives.ReadSingleLittleEndian(from[4..]),
                BinaryPrimitives.ReadSingleLittleEndian(from[8..]),
                BinaryPrimitives.ReadSingleLittleEndian(from[12..]));
        }
    }
}
