using System;
using System.Numerics;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Content;

/// <summary>Mesh clean-up and the vertex attributes glTF lets a file leave out.</summary>
public static unsafe class MeshProcessing
{
    /// <summary>Merges identical vertices and reorders both buffers for the GPU's vertex cache and memory fetch. Keeps exactly the same triangles.</summary>
    public static (Vertex[] Vertices, uint[] Indices) Optimize(Vertex[] vertices, uint[] indices)
    {
        if (indices.Length == 0)
        {
            return (vertices, indices);
        }

        nuint vertexSize = (nuint)sizeof(Vertex);
        uint[] remap = new uint[vertices.Length];
        uint[] remapped = new uint[indices.Length];
        uint[] optimized = new uint[indices.Length];
        nuint unique;
        Vertex[] merged;
        fixed (Vertex* source = vertices)
        fixed (uint* indexData = indices)
        fixed (uint* remapData = remap)
        fixed (uint* remappedData = remapped)
        fixed (uint* optimizedData = optimized)
        {
            unique = MeshoptApi.GenerateVertexRemap(remapData, indexData, (nuint)indices.Length, source, (nuint)vertices.Length, vertexSize);
            merged = new Vertex[unique];
            fixed (Vertex* mergedData = merged)
            {
                MeshoptApi.RemapVertexBuffer(mergedData, source, (nuint)vertices.Length, vertexSize, remapData);
            }

            MeshoptApi.RemapIndexBuffer(remappedData, indexData, (nuint)indices.Length, remapData);
            MeshoptApi.OptimizeVertexCache(optimizedData, remappedData, (nuint)indices.Length, unique);
        }

        var fetched = new Vertex[unique];
        fixed (Vertex* mergedData = merged)
        fixed (Vertex* fetchedData = fetched)
        fixed (uint* optimizedData = optimized)
        {
            MeshoptApi.OptimizeVertexFetch(fetchedData, optimizedData, (nuint)optimized.Length, mergedData, unique, vertexSize);
        }

        return (fetched, optimized);
    }

    /// <summary>
    /// Gives each triangle its own three vertices with the face normal: what glTF says a mesh without normals looks like. Positions, UVs and
    /// tangents are copied along.
    /// </summary>
    public static (Vertex[] Vertices, uint[] Indices) WithFlatNormals(Vertex[] vertices, uint[] indices)
    {
        var flat = new Vertex[indices.Length];
        var sequence = new uint[indices.Length];
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            Vertex a = vertices[indices[i]];
            Vertex b = vertices[indices[i + 1]];
            Vertex c = vertices[indices[i + 2]];
            Vector3 normal = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            normal = normal.LengthSquared() > 0f ? Vector3.Normalize(normal) : Vector3.UnitZ;
            a.Normal = b.Normal = c.Normal = normal;
            flat[i] = a;
            flat[i + 1] = b;
            flat[i + 2] = c;
            sequence[i] = (uint)i;
            sequence[i + 1] = (uint)(i + 1);
            sequence[i + 2] = (uint)(i + 2);
        }

        return (flat, sequence);
    }

    /// <summary>
    /// Computes the tangents a normal map needs when the file has none: MikkTSpace (<see cref="MikkTSpace"/>), the tangent space that the tools which bake normal maps agree on. Vertices whose tangents
    /// differ between the triangles around them are split, so this returns the new vertices and indices.
    /// </summary>
    public static (Vertex[] Vertices, uint[] Indices) GenerateTangents(Vertex[] vertices, uint[] indices) => MikkTSpace.Generate(vertices, indices);
}
