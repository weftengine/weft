// A C# port of the MikkTSpace algorithm of Morten S. Mikkelsen (mikktspace.c, "Simulation of Wrinkled Surfaces Revisited", Morten S. Mikkelsen, 2008, and his
// thesis of the same year), which is the tangent space that the tools that bake normal maps (Blender, Substance, xNormal and others) agree on, so that a normal map baked by one of them lights
// the mesh correctly here. The original is under the zlib licence, whose notice is reproduced below as it requires; this is an altered source version, marked as such: it is a port to
// C# for triangle meshes with the engine's vertex, it is not the original, and nobody but this project is to be asked about its faults.
//
// Copyright (C) 2011 by Morten S. Mikkelsen
//
// This software is provided 'as-is', without any express or implied warranty. In no event will the authors be held liable for any damages arising from the use of this software.
//
// Permission is granted to anyone to use this software for any purpose, including commercial applications, and to alter it and redistribute it freely, subject to the following restrictions:
//
// 1. The origin of this software must not be misrepresented; you must not claim that you wrote the original software. If you use this software in a product, an acknowledgment in the
//    product documentation would be appreciated but is not required.
// 2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original software.
// 3. This notice may not be removed or altered from any source distribution.
//
// What differs from the original, besides the language: only triangles (no quads, so no handling of a quad with one good triangle); recursion is an explicit stack, so a long fan of triangles
// around one vertex does not overflow the stack; the angle at a corner is computed from a deterministic software arctangent instead of the C library's `acos`, so the same mesh gives the same
// bytes on every platform; a triangle whose tangent space comes out empty (its UVs have no area, or it has no area) gets the tangent that any vector perpendicular to the normal gives instead of a
// zero vector; the faces of a group of more than `MaxSubGroupFaces` triangles around one vertex (a pole of a huge sphere) are one subgroup without the pairwise comparison, which is quadratic.

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Weft.Content;

/// <summary>
/// MikkTSpace tangents for a triangle mesh, with the glTF convention: <see cref="Vertex.Tangent"/> is the direction in which the first texture coordinate grows and <c>w</c> the handedness, so
/// that the bitangent is <c>cross(normal, tangent.xyz) * w</c> and points the way the green channel of a normal map points (up in the image: the direction in which the second texture coordinate
/// <em>decreases</em>, glTF's origin being the top left corner). Where the tangent spaces of the triangles around a vertex differ (a mirrored UV island, a seam) the vertex is split, so the result is a
/// new vertex array and its indices.
/// </summary>
public static class MikkTSpace
{
    /// <summary>The most triangles around one vertex that are compared two by two to split them into tangent spaces; a group with more is one tangent space.</summary>
    public const int MaxSubGroupFaces = 256;

    /// <summary>
    /// The most triangles a mesh may have for its tangents to be made: 16,777,216. The work and the memory are linear in the triangles (about a hundred bytes each while it runs), and a mesh of that size is 200 MiB of indices
    /// alone; a model file's geometry may not be more than 512 MiB (<see cref="Models.WmdlFile.MaxGeometryBytes"/>) anyway. Every size in the algorithm is at most three times this, far from the limit of an <see cref="int"/>.
    /// </summary>
    public const int MaxTriangles = 1 << 24;

    private const float FloatMin = 1.17549435E-38f;
    private const int OrientPreserving = 1;
    private const int GroupWithAny = 2;

    /// <summary>
    /// The mesh with the tangents of every corner of every triangle, vertices that only differ in their tangent kept apart and every other identical corner shared. The vertices' normals must be unit
    /// vectors (a zero normal is given a tangent that is any vector perpendicular to it); the output is the same for the same input on every machine.
    /// </summary>
    /// <param name="vertices">The vertices: positions, normals and the first set of texture coordinates are what the tangents depend on.</param>
    /// <param name="indices">The triangles (a trailing index or two that do not make a triangle are dropped).</param>
    /// <param name="maxTriangles">The most triangles accepted, at most <see cref="MaxTriangles"/> (a smaller one is for a caller that has a smaller budget, and for tests).</param>
    /// <exception cref="ArgumentException">An index points past the vertices, or there are more triangles than <paramref name="maxTriangles"/>.</exception>
    public static (Vertex[] Vertices, uint[] Indices) Generate(Vertex[] vertices, uint[] indices, int maxTriangles = MaxTriangles)
    {
        (Vertex[] result, uint[] resultIndices, _) = Generate(vertices, indices, null, maxTriangles);
        return (result, resultIndices);
    }

    /// <summary>The same for vertices that have more to them than a <see cref="Vertex"/> (skin weights, morph targets): <paramref name="origins"/> says which each one is, two of different origins are never made one, and the result has the origin of each new vertex.</summary>
    internal static (Vertex[] Vertices, uint[] Indices, uint[]? Origins) Generate(Vertex[] vertices, uint[] indices, uint[]? origins, int maxTriangles = MaxTriangles)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentOutOfRangeException.ThrowIfNegative(maxTriangles);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxTriangles, MaxTriangles);
        int triangleCount = indices.Length / 3;
        if (triangleCount > maxTriangles)
        {
            throw new ArgumentException($"The mesh has {triangleCount} triangles; tangents are made for at most {maxTriangles}.", nameof(indices));
        }

        for (int i = 0; i < triangleCount * 3; i++)
        {
            if (indices[i] >= (uint)vertices.Length)
            {
                throw new ArgumentException($"Index {indices[i]} points past the {vertices.Length} vertices.", nameof(indices));
            }
        }

        // The vertices of the corners, identified by position, normal and texture coordinates (the original welds on exactly these): two corners that have the same are one vertex to the algorithm, whatever else
        // they carry. UVs are flipped in v: glTF's origin is at the top, the image's green points up.
        var shared = new int[triangleCount * 3];
        var weld = new Dictionary<(Vector3, Vector3, Vector2), int>(Math.Min(vertices.Length, triangleCount * 3));
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        for (int c = 0; c < triangleCount * 3; c++)
        {
            Vertex v = vertices[indices[c]];
            var key = (v.Position, v.Normal, v.Uv0);
            if (!weld.TryGetValue(key, out int id))
            {
                id = positions.Count;
                weld[key] = id;
                positions.Add(v.Position);
                Vector3 n = v.Normal;
                normals.Add(NotZeroVector(n) ? Normalize(n) : n);
                uvs.Add(new Vector2(v.Uv0.X, 1f - v.Uv0.Y));
            }

            shared[c] = id;
        }

        // The triangles with two corners at one position have no area: they get no tangent space of their own. The others are the "good" ones, in their order.
        var good = new List<int>(triangleCount);
        for (int t = 0; t < triangleCount; t++)
        {
            Vector3 p0 = positions[shared[(t * 3) + 0]];
            Vector3 p1 = positions[shared[(t * 3) + 1]];
            Vector3 p2 = positions[shared[(t * 3) + 2]];
            if (p0 != p1 && p0 != p2 && p1 != p2)
            {
                good.Add(t);
            }
        }

        int goodCount = good.Count;
        var tri = new int[goodCount * 3];
        for (int f = 0; f < goodCount; f++)
        {
            for (int i = 0; i < 3; i++)
            {
                tri[(f * 3) + i] = shared[(good[f] * 3) + i];
            }
        }

        // The triangles' own tangent directions from the derivatives of the position by the texture coordinates (equations 18 and 19 of the paper), and their magnitudes.
        var flags = new int[goodCount];
        var triS = new Vector3[goodCount];
        var triT = new Vector3[goodCount];
        var magS = new float[goodCount];
        var magT = new float[goodCount];
        for (int f = 0; f < goodCount; f++)
        {
            flags[f] = GroupWithAny;
            Vector3 p0 = positions[tri[(f * 3) + 0]];
            Vector3 p1 = positions[tri[(f * 3) + 1]];
            Vector3 p2 = positions[tri[(f * 3) + 2]];
            Vector2 t0 = uvs[tri[(f * 3) + 0]];
            Vector2 t1 = uvs[tri[(f * 3) + 1]];
            Vector2 t2 = uvs[tri[(f * 3) + 2]];
            Vector3 v1 = p1 - p0;
            Vector3 v2 = p2 - p0;
            float t21x = t1.X - t0.X;
            float t21y = t1.Y - t0.Y;
            float t31x = t2.X - t0.X;
            float t31y = t2.Y - t0.Y;
            float signedAreaX2 = (t21x * t31y) - (t21y * t31x);
            Vector3 vOs = (v1 * t31y) - (v2 * t21y);
            Vector3 vOt = (v1 * -t31x) + (v2 * t21x);
            if (signedAreaX2 > 0f)
            {
                flags[f] |= OrientPreserving;
            }

            if (NotZero(signedAreaX2))
            {
                float absArea = MathF.Abs(signedAreaX2);
                float lengthS = Length(vOs);
                float lengthT = Length(vOt);
                float sign = (flags[f] & OrientPreserving) == 0 ? -1f : 1f;
                if (NotZero(lengthS))
                {
                    triS[f] = vOs * (sign / lengthS);
                }

                if (NotZero(lengthT))
                {
                    triT[f] = vOt * (sign / lengthT);
                }

                magS[f] = lengthS / absArea;
                magT[f] = lengthT / absArea;
                if (NotZero(magS[f]) && NotZero(magT[f]))
                {
                    flags[f] &= ~GroupWithAny;
                }
            }
        }

        int[] neighbors = BuildNeighbors(tri, goodCount);

        // Groups: the triangles around one vertex that are connected through their edges, with the same orientation of their texture mapping.
        var assigned = new int[goodCount * 3];
        Array.Fill(assigned, -1);
        var groupVertex = new List<int>();
        var groupOrient = new List<bool>();
        var groupStart = new List<int>();
        var groupCount = new List<int>();
        var members = new int[goodCount * 3];
        int used = 0;
        var stack = new Stack<int>();
        for (int f = 0; f < goodCount; f++)
        {
            for (int i = 0; i < 3; i++)
            {
                if (assigned[(f * 3) + i] != -1)
                {
                    continue;
                }

                int group = groupVertex.Count;
                int vertex = tri[(f * 3) + i];
                groupVertex.Add(vertex);
                groupOrient.Add((flags[f] & OrientPreserving) != 0);
                groupStart.Add(used);
                groupCount.Add(0);
                assigned[(f * 3) + i] = group;
                members[used + groupCount[group]++] = f;
                int left = neighbors[(f * 3) + i];
                int right = neighbors[(f * 3) + (i > 0 ? i - 1 : 2)];

                // The original recurses into the left neighbour and then the right one, each as deep as it goes: a stack that takes the right one first gives the same order.
                if (right >= 0)
                {
                    stack.Push(right);
                }

                if (left >= 0)
                {
                    stack.Push(left);
                }

                while (stack.Count > 0)
                {
                    int g = stack.Pop();
                    int corner = tri[g * 3] == vertex ? 0 : tri[(g * 3) + 1] == vertex ? 1 : 2;
                    if (assigned[(g * 3) + corner] != -1)
                    {
                        continue;
                    }

                    if ((flags[g] & GroupWithAny) != 0 && assigned[g * 3] == -1 && assigned[(g * 3) + 1] == -1 && assigned[(g * 3) + 2] == -1)
                    {
                        // The first to group with a triangle that has no tangent space of its own gives it its orientation: the one order dependency of the algorithm.
                        flags[g] = (flags[g] & ~OrientPreserving) | (groupOrient[group] ? OrientPreserving : 0);
                    }

                    if (((flags[g] & OrientPreserving) != 0) != groupOrient[group])
                    {
                        continue;
                    }

                    assigned[(g * 3) + corner] = group;
                    members[used + groupCount[group]++] = g;
                    int gl = neighbors[(g * 3) + corner];
                    int gr = neighbors[(g * 3) + (corner > 0 ? corner - 1 : 2)];
                    if (gr >= 0)
                    {
                        stack.Push(gr);
                    }

                    if (gl >= 0)
                    {
                        stack.Push(gl);
                    }
                }

                used += groupCount[group];
            }
        }

        // The tangent space of every corner: one for each subgroup of a group (the triangles whose tangents agree), from the sum of the triangles' tangents weighted by their angle at the vertex.
        var cornerTangent = new Vector3[goodCount * 3];
        var cornerOrient = new bool[goodCount * 3];
        var cornerSet = new bool[goodCount * 3];
        var subGroups = new List<int[]>();
        var subTangents = new List<Vector3>();
        var temp = new int[Math.Max(1, Math.Min(MaxSubGroupFaces, MaxFaces(groupCount)))];
        for (int g = 0; g < groupVertex.Count; g++)
        {
            int start = groupStart[g];
            int count = groupCount[g];
            subGroups.Clear();
            subTangents.Clear();

            // A group of that many triangles is one tangent space: comparing every pair of them would take as long as the square of their number.
            int wholeGroup = -1;
            if (count > MaxSubGroupFaces)
            {
                int[] all = members.AsSpan(start, count).ToArray();
                Array.Sort(all);
                subGroups.Add(all);
                subTangents.Add(EvaluateTangent(all, groupVertex[g], tri, positions, normals, triS, flags));
                wholeGroup = 0;
            }

            for (int a = 0; a < count; a++)
            {
                int f = members[start + a];
                int corner = assigned[f * 3] == g ? 0 : assigned[(f * 3) + 1] == g ? 1 : 2;
                int found = wholeGroup;
                if (found < 0)
                {
                    Vector3 n = normals[tri[(f * 3) + corner]];
                    Vector3 s1 = Project(triS[f], n);
                    Vector3 t1 = Project(triT[f], n);

                    int memberCount = 0;
                    for (int b = 0; b < count; b++)
                    {
                        int other = members[start + b];
                        Vector3 s2 = Project(triS[other], n);
                        Vector3 t2 = Project(triT[other], n);
                        bool any = ((flags[f] | flags[other]) & GroupWithAny) != 0;
                        float cosS = Dot(s1, s2);
                        float cosT = Dot(t1, t2);

                        // The angular threshold is 180 degrees (what the tools use): the cosine is -1, and only exactly opposite tangents are kept apart.
                        if (any || other == f || (cosS > -1f && cosT > -1f))
                        {
                            temp[memberCount++] = other;
                        }
                    }

                    int[] sorted = temp[..memberCount];
                    Array.Sort(sorted);
                    for (int l = 0; l < subGroups.Count && found < 0; l++)
                    {
                        if (subGroups[l].AsSpan().SequenceEqual(sorted))
                        {
                            found = l;
                        }
                    }

                    if (found < 0)
                    {
                        found = subGroups.Count;
                        subGroups.Add(sorted);
                        subTangents.Add(EvaluateTangent(sorted, groupVertex[g], tri, positions, normals, triS, flags));
                    }
                }

                int slot = (f * 3) + corner;
                cornerTangent[slot] = subTangents[found];
                cornerOrient[slot] = groupOrient[g];
                cornerSet[slot] = true;
            }
        }

        // The new vertices: each corner of each triangle with its tangent, and the identical ones shared.
        var result = new List<Vertex>(vertices.Length);
        var outIndices = new uint[triangleCount * 3];
        var resultOrigins = origins is null ? null : new List<uint>(vertices.Length);
        var lookup = new Dictionary<(Vertex, uint), int>(VertexBits.Instance);
        int[] goodOf = new int[triangleCount];
        Array.Fill(goodOf, -1);
        for (int f = 0; f < goodCount; f++)
        {
            goodOf[good[f]] = f;
        }

        for (int t = 0; t < triangleCount; t++)
        {
            for (int i = 0; i < 3; i++)
            {
                Vertex v = vertices[indices[(t * 3) + i]];
                Vector3 n = v.Normal;
                Vector3 tangent = default;
                float sign = 1f;
                int f = goodOf[t];
                if (f >= 0 && cornerSet[(f * 3) + i])
                {
                    tangent = cornerTangent[(f * 3) + i];
                    sign = cornerOrient[(f * 3) + i] ? 1f : -1f;
                }

                // What is not a unit vector perpendicular to the normal (no UVs with an area, no triangle) is any such vector.
                tangent = Project(tangent, NotZeroVector(n) ? Normalize(n) : n);
                if (!float.IsFinite(tangent.X + tangent.Y + tangent.Z) || LengthSquared(tangent) < 1e-12f)
                {
                    tangent = Perpendicular(n);
                }
                else
                {
                    tangent = Normalize(tangent);
                }

                v.Tangent = new Vector4(tangent, sign);
                uint origin = origins is null ? 0 : origins[indices[(t * 3) + i]];
                if (!lookup.TryGetValue((v, origin), out int index))
                {
                    index = result.Count;
                    lookup[(v, origin)] = index;
                    result.Add(v);
                    resultOrigins?.Add(origin);
                }

                outIndices[(t * 3) + i] = (uint)index;
            }
        }

        return ([.. result], outIndices, resultOrigins?.ToArray());
    }

    private static int MaxFaces(List<int> counts)
    {
        int max = 0;
        foreach (int count in counts)
        {
            max = Math.Max(max, count);
        }

        return max;
    }

    /// <summary>The edge neighbours: for each corner <c>i</c> of triangle <c>f</c>, the triangle across the edge from corner <c>i</c> to the next, or -1.</summary>
    private static int[] BuildNeighbors(int[] tri, int count)
    {
        var neighbors = new int[count * 3];
        Array.Fill(neighbors, -1);
        var edges = new (ulong Key, int Slot)[count * 3];
        for (int f = 0; f < count; f++)
        {
            for (int i = 0; i < 3; i++)
            {
                uint a = (uint)tri[(f * 3) + i];
                uint b = (uint)tri[(f * 3) + (i < 2 ? i + 1 : 0)];
                ulong key = a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;
                edges[(f * 3) + i] = (key, (f * 3) + i);
            }
        }

        // Ordered by the edge and then by the triangle: the same pairs whatever the sorting algorithm does with equal keys.
        Array.Sort(edges, static (x, y) => x.Key != y.Key ? x.Key.CompareTo(y.Key) : x.Slot.CompareTo(y.Slot));
        for (int start = 0; start < edges.Length;)
        {
            int end = start + 1;
            while (end < edges.Length && edges[end].Key == edges[start].Key)
            {
                end++;
            }

            for (int j = start; j < end; j++)
            {
                if (neighbors[edges[j].Slot] != -1)
                {
                    continue;
                }

                for (int k = j + 1; k < end; k++)
                {
                    if (neighbors[edges[k].Slot] == -1 && edges[k].Slot / 3 != edges[j].Slot / 3)
                    {
                        neighbors[edges[j].Slot] = edges[k].Slot / 3;
                        neighbors[edges[k].Slot] = edges[j].Slot / 3;
                        break;
                    }
                }
            }

            start = end;
        }

        return neighbors;
    }

    /// <summary>The tangent of a subgroup: the triangles' tangents, in the plane of the vertex's normal, added with the angle of each triangle at the vertex as its weight.</summary>
    private static Vector3 EvaluateTangent(int[] faces, int vertex, int[] tri, List<Vector3> positions, List<Vector3> normals, Vector3[] triS, int[] flags)
    {
        Vector3 sum = default;
        float angleSum = 0f;
        Vector3 n = normals[vertex];
        foreach (int f in faces)
        {
            // Triangles that have no tangent space of their own are in the group but do not add to it.
            if ((flags[f] & GroupWithAny) != 0)
            {
                continue;
            }

            int corner = tri[f * 3] == vertex ? 0 : tri[(f * 3) + 1] == vertex ? 1 : 2;
            Vector3 s = Project(triS[f], n);
            Vector3 p1 = positions[tri[(f * 3) + corner]];
            Vector3 p0 = positions[tri[(f * 3) + (corner > 0 ? corner - 1 : 2)]];
            Vector3 p2 = positions[tri[(f * 3) + (corner < 2 ? corner + 1 : 0)]];
            Vector3 v1 = Project(p0 - p1, n);
            Vector3 v2 = Project(p2 - p1, n);
            float angle = Angle(v1, v2);
            sum += s * angle;
            angleSum += angle;
        }

        return angleSum > 0f && NotZeroVector(sum) ? Normalize(sum) : default;
    }

    /// <summary>The vector without its component along the unit vector <paramref name="n"/>, made a unit vector when it has any length.</summary>
    private static Vector3 Project(Vector3 v, Vector3 n)
    {
        Vector3 projected = v - (n * Dot(n, v));
        return NotZeroVector(projected) ? Normalize(projected) : projected;
    }

    private static Vector3 Perpendicular(Vector3 n)
    {
        if (!NotZeroVector(n) || !float.IsFinite(n.X + n.Y + n.Z))
        {
            return Vector3.UnitX;
        }

        Vector3 u = Normalize(n);
        Vector3 axis = MathF.Abs(u.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        return Normalize(Cross(u, axis));
    }

    private static bool NotZero(float value) => MathF.Abs(value) > FloatMin;

    private static bool NotZeroVector(Vector3 v) => NotZero(v.X) || NotZero(v.Y) || NotZero(v.Z);

    // Plain scalar arithmetic: the same results on every machine (the vector instructions may add in another order).
    private static float Dot(Vector3 a, Vector3 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static float LengthSquared(Vector3 v) => Dot(v, v);

    private static float Length(Vector3 v) => MathF.Sqrt(LengthSquared(v));

    /// <summary>The unit vector: scaled by its largest component first, so that the squares of a huge vector do not overflow and those of a tiny one do not vanish. Zero and non-finite vectors are returned as they are.</summary>
    private static Vector3 Normalize(Vector3 v)
    {
        float largest = MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z)));
        if (!(largest > 0f) || !float.IsFinite(largest))
        {
            return v;
        }

        var scaled = new Vector3(v.X / largest, v.Y / largest, v.Z / largest);
        float length = Length(scaled);
        return new Vector3(scaled.X / length, scaled.Y / length, scaled.Z / length);
    }

    private static Vector3 Cross(Vector3 a, Vector3 b) => new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

    /// <summary>The angle between two vectors, 0 to pi, from a software arctangent (Abramowitz and Stegun 4.4.49, an error under 1e-5): the same on every platform.</summary>
    private static float Angle(Vector3 a, Vector3 b)
    {
        double sin = Length(Cross(a, b));
        double cos = Dot(a, b);
        return (float)ArcTangent2(sin, cos);
    }

    private static double ArcTangent2(double y, double x)
    {
        if (x < 0.0)
        {
            return Math.PI - ArcTangent2(y, -x);
        }

        if (y <= 0.0 && x <= 0.0)
        {
            return 0.0;
        }

        return y <= x ? ArcTangentUnit(y / x) : (Math.PI / 2.0) - ArcTangentUnit(x / y);
    }

    private static double ArcTangentUnit(double x)
    {
        double x2 = x * x;
        return x * (0.9998660 + (x2 * (-0.3302995 + (x2 * (0.1801410 + (x2 * (-0.0851330 + (x2 * 0.0208351))))))));
    }

    /// <summary>Compares vertices by the bits of every field, so that the welding of the output depends on nothing else.</summary>
    private sealed class VertexBits : IEqualityComparer<(Vertex Vertex, uint Origin)>
    {
        public static readonly VertexBits Instance = new();

        public bool Equals((Vertex Vertex, uint Origin) x, (Vertex Vertex, uint Origin) y) => x.Origin == y.Origin && Bytes(ref x.Vertex).SequenceEqual(Bytes(ref y.Vertex));

        public int GetHashCode((Vertex Vertex, uint Origin) v)
        {
            var hash = new HashCode();
            hash.Add(v.Origin);
            foreach (uint word in MemoryMarshal.Cast<byte, uint>(Bytes(ref v.Vertex)))
            {
                hash.Add(word);
            }

            return hash.ToHashCode();
        }

        private static ReadOnlySpan<byte> Bytes(ref Vertex v) => MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref v, 1));
    }
}
