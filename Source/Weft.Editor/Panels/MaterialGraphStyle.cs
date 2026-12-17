using Weft.Content.Materials;
using Weft.Native.ImNodes;

namespace Weft.Editor.Panels;

/// <summary>The colours of the material graph editor: the canvas, the title bar of each category of node, and the pin of each value type.</summary>
internal static class MaterialGraphStyle
{
    /// <summary>The number of colours <see cref="PushEditorColors"/> pushes (what <see cref="PopEditorColors"/> pops).</summary>
    private const int EditorColorCount = 10;

    /// <summary>Pushes the colours of the canvas, its nodes and its links.</summary>
    public static void PushEditorColors()
    {
        Nodes.PushColorStyle((int)AnodesColor.GridBackground, Abgr(0x14, 0x15, 0x18));
        Nodes.PushColorStyle((int)AnodesColor.GridLine, Abgr(0x22, 0x24, 0x2B));
        Nodes.PushColorStyle((int)AnodesColor.GridLinePrimary, Abgr(0x2E, 0x31, 0x3A));
        Nodes.PushColorStyle((int)AnodesColor.NodeBackground, Abgr(0x20, 0x22, 0x28));
        Nodes.PushColorStyle((int)AnodesColor.NodeBackgroundHovered, Abgr(0x26, 0x29, 0x31));
        Nodes.PushColorStyle((int)AnodesColor.NodeBackgroundSelected, Abgr(0x28, 0x2C, 0x35));
        Nodes.PushColorStyle((int)AnodesColor.NodeOutline, Abgr(0x38, 0x3C, 0x47));
        Nodes.PushColorStyle((int)AnodesColor.Link, Abgr(0x6C, 0x9E, 0xF8));
        Nodes.PushColorStyle((int)AnodesColor.LinkHovered, Abgr(0x8A, 0xB4, 0xFA));
        Nodes.PushColorStyle((int)AnodesColor.LinkSelected, Abgr(0xFF, 0xFF, 0xFF));
    }

    /// <summary>Pops what <see cref="PushEditorColors"/> pushed.</summary>
    public static void PopEditorColors()
    {
        for (int i = 0; i < EditorColorCount; i++)
        {
            Nodes.PopColorStyle();
        }
    }

    /// <summary>The title bar colours (normal, hovered, selected) of a node of <paramref name="category"/> (the registry's category of the node type).</summary>
    public static (uint Title, uint Hovered, uint Selected) CategoryColors(string category) => category switch
    {
        "Output" => (Abgr(0x7A, 0x28, 0x28), Abgr(0x91, 0x32, 0x32), Abgr(0xA8, 0x3B, 0x3B)),
        "Constants" => (Abgr(0x28, 0x60, 0x60), Abgr(0x31, 0x73, 0x73), Abgr(0x3B, 0x88, 0x88)),
        "Inputs" => (Abgr(0x33, 0x60, 0x30), Abgr(0x3D, 0x73, 0x39), Abgr(0x47, 0x86, 0x42)),
        "Textures" => (Abgr(0x8A, 0x50, 0x20), Abgr(0xA1, 0x5E, 0x27), Abgr(0xB8, 0x6D, 0x2E)),
        "Math" => (Abgr(0x29, 0x48, 0x70), Abgr(0x32, 0x57, 0x87), Abgr(0x3B, 0x66, 0x9E)),
        _ => (Abgr(0x36, 0x3B, 0x46), Abgr(0x42, 0x48, 0x56), Abgr(0x4E, 0x55, 0x65)),
    };

    /// <summary>The pin colours (normal, hovered) of a pin that carries <paramref name="type"/>.</summary>
    public static (uint Pin, uint Hovered) PinColor(MaterialValueType type) => type switch
    {
        MaterialValueType.Float => (Abgr(0x9B, 0xB1, 0xC9), Abgr(0xBD, 0xCF, 0xE3)),
        MaterialValueType.Vec2 => (Abgr(0x52, 0xB7, 0x88), Abgr(0x74, 0xD1, 0xA6)),
        MaterialValueType.Vec3 => (Abgr(0xE9, 0xC4, 0x6A), Abgr(0xF5, 0xD7, 0x8C)),
        MaterialValueType.Vec4 => (Abgr(0xC7, 0x7D, 0xFF), Abgr(0xDA, 0xA3, 0xFF)),
        _ => (Abgr(0x9B, 0xB1, 0xC9), Abgr(0xBD, 0xCF, 0xE3)),
    };

    private static uint Abgr(byte r, byte g, byte b, byte a = 0xFF) =>
        ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
}
