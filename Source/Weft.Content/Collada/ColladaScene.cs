using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;
using static Weft.Content.ColladaDocument;

namespace Weft.Content;

/// <summary>One of the elements that move a node: a matrix, a translation, a rotation, a scale.</summary>
internal sealed record ColladaTransform(string Kind, string? Sid, float[] Values);

/// <summary>A node of the scene. One that is instanced is here once for every place it is in.</summary>
internal sealed class ColladaNode
{
    public required XElement Element { get; init; }

    /// <summary>Its place in <see cref="ColladaScene.Nodes"/>, which is also its number in the glTF.</summary>
    public required int Index { get; init; }

    /// <summary>What the element holds, read once for all the places the node is in.</summary>
    public required ColladaNodeContent Content { get; init; }

    public List<ColladaTransform> Transforms => Content.Transforms;

    /// <summary>Its <c>&lt;instance_geometry&gt;</c> and <c>&lt;instance_controller&gt;</c>.</summary>
    public List<XElement> Instances => Content.Instances;

    public List<ColladaNode> Children { get; } = [];

    public string Name => Content.Name;

    /// <summary>The matrix of its transforms (or of <paramref name="values"/> in their places), for row vectors.</summary>
    public Matrix4x4 Local(float[][]? values = null)
    {
        Matrix4x4 local = Matrix4x4.Identity;
        for (int i = 0; i < Transforms.Count; i++)
        {
            float[] v = values?[i] ?? Transforms[i].Values;
            Matrix4x4 step = Transforms[i].Kind switch
            {
                "matrix" => Matrix(v),
                "translate" => Matrix4x4.CreateTranslation(v[0], v[1], v[2]),
                "rotate" => Rotation(new Vector3(v[0], v[1], v[2]), v[3]),
                "scale" => Matrix4x4.CreateScale(v[0], v[1], v[2]),
                _ => Matrix4x4.CreateWorld(new Vector3(v[0], v[1], v[2]), new Vector3(v[3] - v[0], v[4] - v[1], v[5] - v[2]), new Vector3(v[6], v[7], v[8])),
            };
            local = step * local; // the last element is the first that moves a point
        }

        return local;
    }

    private static Matrix4x4 Rotation(Vector3 axis, float degrees) =>
        axis.LengthSquared() > 1e-12f ? Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), degrees * (MathF.PI / 180f)) : Matrix4x4.Identity;
}

/// <summary>A <c>&lt;node&gt;</c>'s name, transforms, instances and child nodes. The camera and light instances are left out.</summary>
internal sealed record ColladaNodeContent(string Name, List<ColladaTransform> Transforms, List<XElement> Instances, List<XElement> Children);

/// <summary>The scene's tree of nodes, with the instanced ones copied into their places.</summary>
internal sealed class ColladaScene
{
    /// <summary>As deep as a model's nodes may be (<see cref="ModelData.MaxDepth"/>) with room for the nodes that hold its meshes.</summary>
    private const int MaxDepth = 512;

    /// <summary>A few lines of instances of instances could otherwise make any number of nodes.</summary>
    private const int MaxNodes = 65536;

    private readonly Dictionary<XElement, ColladaNodeContent> _contents = [];

    public List<ColladaNode> Nodes { get; } = [];

    public List<ColladaNode> Roots { get; } = [];

    public static ColladaScene Read(ColladaDocument file)
    {
        var scene = new ColladaScene();
        XElement? instance = Child(Child(file.Root, "scene"), "instance_visual_scene");
        XElement visual = file.Find(instance?.Attribute("url")?.Value) ?? file.Library("library_visual_scenes", "visual_scene").FirstOrDefault()
            ?? throw file.Damaged("it has no scene.");
        foreach (XElement node in Children(visual, "node"))
        {
            scene.Roots.Add(scene.Add(file, node, 1));
        }

        return scene;
    }

    private ColladaNode Add(ColladaDocument file, XElement element, int depth)
    {
        if (depth > MaxDepth)
        {
            throw file.Damaged($"its nodes are more than {MaxDepth} deep, or instance each other.");
        }

        if (Nodes.Count == MaxNodes)
        {
            throw file.Damaged($"it has more than {MaxNodes} nodes, counting the instanced ones.");
        }

        if (!_contents.TryGetValue(element, out ColladaNodeContent? content))
        {
            _contents[element] = content = Read(file, element);
        }

        // Every copy of a node makes its own matrices and looks at its own instances.
        file.Spend(1 + content.Transforms.Count + content.Instances.Count + content.Children.Count + content.Name.Length);
        var node = new ColladaNode { Element = element, Content = content, Index = Nodes.Count };
        Nodes.Add(node);
        foreach (XElement child in content.Children)
        {
            node.Children.Add(Add(file, child.Name.LocalName == "node" ? child : file.Require(child, "url"), depth + 1));
        }

        return node;
    }

    private static ColladaNodeContent Read(ColladaDocument file, XElement element)
    {
        var content = new ColladaNodeContent(
            Short(element.Attribute("name")?.Value ?? element.Attribute("id")?.Value ?? element.Attribute("sid")?.Value ?? ""), [], [], []);
        foreach (XElement child in element.Elements())
        {
            string kind = child.Name.LocalName;
            int length = kind switch { "matrix" => 16, "translate" or "scale" => 3, "rotate" => 4, "lookat" => 9, _ => 0 };
            if (length > 0)
            {
                float[] values = file.Floats(child);
                content.Transforms.Add(values.Length == length
                    ? new ColladaTransform(kind, child.Attribute("sid")?.Value, values)
                    : throw file.Damaged($"a <{kind}> does not have {length} numbers."));
            }
            else if (kind is "node" or "instance_node")
            {
                content.Children.Add(child);
            }
            else if (kind is "instance_geometry" or "instance_controller")
            {
                content.Instances.Add(child);
            }
        }

        return content;
    }
}
