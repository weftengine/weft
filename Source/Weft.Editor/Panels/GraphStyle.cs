using Weft.Editor.Icons;
using Weft.Native.ImNodes;

namespace Weft.Editor.Panels;

/// <summary>How a category of node looks: the colour of its header band (normal, hovered, selected) and its icon.</summary>
/// <param name="Title">The header colour.</param>
/// <param name="Hovered">The header colour while the pointer is over the node.</param>
/// <param name="Selected">The header colour while the node is selected.</param>
/// <param name="Icon">The icon in the header.</param>
internal readonly record struct GraphCategoryStyle(uint Title, uint Hovered, uint Selected, IconId Icon);

/// <summary>
/// The colours and sizes of the graph editors (the visual shader and the animation graph): the canvas and its grid, the nodes, the frames, the header of each category of node and the pin and link of each value type.
/// Colours are 0xAABBGGRR, what the node editor takes; <see cref="Abgr"/> makes one from red, green and blue.
/// </summary>
internal static class GraphStyle
{
    // The colours the node editor itself draws, pushed around the whole canvas. The grid it draws is made invisible: the canvas draws its own (two levels of dots and lines).
    private const int EditorColorCount = 10;

    /// <summary>How much of the canvas the minimap takes (a fraction of its width and height): small, so that it hides little of the graph.</summary>
    public const float MinimapSize = 0.12f;

    /// <summary>The corner of the canvas the minimap is in: the bottom left, which a graph (inputs on the left, the output on the right, the side panel beside) leaves emptiest.</summary>
    public const AnodesMiniMapLocation MinimapLocation = AnodesMiniMapLocation.BottomLeft;

    /// <summary>The canvas's background.</summary>
    public static readonly uint Background = Abgr(0x14, 0x15, 0x18);

    /// <summary>The small dots of the grid, one at each crossing.</summary>
    public static readonly uint GridDot = Abgr(0x35, 0x38, 0x42);

    /// <summary>The lines of the grid that come every <see cref="GridMajorEvery"/> crossings.</summary>
    public static readonly uint GridMajor = Abgr(0x22, 0x24, 0x2B);

    /// <summary>The distance between two crossings of the grid, in points.</summary>
    public const float GridSpacing = 24f;

    /// <summary>How many crossings apart the lines of the grid's second level are.</summary>
    public const int GridMajorEvery = 5;

    /// <summary>The body of a node (below its header): darker than the header and than the window.</summary>
    public static readonly uint NodeBody = Abgr(0x1A, 0x1C, 0x21);

    /// <summary>The body of a node while the pointer is over it.</summary>
    public static readonly uint NodeBodyHovered = Abgr(0x1F, 0x21, 0x28);

    /// <summary>The body of a selected node.</summary>
    public static readonly uint NodeBodySelected = Abgr(0x21, 0x24, 0x2C);

    /// <summary>The outline of a node.</summary>
    public static readonly uint NodeOutline = Abgr(0x3A, 0x3E, 0x4A);

    /// <summary>The outline of a selected node: the editor's accent colour.</summary>
    public static readonly uint Selection = Abgr(0x4C, 0x8B, 0xF5);

    /// <summary>The text of a header: white.</summary>
    public const uint HeaderText = 0xFFFFFFFF;

    /// <summary>The text of a label of a pin.</summary>
    public static readonly uint PinText = Abgr(0xC9, 0xCD, 0xD6);

    /// <summary>The corner rounding of a node, in points.</summary>
    public const float NodeRounding = 7f;

    /// <summary>The padding inside a node, in points.</summary>
    public const float NodePaddingX = 10f;

    /// <summary>The padding above and below what is in a node, in points.</summary>
    public const float NodePaddingY = 7f;

    /// <summary>The radius of a pin, in points.</summary>
    public const float PinRadius = 5.5f;

    /// <summary>The thickness of a link, in points.</summary>
    public const float LinkThickness = 2.5f;

    /// <summary>The thickness of the outline of a selected node.</summary>
    public const float SelectedBorder = 2f;

    /// <summary>The fill of a frame (a group), over the grid and under the nodes.</summary>
    public static readonly uint FrameFill = Abgr(0x4C, 0x8B, 0xF5, 0x16);

    /// <summary>The fill of the title band of a frame.</summary>
    public static readonly uint FrameTitleFill = Abgr(0x4C, 0x8B, 0xF5, 0x40);

    /// <summary>The outline of a frame.</summary>
    public static readonly uint FrameOutline = Abgr(0x4C, 0x8B, 0xF5, 0x90);

    /// <summary>The height of the title band of a frame, in points.</summary>
    public const float FrameTitleHeight = 24f;

    /// <summary>The corner rounding of a frame, in points.</summary>
    public const float FrameRounding = 8f;

    /// <summary>The colour of the status that says the graph compiles.</summary>
    public static readonly uint Good = Abgr(0x5F, 0xCF, 0x80);

    /// <summary>The colour of the status that says the graph does not compile.</summary>
    public static readonly uint Bad = Abgr(0xF0, 0x62, 0x62);

    /// <summary>The border of the image of the material preview.</summary>
    public static readonly uint PreviewBackground = Abgr(0x26, 0x26, 0x26);

    /// <summary>Pushes the colours of the canvas, its nodes and its links.</summary>
    public static void PushEditorColors()
    {
        Nodes.PushColorStyle((int)AnodesColor.GridBackground, Background);
        Nodes.PushColorStyle((int)AnodesColor.GridLine, 0);
        Nodes.PushColorStyle((int)AnodesColor.GridLinePrimary, 0);
        Nodes.PushColorStyle((int)AnodesColor.NodeBackground, NodeBody);
        Nodes.PushColorStyle((int)AnodesColor.NodeBackgroundHovered, NodeBodyHovered);
        Nodes.PushColorStyle((int)AnodesColor.NodeBackgroundSelected, NodeBodySelected);
        Nodes.PushColorStyle((int)AnodesColor.NodeOutline, NodeOutline);
        Nodes.PushColorStyle((int)AnodesColor.Link, Abgr(0x6C, 0x9E, 0xF8));
        Nodes.PushColorStyle((int)AnodesColor.LinkHovered, Abgr(0x8A, 0xB4, 0xFA));
        Nodes.PushColorStyle((int)AnodesColor.LinkSelected, 0xFFFFFFFF);
        Nodes.PushStyleVarFloat((int)AnodesStyleVar.PinCircleRadius, PinRadius);
        Nodes.PushStyleVarFloat((int)AnodesStyleVar.PinHoverRadius, 14f);
        Nodes.PushStyleVarFloat((int)AnodesStyleVar.LinkThickness, LinkThickness);
    }

    /// <summary>Pops what <see cref="PushEditorColors"/> pushed.</summary>
    public static void PopEditorColors()
    {
        Nodes.PopStyleVar(3);
        for (int i = 0; i < EditorColorCount; i++)
        {
            Nodes.PopColorStyle();
        }
    }

    /// <summary>The look of a node of <paramref name="category"/> (the registry's category of the node type), in a visual shader or an animation graph.</summary>
    public static GraphCategoryStyle Category(string category) => category switch
    {
        "Output" => new(Abgr(0x7A, 0x28, 0x28), Abgr(0x91, 0x32, 0x32), Abgr(0xA8, 0x3B, 0x3B), IconId.Export),
        "Constants" => new(Abgr(0x28, 0x60, 0x60), Abgr(0x31, 0x73, 0x73), Abgr(0x3B, 0x88, 0x88), IconId.Component),
        "Inputs" => new(Abgr(0x33, 0x60, 0x30), Abgr(0x3D, 0x73, 0x39), Abgr(0x47, 0x86, 0x42), IconId.Import),
        "Textures" => new(Abgr(0x8A, 0x50, 0x20), Abgr(0xA1, 0x5E, 0x27), Abgr(0xB8, 0x6D, 0x2E), IconId.Shapes),
        "Math" => new(Abgr(0x29, 0x48, 0x70), Abgr(0x32, 0x57, 0x87), Abgr(0x3B, 0x66, 0x9E), IconId.Transform),
        "Clips" => new(Abgr(0x6B, 0x3A, 0x7A), Abgr(0x7E, 0x45, 0x91), Abgr(0x91, 0x50, 0xA8), IconId.Play),
        "Blending" => new(Abgr(0x29, 0x48, 0x70), Abgr(0x32, 0x57, 0x87), Abgr(0x3B, 0x66, 0x9E), IconId.Reverb),
        "Flow" => new(Abgr(0x33, 0x60, 0x30), Abgr(0x3D, 0x73, 0x39), Abgr(0x47, 0x86, 0x42), IconId.Step),
        _ => new(Abgr(0x36, 0x3B, 0x46), Abgr(0x42, 0x48, 0x56), Abgr(0x4E, 0x55, 0x65), IconId.Component),
    };

    /// <summary>The pin colours (normal, hovered) of a pin that carries <paramref name="type"/> (the pin's type as the graph file writes it); the link that starts at it has the normal colour.</summary>
    public static (uint Pin, uint Hovered) PinColor(string type) => type switch
    {
        "float" => (Abgr(0x9B, 0xB1, 0xC9), Abgr(0xBD, 0xCF, 0xE3)),
        "vec2" => (Abgr(0x52, 0xB7, 0x88), Abgr(0x74, 0xD1, 0xA6)),
        "vec3" => (Abgr(0xE9, 0xC4, 0x6A), Abgr(0xF5, 0xD7, 0x8C)),
        "vec4" => (Abgr(0xC7, 0x7D, 0xFF), Abgr(0xDA, 0xA3, 0xFF)),
        "texture" => (Abgr(0xF2, 0x8B, 0x45), Abgr(0xF7, 0xA6, 0x70)),
        "pose" => (Abgr(0x5F, 0xCF, 0xD6), Abgr(0x84, 0xDE, 0xE3)),
        _ => (Abgr(0x9B, 0xB1, 0xC9), Abgr(0xBD, 0xCF, 0xE3)),
    };

    /// <summary>The colour with transparency <paramref name="alpha"/> (0 to 255) instead of its own.</summary>
    public static uint WithAlpha(uint abgr, byte alpha) => (abgr & 0x00FFFFFF) | ((uint)alpha << 24);

    /// <summary>Makes a colour from red, green, blue and alpha, as 0xAABBGGRR.</summary>
    public static uint Abgr(byte r, byte g, byte b, byte a = 0xFF) =>
        ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
}
