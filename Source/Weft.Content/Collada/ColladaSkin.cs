using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;
using static Weft.Content.ColladaDocument;

namespace Weft.Content;

/// <summary>A <c>&lt;skin&gt;</c>: the joints, and for each position of its geometry the four that move it most.</summary>
internal sealed class ColladaSkin
{
    public required XElement Geometry { get; init; }

    public required Matrix4x4 BindShape { get; init; }

    public required string[] Joints { get; init; }

    /// <summary>Whether the names of <see cref="Joints"/> are ids (an <c>IDREF_array</c>) and not the nodes' sids.</summary>
    public required bool NamedById { get; init; }

    public required Matrix4x4[] InverseBind { get; init; }

    /// <summary>Four of each for every position.</summary>
    public required ushort[] Indices { get; init; }

    public required float[] Weights { get; init; }

    /// <summary>The geometry behind a controller, through the morphs and skins that lie between; null for none.</summary>
    public static XElement? GeometryOf(ColladaDocument file, XElement controller)
    {
        XElement? element = controller;
        for (int followed = 0; followed < 8 && element is { Name.LocalName: "controller" }; followed++)
        {
            element = file.Find((Child(element, "skin") ?? Child(element, "morph"))?.Attribute("source")?.Value);
        }

        return element is { Name.LocalName: "geometry" } ? element : null;
    }

    public static ColladaSkin Read(ColladaDocument file, XElement controller, XElement skin, int positions)
    {
        XElement geometry = GeometryOf(file, controller) ?? throw file.Damaged("a <skin> has no geometry.");
        XElement joints = Child(skin, "joints") ?? throw file.Damaged("a <skin> has no <joints>.");
        ColladaSource names = file.Source(Input(joints, "JOINT") ?? throw file.Damaged("<joints> name none."));
        ColladaSource matrices = file.Source(Input(joints, "INV_BIND_MATRIX") ?? throw file.Damaged("<joints> have no bind matrices."));
        if (names.Names.Length == 0 || names.Count is 0 or > ushort.MaxValue || matrices.Count < names.Count || matrices.Stride < 16 || matrices.Floats.Length == 0)
        {
            throw file.Damaged("the joints of a <skin> and their bind matrices do not fit together.");
        }

        XElement lists = Child(skin, "vertex_weights") ?? throw file.Damaged("a <skin> has no <vertex_weights>.");
        XElement jointInput = Input(lists, "JOINT") ?? throw file.Damaged("<vertex_weights> name no joints.");
        XElement weightInput = Input(lists, "WEIGHT") ?? throw file.Damaged("<vertex_weights> have no weights.");
        int jointOffset = Int(jointInput, "offset", 0);
        int weightOffset = Int(weightInput, "offset", 1);
        int stride = Math.Max(jointOffset, weightOffset) + 1;
        if (jointOffset < 0 || weightOffset < 0 || stride > 32)
        {
            throw file.Damaged("an <input> has an offset out of range.");
        }

        file.Spend(positions + (long)names.Count); // any number of skins may share these
        ColladaSource values = file.Source(weightInput);
        int[] counts = file.Ints(Child(lists, "vcount"));
        int[] pairs = file.Ints(Child(lists, "v"));
        var indices = new ushort[positions * 4];
        var weights = new float[positions * 4];
        var influences = new List<(int Joint, float Weight)>();
        long at = 0;
        for (int vertex = 0; vertex < counts.Length; vertex++)
        {
            int count = counts[vertex];
            if (count < 0 || at + ((long)count * stride) > pairs.Length)
            {
                throw file.Damaged("<vcount> asks for more weights than <v> has.");
            }

            influences.Clear();
            for (int i = 0; i < count; i++, at += stride)
            {
                int joint = pairs[(int)at + jointOffset];
                int weight = pairs[(int)at + weightOffset];
                if (joint < 0)
                {
                    continue; // the bind shape itself, which no joint moves
                }

                if (joint >= names.Count || (uint)weight >= (uint)values.Count)
                {
                    throw file.Damaged("a vertex weight points past the joints or the weights.");
                }

                if (values.Get(weight, 0) is > 0f and var w)
                {
                    influences.Add((joint, w));
                }
            }

            if (vertex >= positions)
            {
                continue;
            }

            influences.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            float sum = influences.Take(4).Sum(i => i.Weight);
            for (int i = 0; i < Math.Min(influences.Count, 4); i++)
            {
                indices[(vertex * 4) + i] = (ushort)influences[i].Joint;
                weights[(vertex * 4) + i] = influences[i].Weight / sum;
            }
        }

        for (int vertex = 0; vertex < positions; vertex++)
        {
            if (weights[vertex * 4] == 0f)
            {
                weights[vertex * 4] = 1f; // glTF needs weights: what nothing moves follows the first joint, which leaves it where it is in the bind pose
            }
        }

        float[] bind = file.Floats(Child(skin, "bind_shape_matrix"));
        return new ColladaSkin
        {
            Geometry = geometry,
            BindShape = bind.Length == 16 ? Matrix(bind) : Matrix4x4.Identity,
            Joints = [.. Enumerable.Range(0, names.Count).Select(names.Name)],
            NamedById = file.Require(Child(Child(file.Require(Input(joints, "JOINT")!, "source"), "technique_common"), "accessor")!, "source").Name.LocalName == "IDREF_array",
            InverseBind = [.. Enumerable.Range(0, names.Count).Select(i => Matrix(matrices.All(i)))],
            Indices = indices,
            Weights = weights,
        };
    }
}
