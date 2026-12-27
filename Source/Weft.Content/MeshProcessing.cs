using System;
using System.Numerics;
using Stream = Weft.Native.Meshopt.Stream;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Content;

/// <summary>Mesh clean-up and the vertex attributes glTF lets a file leave out.</summary>
public static unsafe class MeshProcessing
{
    /// <summary>Merges identical vertices and reorders both buffers for the GPU's vertex cache and memory fetch. Keeps exactly the same triangles.</summary>
    public static (Vertex[] Vertices, uint[] Indices) Optimize(Vertex[] vertices, uint[] indices)
    {
        (Vertex[] optimized, uint[] optimizedIndices, _) = Optimize(vertices, indices, null);
        return (optimized, optimizedIndices);
    }

    /// <summary>The same for vertices that have more to them than a <see cref="Vertex"/> (skin weights, morph targets): <paramref name="origins"/> says which each one is, two of different origins are never made one, and the result has the origin of each vertex.</summary>
    internal static (Vertex[] Vertices, uint[] Indices, uint[]? Origins) Optimize(Vertex[] vertices, uint[] indices, uint[]? origins)
    {
        if (indices.Length == 0)
        {
            return (vertices, indices, origins);
        }

        // The vertices that are used, each once; then in the order the triangles, sorted for the vertex cache, ask for them.
        uint[] remap = new uint[vertices.Length];
        nuint unique;
        fixed (Vertex* vertexData = vertices)
        fixed (uint* originData = origins)
        fixed (uint* indexData = indices)
        fixed (uint* remapData = remap)
        {
            Stream* streams = stackalloc Stream[2];
            streams[0] = new Stream { Data = vertexData, Size = (nuint)sizeof(Vertex), Stride = (nuint)sizeof(Vertex) };
            streams[1] = new Stream { Data = originData, Size = sizeof(uint), Stride = sizeof(uint) };
            unique = MeshoptApi.GenerateVertexRemapMulti(remapData, indexData, (nuint)indices.Length, (nuint)vertices.Length, streams, origins is null ? 1u : 2u);
        }

        vertices = Remapped(vertices, remap, unique)!;
        origins = Remapped(origins, remap, unique);
        uint[] optimized = new uint[indices.Length];
        uint[] order = new uint[unique];
        uint[] result = new uint[indices.Length];
        fixed (uint* indexData = indices)
        fixed (uint* remapData = remap)
        fixed (uint* optimizedData = optimized)
        fixed (uint* orderData = order)
        fixed (uint* resultData = result)
        {
            MeshoptApi.RemapIndexBuffer(resultData, indexData, (nuint)indices.Length, remapData);
            MeshoptApi.OptimizeVertexCache(optimizedData, resultData, (nuint)indices.Length, unique);
            unique = MeshoptApi.OptimizeVertexFetchRemap(orderData, optimizedData, (nuint)indices.Length, unique);
            MeshoptApi.RemapIndexBuffer(resultData, optimizedData, (nuint)indices.Length, orderData);
        }

        return (Remapped(vertices, order, unique)!, result, Remapped(origins, order, unique));
    }

    private static T[]? Remapped<T>(T[]? items, uint[] remap, nuint count)
        where T : unmanaged
    {
        if (items is null)
        {
            return null;
        }

        var moved = new T[count];
        fixed (T* source = items)
        fixed (T* target = moved)
        fixed (uint* remapData = remap)
        {
            MeshoptApi.RemapVertexBuffer(target, source, (nuint)items.Length, (nuint)sizeof(T), remapData);
        }

        return moved;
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
