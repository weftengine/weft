using System;
using System.Collections.Generic;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Core.Assets;

namespace Weft.Content.Materials;

#pragma warning disable CA1720 // names follow Slang/shader types (Float)

/// <summary>Value types carried by pins in a material graph.</summary>
public enum MaterialValueType
{
    Float,
    Vec2,
    Vec3,
    Vec4,
}

/// <summary>Definition of a pin on a <see cref="MaterialNodeDef"/>.</summary>
/// <param name="Name">Pin identifier.</param>
/// <param name="Direction">Input or output.</param>
/// <param name="Type">Value type carried by the pin.</param>
/// <param name="DefaultExpression">Slang fallback expression when an input pin is unconnected.</param>
public sealed record MaterialPinDef(string Name, GraphPinDirection Direction, MaterialValueType Type, string DefaultExpression = "");

/// <summary>How the editor shows and edits a property of a node (see <see cref="MaterialPropertyDef"/>).</summary>
public enum MaterialPropertyKind
{
    /// <summary>Free text.</summary>
    Text,

    /// <summary>One number, written as text (<c>0.5</c>).</summary>
    Float,

    /// <summary>Two numbers separated by spaces (<c>0 0</c>).</summary>
    Vec2,

    /// <summary>Three numbers separated by spaces (<c>0 0 0</c>).</summary>
    Vec3,

    /// <summary>Four numbers (red, green, blue, alpha) separated by spaces, edited with a colour picker.</summary>
    Color,

    /// <summary>One of <see cref="MaterialPropertyDef.Options"/>.</summary>
    Choice,

    /// <summary>A reference to an asset of <see cref="MaterialPropertyDef.AssetType"/>; the node has the property only once an asset is chosen.</summary>
    Asset,
}

/// <summary>Definition of a property on a <see cref="MaterialNodeDef"/>: its name and the kind of value the editor draws a widget for.</summary>
/// <param name="Name">Property identifier on the node.</param>
/// <param name="Kind">What the value is.</param>
/// <param name="Default">The value a new node starts with (not used by <see cref="MaterialPropertyKind.Asset"/>: such a property is absent until an asset is chosen).</param>
/// <param name="Options">The values a <see cref="MaterialPropertyKind.Choice"/> offers, or null.</param>
/// <param name="AssetType">The asset type (<c>texture</c>) a <see cref="MaterialPropertyKind.Asset"/> accepts, or null.</param>
/// <param name="EmptyText">What the editor shows while an asset property has no asset, or null.</param>
public sealed record MaterialPropertyDef(
    string Name,
    MaterialPropertyKind Kind,
    string Default = "",
    IReadOnlyList<string>? Options = null,
    string? AssetType = null,
    string? EmptyText = null)
{
    /// <summary>A text property.</summary>
    public static MaterialPropertyDef Text(string name, string value) => new(name, MaterialPropertyKind.Text, value);

    /// <summary>A number property.</summary>
    public static MaterialPropertyDef Float(string name, string value) => new(name, MaterialPropertyKind.Float, value);

    /// <summary>A property of two numbers.</summary>
    public static MaterialPropertyDef Vec2(string name, string value) => new(name, MaterialPropertyKind.Vec2, value);

    /// <summary>A property of three numbers.</summary>
    public static MaterialPropertyDef Vec3(string name, string value) => new(name, MaterialPropertyKind.Vec3, value);

    /// <summary>A colour property (four numbers).</summary>
    public static MaterialPropertyDef Color(string name, string value) => new(name, MaterialPropertyKind.Color, value);

    /// <summary>A property that is one of <paramref name="options"/>.</summary>
    public static MaterialPropertyDef Choice(string name, string value, IReadOnlyList<string> options) => new(name, MaterialPropertyKind.Choice, value, options);

    /// <summary>An optional reference to an asset of <paramref name="assetType"/>.</summary>
    public static MaterialPropertyDef Asset(string name, string assetType, string emptyText) => new(name, MaterialPropertyKind.Asset, AssetType: assetType, EmptyText: emptyText);
}

/// <summary>Definition of a node type in a <c>material</c> <see cref="GraphDocument"/>.</summary>
/// <param name="Type">Unique node type identifier (e.g. <c>math.lerp</c>).</param>
/// <param name="Category">Menu category in the graph editor.</param>
/// <param name="Label">Human-readable title.</param>
/// <param name="Pins">Ordered input and output pins.</param>
/// <param name="Properties">The properties of the node type, with the kind of value each holds; a new node gets the ones that are not assets, with their defaults.</param>
public sealed record MaterialNodeDef(
    string Type,
    string Category,
    string Label,
    IReadOnlyList<MaterialPinDef> Pins,
    IReadOnlyList<MaterialPropertyDef> Properties);

/// <summary>Registry of all node types supported by <see cref="MaterialGraphCompiler"/>.</summary>
public static class MaterialGraphRegistry
{
    /// <summary>The <see cref="GraphDocument.Kind"/> value for material graphs.</summary>
    public const string Kind = "material";

    /// <summary>The type of the node that receives the surface values (there is exactly one in a graph).</summary>
    public const string SurfaceOutput = "output.surface";

    /// <summary>The texture slots of a material that a <c>texture.sample</c> node can read, in the order the editor lists them.</summary>
    public static IReadOnlyList<string> TextureSlots { get; } = ["baseColor", "metallicRoughness", "normal", "occlusion", "emissive"];

    private static readonly Dictionary<string, MaterialNodeDef> s_byType;

    /// <summary>All registered material node definitions.</summary>
    public static IReadOnlyList<MaterialNodeDef> All { get; } =
    [
        // Output
        new(SurfaceOutput, "Output", "Surface Output",
        [
            new("baseColor", GraphPinDirection.In, MaterialValueType.Vec3, "float3(1.0, 1.0, 1.0)"),
            new("alpha", GraphPinDirection.In, MaterialValueType.Float, "1.0"),
            new("metallic", GraphPinDirection.In, MaterialValueType.Float, "0.0"),
            new("roughness", GraphPinDirection.In, MaterialValueType.Float, "0.5"),
            new("normal", GraphPinDirection.In, MaterialValueType.Vec3, "worldNormal"),
            new("occlusion", GraphPinDirection.In, MaterialValueType.Float, "1.0"),
            new("emissive", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
        ], []),

        // Constants
        new("const.float", "Constants", "Float",
        [
            new("value", GraphPinDirection.Out, MaterialValueType.Float),
        ], [MaterialPropertyDef.Float("value", "0.5")]),

        new("const.vec2", "Constants", "Vec2",
        [
            new("value", GraphPinDirection.Out, MaterialValueType.Vec2),
        ], [MaterialPropertyDef.Vec2("value", "0 0")]),

        new("const.vec3", "Constants", "Vec3",
        [
            new("value", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], [MaterialPropertyDef.Vec3("value", "0 0 0")]),

        new("const.color", "Constants", "Color",
        [
            new("rgb", GraphPinDirection.Out, MaterialValueType.Vec3),
            new("a", GraphPinDirection.Out, MaterialValueType.Float),
            new("rgba", GraphPinDirection.Out, MaterialValueType.Vec4),
        ], [MaterialPropertyDef.Color("value", "1 1 1 1")]),

        // Inputs
        new("input.uv", "Inputs", "UV",
        [
            new("uv", GraphPinDirection.Out, MaterialValueType.Vec2),
            new("uv1", GraphPinDirection.Out, MaterialValueType.Vec2),
        ], []),

        new("input.worldPos", "Inputs", "World Position",
        [
            new("pos", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("input.normal", "Inputs", "World Normal",
        [
            new("normal", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("input.viewDir", "Inputs", "View Direction",
        [
            new("viewDir", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        // Textures
        new("texture.sample", "Textures", "Sample Texture",
        [
            new("uv", GraphPinDirection.In, MaterialValueType.Vec2, "uv0"),
            new("rgba", GraphPinDirection.Out, MaterialValueType.Vec4),
            new("rgb", GraphPinDirection.Out, MaterialValueType.Vec3),
            new("r", GraphPinDirection.Out, MaterialValueType.Float),
            new("g", GraphPinDirection.Out, MaterialValueType.Float),
            new("b", GraphPinDirection.Out, MaterialValueType.Float),
            new("a", GraphPinDirection.Out, MaterialValueType.Float),
        ],
        [
            MaterialPropertyDef.Choice("slot", "baseColor", TextureSlots),
            MaterialPropertyDef.Asset("texture", "texture", "None (uses slot)"),
        ]),

        // Math
        new("math.add", "Math", "Add",
        [
            new("a", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
            new("b", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.sub", "Math", "Subtract",
        [
            new("a", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
            new("b", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.mul", "Math", "Multiply",
        [
            new("a", GraphPinDirection.In, MaterialValueType.Vec3, "float3(1.0, 1.0, 1.0)"),
            new("b", GraphPinDirection.In, MaterialValueType.Vec3, "float3(1.0, 1.0, 1.0)"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.div", "Math", "Divide",
        [
            new("a", GraphPinDirection.In, MaterialValueType.Vec3, "float3(1.0, 1.0, 1.0)"),
            new("b", GraphPinDirection.In, MaterialValueType.Vec3, "float3(1.0, 1.0, 1.0)"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.lerp", "Math", "Lerp",
        [
            new("a", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
            new("b", GraphPinDirection.In, MaterialValueType.Vec3, "float3(1.0, 1.0, 1.0)"),
            new("t", GraphPinDirection.In, MaterialValueType.Float, "0.5"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.clamp", "Math", "Clamp",
        [
            new("x", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
            new("min", GraphPinDirection.In, MaterialValueType.Float, "0.0"),
            new("max", GraphPinDirection.In, MaterialValueType.Float, "1.0"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.saturate", "Math", "Saturate",
        [
            new("x", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 0.0)"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.pow", "Math", "Power",
        [
            new("base", GraphPinDirection.In, MaterialValueType.Vec3, "float3(1.0, 1.0, 1.0)"),
            new("exp", GraphPinDirection.In, MaterialValueType.Float, "1.0"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.dot", "Math", "Dot",
        [
            new("a", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 1.0)"),
            new("b", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 1.0)"),
            new("result", GraphPinDirection.Out, MaterialValueType.Float),
        ], []),

        new("math.normalize", "Math", "Normalize",
        [
            new("v", GraphPinDirection.In, MaterialValueType.Vec3, "float3(0.0, 0.0, 1.0)"),
            new("result", GraphPinDirection.Out, MaterialValueType.Vec3),
        ], []),

        new("math.oneMinus", "Math", "One Minus",
        [
            new("x", GraphPinDirection.In, MaterialValueType.Float, "0.0"),
            new("result", GraphPinDirection.Out, MaterialValueType.Float),
        ], []),

        new("math.fresnel", "Math", "Fresnel",
        [
            new("power", GraphPinDirection.In, MaterialValueType.Float, "5.0"),
            new("result", GraphPinDirection.Out, MaterialValueType.Float),
        ], []),

        new("math.split", "Math", "Split Vec4",
        [
            new("v", GraphPinDirection.In, MaterialValueType.Vec4, "float4(0.0, 0.0, 0.0, 0.0)"),
            new("x", GraphPinDirection.Out, MaterialValueType.Float),
            new("y", GraphPinDirection.Out, MaterialValueType.Float),
            new("z", GraphPinDirection.Out, MaterialValueType.Float),
            new("w", GraphPinDirection.Out, MaterialValueType.Float),
        ], []),

        new("math.combine", "Math", "Combine",
        [
            new("x", GraphPinDirection.In, MaterialValueType.Float, "0.0"),
            new("y", GraphPinDirection.In, MaterialValueType.Float, "0.0"),
            new("z", GraphPinDirection.In, MaterialValueType.Float, "0.0"),
            new("w", GraphPinDirection.In, MaterialValueType.Float, "1.0"),
            new("xyz", GraphPinDirection.Out, MaterialValueType.Vec3),
            new("xyzw", GraphPinDirection.Out, MaterialValueType.Vec4),
        ], []),
    ];

    static MaterialGraphRegistry()
    {
        s_byType = new Dictionary<string, MaterialNodeDef>(All.Count, StringComparer.Ordinal);
        foreach (MaterialNodeDef def in All)
        {
            s_byType[def.Type] = def;
        }
    }

    /// <summary>Finds a node definition by <paramref name="type"/>, or null.</summary>
    public static MaterialNodeDef? Find(string type) =>
        s_byType.TryGetValue(type, out MaterialNodeDef? def) ? def : null;

    /// <summary>Creates a <see cref="GraphNode"/> with the pins and default properties of <paramref name="type"/>.</summary>
    public static GraphNode CreateNode(string id, string type, float x = 0f, float y = 0f)
    {
        MaterialNodeDef def = Find(type) ?? throw new ArgumentException($"Unknown material node type '{type}'.", nameof(type));
        var pins = new GraphPin[def.Pins.Count];
        for (int i = 0; i < def.Pins.Count; i++)
        {
            MaterialPinDef p = def.Pins[i];
            pins[i] = new GraphPin(p.Name, p.Direction, p.Type.ToString().ToLowerInvariant());
        }

        var properties = new List<GraphProperty>(def.Properties.Count);
        foreach (MaterialPropertyDef p in def.Properties)
        {
            if (p.Kind != MaterialPropertyKind.Asset)
            {
                properties.Add(GraphProperty.Text(p.Name, p.Default));
            }
        }

        return new GraphNode(id, def.Type, x, y, pins, properties);
    }

    /// <summary>True when <paramref name="from"/> can be implicitly converted to <paramref name="to"/>.</summary>
    public static bool CanConvert(MaterialValueType from, MaterialValueType to) => true;

    /// <summary>Converts a Slang expression of type <paramref name="from"/> into type <paramref name="to"/>.</summary>
    public static string ConvertExpression(string expr, MaterialValueType from, MaterialValueType to)
    {
        if (from == to)
        {
            return expr;
        }

        return (from, to) switch
        {
            (MaterialValueType.Float, MaterialValueType.Vec2) => $"float2({expr}, {expr})",
            (MaterialValueType.Float, MaterialValueType.Vec3) => $"float3({expr}, {expr}, {expr})",
            (MaterialValueType.Float, MaterialValueType.Vec4) => $"float4({expr}, {expr}, {expr}, {expr})",
            (MaterialValueType.Vec2, MaterialValueType.Float) => $"({expr}).x",
            (MaterialValueType.Vec2, MaterialValueType.Vec3) => $"float3({expr}, 0.0)",
            (MaterialValueType.Vec2, MaterialValueType.Vec4) => $"float4({expr}, 0.0, 1.0)",
            (MaterialValueType.Vec3, MaterialValueType.Float) => $"({expr}).x",
            (MaterialValueType.Vec3, MaterialValueType.Vec2) => $"({expr}).xy",
            (MaterialValueType.Vec3, MaterialValueType.Vec4) => $"float4({expr}, 1.0)",
            (MaterialValueType.Vec4, MaterialValueType.Float) => $"({expr}).x",
            (MaterialValueType.Vec4, MaterialValueType.Vec2) => $"({expr}).xy",
            (MaterialValueType.Vec4, MaterialValueType.Vec3) => $"({expr}).xyz",
            _ => expr,
        };
    }

    /// <summary>Creates a starter material graph with a color constant and texture sampler alongside the surface output.</summary>
    public static GraphDocument CreateDefaultGraph(AssetUid uid) => new()
    {
        Uid = uid,
        Version = AssetFormats.Graph.Version,
        Kind = Kind,
        Nodes =
        [
            CreateNode("color", "const.color", 40f, 60f),
            CreateNode("tex", "texture.sample", 40f, 240f),
            CreateNode("out", "output.surface", 360f, 100f),
        ],
        Links =
        [
            new GraphLink("color", "rgb", "out", "baseColor"),
        ],
    };
}
#pragma warning restore CA1720
