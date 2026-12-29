using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;
using static Weft.Content.ColladaDocument;

namespace Weft.Content;

/// <summary>A corner of a triangle: which position, normal and texture coordinates it has, each -1 when the file gives none.</summary>
internal readonly record struct ColladaCorner(int Position, int Normal, int Uv0, int Uv1);

/// <summary>A <c>&lt;geometry&gt;</c> as triangles, with those of one material together. Not yet turned or scaled.</summary>
internal sealed class ColladaGeometry
{
    /// <summary>A polygon with more corners than this is cut as a fan, whether it is convex or not: cutting ears takes too long.</summary>
    private const int MaxEarCorners = 512;

    private const int MaxInputOffset = 31;

    public required Vector3[] Positions { get; init; }

    public List<Vector3> Normals { get; } = [];

    public List<Vector2> Uvs { get; } = [];

    /// <summary>The triangles' corners, three by three, for each material symbol, in the order the symbols come.</summary>
    public List<(string Symbol, List<ColladaCorner> Corners)> Parts { get; } = [];

    /// <returns>Null for a geometry that is no mesh (a spline) or has no faces.</returns>
    public static ColladaGeometry? Read(ColladaDocument file, XElement geometry, long maxCorners)
    {
        if (Child(geometry, "mesh") is not { } mesh)
        {
            return null;
        }

        XElement vertices = Child(mesh, "vertices") ?? throw file.Damaged("a <mesh> has no <vertices>.");
        ColladaSource positions = file.Source(Input(vertices, "POSITION") ?? throw file.Damaged("<vertices> have no positions."));
        file.Spend(positions.Count); // any number of geometries may share a source
        XElement? vertexNormals = Input(vertices, "NORMAL"), vertexCoordinates = Input(vertices, "TEXCOORD");
        var result = new ColladaGeometry { Positions = [.. Enumerable.Range(0, positions.Count).Select(i => new Vector3(positions.Get(i, 0), positions.Get(i, 1), positions.Get(i, 2)))] };

        // Where each source's values begin in the lists of normals and coordinates, which several primitives share.
        var normalStarts = new Dictionary<ColladaSource, int>(ReferenceEqualityComparer.Instance);
        var uvStarts = new Dictionary<ColladaSource, int>(ReferenceEqualityComparer.Instance);
        var parts = new Dictionary<string, List<ColladaCorner>>(StringComparer.Ordinal);
        long total = 0;

        (ColladaSource Source, int Start) Normal(XElement input)
        {
            ColladaSource source = file.Source(input);
            if (!normalStarts.TryGetValue(source, out int start))
            {
                normalStarts[source] = start = result.Normals.Count;
                file.Spend(source.Count);
                result.Normals.AddRange(Enumerable.Range(0, source.Count).Select(i => new Vector3(source.Get(i, 0), source.Get(i, 1), source.Get(i, 2))));
            }

            return (source, start);
        }

        (ColladaSource Source, int Start) Coordinates(XElement input)
        {
            ColladaSource source = file.Source(input);
            if (!uvStarts.TryGetValue(source, out int start))
            {
                uvStarts[source] = start = result.Uvs.Count;
                file.Spend(source.Count);
                result.Uvs.AddRange(Enumerable.Range(0, source.Count).Select(i => new Vector2(source.Get(i, 0), source.Get(i, 1))));
            }

            return (source, start);
        }

        foreach (XElement primitive in mesh.Elements())
        {
            string kind = primitive.Name.LocalName;
            if (kind is not ("triangles" or "polylist" or "polygons" or "tristrips" or "trifans"))
            {
                continue; // lines are not drawn
            }

            int stride = 1;
            var inputs = new List<(string Semantic, int Offset, XElement Element)>();
            foreach (XElement input in Children(primitive, "input"))
            {
                int offset = Int(input, "offset", 0);
                if (offset is < 0 or > MaxInputOffset)
                {
                    throw file.Damaged("an <input> has an offset out of range.");
                }

                inputs.Add((input.Attribute("semantic")?.Value ?? "", offset, input));
                stride = Math.Max(stride, offset + 1);
            }

            int vertexOffset = inputs.FirstOrDefault(i => i.Semantic == "VERTEX") is { Element: not null } vertex ? vertex.Offset : throw file.Damaged($"<{kind}> have no vertices.");

            // What the primitive gives for each corner, or else what <vertices> give for each position.
            var normal = inputs.FirstOrDefault(i => i.Semantic == "NORMAL");
            (ColladaSource Source, int Start)? normals = normal.Element is not null ? Normal(normal.Element) : vertexNormals is not null ? Normal(vertexNormals) : null;
            int normalOffset = normal.Element is not null ? normal.Offset : vertexOffset;
            var sets = inputs.Where(i => i.Semantic == "TEXCOORD").OrderBy(i => Int(i.Element, "set", 0)).Take(2)
                .Select(i => (Data: Coordinates(i.Element), i.Offset)).ToList();
            if (sets.Count == 0 && vertexCoordinates is not null)
            {
                sets.Add((Coordinates(vertexCoordinates), vertexOffset));
            }

            string symbol = primitive.Attribute("material")?.Value ?? "";
            if (!parts.TryGetValue(symbol, out List<ColladaCorner>? corners))
            {
                parts[symbol] = corners = [];
                result.Parts.Add((symbol, corners));
            }

            var face = new List<ColladaCorner>();
            var triangles = new List<int>();

            void Face(int[] indices, int first, int count)
            {
                face.Clear();
                for (int c = 0; c < count; c++)
                {
                    int at = (first + c) * stride;
                    int position = Checked(file, indices[at + vertexOffset], result.Positions.Length);
                    int normalIndex = normals is { } ns ? ns.Start + Checked(file, indices[at + normalOffset], ns.Source.Count) : -1;
                    int uv0 = sets.Count > 0 ? sets[0].Data.Start + Checked(file, indices[at + sets[0].Offset], sets[0].Data.Source.Count) : -1;
                    int uv1 = sets.Count > 1 ? sets[1].Data.Start + Checked(file, indices[at + sets[1].Offset], sets[1].Data.Source.Count) : -1;
                    face.Add(new ColladaCorner(position, normalIndex, uv0, uv1));
                }
            }

            void Emit()
            {
                total += triangles.Count;
                if (total > maxCorners)
                {
                    throw new ContentException($"'{file.FileName}' has more than {maxCorners} triangle corners.");
                }

                foreach (int i in triangles)
                {
                    corners.Add(face[i]);
                }
            }

            int[] sizes = kind == "polylist" ? file.Ints(Child(primitive, "vcount")) : [];
            foreach (XElement list in Lists(primitive))
            {
                int[] indices = file.Ints(list);
                if (indices.Length % stride != 0)
                {
                    throw file.Damaged($"a list of <{kind}> ends in the middle of a corner.");
                }

                int available = indices.Length / stride;
                switch (kind)
                {
                    case "triangles":
                        for (int first = 0; first + 3 <= available; first += 3)
                        {
                            Face(indices, first, 3);
                            triangles.Clear();
                            triangles.AddRange([0, 1, 2]);
                            Emit();
                        }

                        break;
                    case "polylist":
                        {
                            int first = 0;
                            file.Spend(sizes.Length);
                            foreach (int count in sizes)
                            {
                                if (count < 0 || count > available - first)
                                {
                                    throw file.Damaged("<vcount> asks for more corners than <p> has.");
                                }

                                Face(indices, first, count);
                                Triangulate(file, result.Positions, face, triangles);
                                Emit();
                                first += count;
                            }

                            break;
                        }

                    case "polygons":
                        Face(indices, 0, available);
                        Triangulate(file, result.Positions, face, triangles);
                        Emit();
                        break;
                    case "trifans":
                        for (int i = 2; i < available; i++)
                        {
                            Face(indices, 0, 1);
                            ColladaCorner centre = face[0];
                            Face(indices, i - 1, 2);
                            face.Insert(0, centre);
                            triangles.Clear();
                            triangles.AddRange([0, 1, 2]);
                            Emit();
                        }

                        break;
                    default:
                        for (int i = 2; i < available; i++)
                        {
                            Face(indices, i - 2, 3);
                            triangles.Clear();
                            triangles.AddRange(i % 2 == 0 ? [0, 1, 2] : [1, 0, 2]);
                            Emit();
                        }

                        break;
                }
            }
        }

        result.Parts.RemoveAll(p => p.Corners.Count == 0);
        return result.Parts.Count == 0 ? null : result;
    }

    // The <p> lists of a primitive. A <ph> is a polygon with holes: only its outline is drawn.
    private static IEnumerable<XElement> Lists(XElement primitive)
    {
        foreach (XElement child in primitive.Elements())
        {
            if (child.Name.LocalName == "p")
            {
                yield return child;
            }
            else if (child.Name.LocalName == "ph" && Child(child, "p") is { } outline)
            {
                yield return outline;
            }
        }
    }

    private static int Checked(ColladaDocument file, int index, int count) =>
        (uint)index < (uint)count ? index : throw file.Damaged("an index points past the end of its source.");

    /// <summary>The triangles of a polygon: a fan where it is convex, else by cutting ears off it.</summary>
    private static void Triangulate(ColladaDocument file, Vector3[] positions, List<ColladaCorner> face, List<int> triangles)
    {
        triangles.Clear();
        int count = face.Count;
        if (count < 3)
        {
            return;
        }

        if (count == 3 || count > MaxEarCorners)
        {
            Fan(count, triangles);
            return;
        }

        // The polygon's plane, from all of its edges (Newell), and the two axes it is widest in.
        Vector3 normal = Vector3.Zero;
        for (int i = 0; i < count; i++)
        {
            Vector3 a = positions[face[i].Position], b = positions[face[(i + 1) % count].Position];
            normal += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
        }

        Vector3 size = Vector3.Abs(normal);
        var points = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            Vector3 p = positions[face[i].Position];
            points[i] = size.X >= size.Y && size.X >= size.Z ? new Vector2(p.Y, p.Z) : size.Y >= size.Z ? new Vector2(p.Z, p.X) : new Vector2(p.X, p.Y);
        }

        float winding = size.X >= size.Y && size.X >= size.Z ? normal.X : size.Y >= size.Z ? normal.Y : normal.Z;
        float sign = winding < 0f ? -1f : 1f;
        float Turn(int a, int b, int c) => sign * (((points[b].X - points[a].X) * (points[c].Y - points[a].Y)) - ((points[b].Y - points[a].Y) * (points[c].X - points[a].X)));

        bool convex = true;
        for (int i = 0; i < count && convex; i++)
        {
            convex = Turn(i, (i + 1) % count, (i + 2) % count) >= 0f;
        }

        if (convex)
        {
            Fan(count, triangles);
            return;
        }

        var left = Enumerable.Range(0, count).ToList();
        while (left.Count > 3)
        {
            int ear = -1;
            for (int i = 0; i < left.Count && ear < 0; i++)
            {
                int a = left[(i + left.Count - 1) % left.Count], b = left[i], c = left[(i + 1) % left.Count];
                if (Turn(a, b, c) <= 0f)
                {
                    continue;
                }

                // A corner in the same place as one of the ear's is where a cut to a hole meets the outline, not one inside it.
                file.Spend(left.Count);
                if (!left.Exists(p => points[p] != points[a] && points[p] != points[b] && points[p] != points[c] && Turn(a, b, p) >= 0f && Turn(b, c, p) >= 0f && Turn(c, a, p) >= 0f))
                {
                    ear = i;
                }
            }

            ear = Math.Max(ear, 0); // a polygon that crosses itself has no ear: cut somewhere and go on
            triangles.AddRange([left[(ear + left.Count - 1) % left.Count], left[ear], left[(ear + 1) % left.Count]]);
            left.RemoveAt(ear);
        }

        triangles.AddRange(left);
    }

    private static void Fan(int count, List<int> triangles)
    {
        for (int i = 2; i < count; i++)
        {
            triangles.AddRange([0, i - 1, i]);
        }
    }
}
