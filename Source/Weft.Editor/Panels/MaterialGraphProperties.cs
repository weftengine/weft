using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.DevTools;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Host.Editing;
using Weft.Interop;
using Weft.Native.CImGui;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;
using ContentGraphPin = Weft.Content.Graphs.GraphPin;

namespace Weft.Editor.Panels;

/// <summary>
/// The widgets of the properties of a node in the visual shader editor. What a property is (a number, a colour, a choice, an asset) comes from the node type's <see cref="MaterialPropertyDef"/> in
/// <see cref="MaterialGraphRegistry"/>; this class only draws the widget of each <see cref="MaterialPropertyKind"/> and writes the edit to the <see cref="GraphEditorModel"/>.
/// </summary>
internal static unsafe class MaterialGraphProperties
{
    /// <summary>
    /// Draws the properties of <paramref name="node"/> (its own values: a colour, a number, a texture slot). <paramref name="pickAsset"/> is called when the button of an asset property is pressed: the caller opens its picker.
    /// With <paramref name="compact"/> (what goes in the node itself) each widget is <paramref name="width"/> wide, with no label and the colours as a swatch that opens a picker; without it (the side panel) each has its name
    /// in front and the full widget.
    /// </summary>
    public static void Draw(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, Action<ContentGraphNode, MaterialPropertyDef> pickAsset, bool compact, float width = 0f)
    {
        MaterialNodeDef? def = MaterialGraphRegistry.Find(node.Type);
        foreach (GraphProperty prop in node.Properties)
        {
            if (prop.IsRef || IsPinDefault(prop.Name))
            {
                continue;   // an asset property: drawn below, from the registry; a value of an input pin: drawn at the pin
            }

            MaterialPropertyDef? propDef = def?.Properties.FirstOrDefault(p => p.Name == prop.Name);
            if (!compact)
            {
                Ui.Text(FieldLabels.Humanize(prop.Name));
            }

            DrawValue(model, node, prop, propDef ?? MaterialPropertyDef.Text(prop.Name, ""), compact, width);
        }

        if (def is null)
        {
            return;
        }

        foreach (MaterialPropertyDef propDef in def.Properties.Where(p => p.Kind == MaterialPropertyKind.Asset))
        {
            if (!compact)
            {
                Ui.Text(FieldLabels.Humanize(propDef.Name));
            }

            DrawAsset(ctx, model, node, propDef, pickAsset, compact ? width : Gui.Scaled(220f));
        }
    }

    /// <summary>Whether <paramref name="name"/> is the name of the property that holds the value of an unconnected input pin (<see cref="MaterialGraphRegistry.DefaultPropertyPrefix"/>).</summary>
    internal static bool IsPinDefault(string name) => name.StartsWith(MaterialGraphRegistry.DefaultPropertyPrefix, StringComparison.Ordinal);

    /// <summary>The numbers an unconnected input pin has now: the node's <c>default.&lt;pin&gt;</c> property, or the pin's own default; null for a pin whose default is computed by the shader (<c>uv0</c>) and for an output.</summary>
    internal static float[]? PinValue(ContentGraphNode node, ContentGraphPin pin)
    {
        if (pin.Direction != GraphPinDirection.In || MaterialGraphRegistry.Find(node.Type)?.Pins.FirstOrDefault(p => p.Name == pin.Name && p.Direction == GraphPinDirection.In) is not { DefaultNumbers: { } defaults })
        {
            return null;
        }

        return node.FindProperty(MaterialGraphRegistry.DefaultPropertyPrefix + pin.Name) is { IsRef: false } property ? ParseFloats(property.Value, defaults) : defaults;
    }

    /// <summary>How wide the value of the input pin <paramref name="pin"/> is drawn next to its label (<see cref="DrawPinValue"/>), 0 when it has none.</summary>
    internal static float PinValueWidth(ContentGraphNode node, ContentGraphPin pin) => PinValue(node, pin) is { } values
        ? Gui.Scaled(values.Length switch { 1 => 56f, 2 => 92f, _ => 30f })
        : 0f;

    /// <summary>Draws the value of the unconnected input pin <paramref name="pin"/> (as wide as <see cref="PinValueWidth"/>) and writes an edit to the node: a number is a drag field, two are two, three or four are a colour swatch that opens a picker.</summary>
    internal static void DrawPinValue(GraphEditorModel model, ContentGraphNode node, ContentGraphPin pin)
    {
        if (PinValue(node, pin) is not { } values)
        {
            return;
        }

        string id = $"##{node.Id}_in_{pin.Name}";
        string name = MaterialGraphRegistry.DefaultPropertyPrefix + pin.Name;
        bool changed = values.Length switch
        {
            1 => DragOne(id, values, Gui.Scaled(56f)),
            2 => DragVector(id, values, Gui.Scaled(92f)),
            _ => ColorSwatch(id, values),
        };
        if (changed)
        {
            model.SetProperty(node.Id, GraphProperty.Text(name, FormatFloats(values)), merge: true);
        }
    }

    /// <summary>The numbers in <paramref name="raw"/> (separated by spaces); a missing or unreadable one is the matching one of <paramref name="fallback"/>.</summary>
    internal static float[] ParseFloats(string raw, float[] fallback)
    {
        float[] result = [.. fallback];
        string[] parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(result.Length, parts.Length); i++)
        {
            if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                result[i] = parsed;
            }
        }

        return result;
    }

    /// <summary>The numbers as the graph file writes them: shortest text that reads back the same, separated by spaces.</summary>
    internal static string FormatFloats(float[] values) =>
        string.Join(' ', values.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));

    private static void DrawValue(GraphEditorModel model, ContentGraphNode node, GraphProperty prop, MaterialPropertyDef def, bool compact, float width)
    {
        string id = $"##{node.Id}_{prop.Name}";
        float full = compact ? width : Gui.Scaled(220f);
        switch (def.Kind)
        {
            case MaterialPropertyKind.Float:
            {
                float[] v = ParseFloats(prop.Value, ParseFloats(def.Default, [0f]));
                if (DragOne(id, v, full))
                {
                    Set(model, node, prop, v);
                }

                break;
            }

            case MaterialPropertyKind.Vec2:
            {
                float[] v = ParseFloats(prop.Value, ParseFloats(def.Default, new float[2]));
                if (DragVector(id, v, full))
                {
                    Set(model, node, prop, v);
                }

                break;
            }

            case MaterialPropertyKind.Vec3 or MaterialPropertyKind.Color:
            {
                bool color = def.Kind == MaterialPropertyKind.Color;
                float[] v = ParseFloats(prop.Value, color ? [1f, 1f, 1f, 1f] : ParseFloats(def.Default, new float[3]));
                if (ColorSwatch(id, v, full))
                {
                    Set(model, node, prop, v);
                }

                break;
            }

            case MaterialPropertyKind.Choice:
            {
                string[] options = [.. def.Options ?? []];
                int selected = Math.Max(0, Array.IndexOf(options, prop.Value));
                ImGui.SetNextItemWidth(full);
                if (Ui.Combo(id, ref selected, options))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, options[selected]));
                }

                break;
            }

            default:
            {
                string text = prop.Value;
                ImGui.SetNextItemWidth(full);
                if (Gui.InputText(id, ref text))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, text), merge: true);
                }

                break;
            }
        }
    }

    private static void Set(GraphEditorModel model, ContentGraphNode node, GraphProperty prop, float[] values) =>
        model.SetProperty(node.Id, GraphProperty.Text(prop.Name, FormatFloats(values)), merge: true);

    private static bool DragOne(string id, float[] values, float width)
    {
        ImGui.SetNextItemWidth(width);
        return Gui.DragFloat(id, ref values[0], 0.01f, float.MinValue, float.MaxValue, "%.2f");
    }

    // Two numbers side by side, sharing the width; the colour markers of ImGui tell which is x and which y.
    private static bool DragVector(string id, float[] values, float width)
    {
        ImGui.SetNextItemWidth(width);
        fixed (byte* label = Utf8.ToZeroTerminated(id))
        fixed (byte* fmt = Utf8.ToZeroTerminated("%.2f"))
        fixed (float* ptr = values)
        {
            return ImGui.DragFloat2(label, ptr, 0.01f, 0f, 0f, fmt, ImGuiSliderFlags.None);
        }
    }

    // A colour (three numbers, or four with alpha) as a swatch button that opens a popup with the picker (which has the numbers). Without a width it is a small square next to a pin's label.
    private static bool ColorSwatch(string id, float[] values, float width = 0f)
    {
        bool alpha = values.Length == 4;
        float side = ImGui.GetFrameHeight();
        var color = new ImVec4 { X = values[0], Y = values[1], Z = values[2], W = alpha ? values[3] : 1f };
        bool changed = false;
        bool pressed;
        fixed (byte* label = Utf8.ToZeroTerminated(id + "_swatch"))
        {
            pressed = ImGui.ColorButton(label, color, alpha ? ImGuiColorEditFlags.AlphaPreviewHalf : ImGuiColorEditFlags.NoAlpha, Gui.V(new Vector2(width > 0f ? width : side, side)));
        }

        string popup = id + "_popup";
        if (pressed)
        {
            Gui.OpenMenu(popup);
        }

        if (Gui.BeginPopup(popup))
        {
            float[] edit = [values[0], values[1], values[2], alpha ? values[3] : 1f];
            fixed (byte* label = Utf8.ToZeroTerminated(id + "_picker"))
            fixed (float* ptr = edit)
            {
                ImGuiColorEditFlags flags = ImGuiColorEditFlags.Float | (alpha ? ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf : ImGuiColorEditFlags.NoAlpha);
                if (ImGui.ColorPicker4(label, ptr, flags, null))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                Array.Copy(edit, values, values.Length);
            }

            ImGui.EndPopup();
        }

        return changed;
    }

    // An asset property: a button with the file's name that opens the caller's picker, a drop target for a file of the property's type, and a button that takes the property off the node.
    private static void DrawAsset(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, MaterialPropertyDef def, Action<ContentGraphNode, MaterialPropertyDef> pickAsset, float width)
    {
        GraphProperty? prop = node.FindProperty(def.Name);
        bool has = prop is { IsRef: true, Ref.IsEmpty: false };
        string? resolved = has ? ctx.Project.Session.World.Assets?.Resolve(prop!.Ref) : null;
        string display = !has
            ? def.EmptyText ?? "None"
            : resolved is not null
                ? VfsPath.FileName(resolved)
                : prop!.Ref.ToString();

        if (Gui.Button($"{display}##{def.Name}_{node.Id}", new Vector2(has ? width - ImGui.GetFrameHeight() - ImGui.GetStyle()->ItemSpacing.X : width, 0f)))
        {
            pickAsset(node, def);
        }

        if (resolved is not null)
        {
            Gui.Tooltip(resolved);
        }

        AcceptDrop(ctx, model, node, def);
        if (has)
        {
            Gui.SameLine(0f);
            if (EditorUi.ToolButton(ctx.Icons, IconId.Close, $"clr_{def.Name}_{node.Id}", "Clear", tint: EditorTheme.TextMuted))
            {
                model.RemoveProperty(node.Id, def.Name);
            }
        }
    }

    // A file of the property's type that is dropped on the widget drawn last becomes the property.
    private static void AcceptDrop(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, MaterialPropertyDef def)
    {
        if (Gui.BeginDropTarget())
        {
            if (Gui.AcceptText("ASSET") is { } dropped && AssetKinds.TypeOfPath(dropped) == def.AssetType)
            {
                model.SetProperty(node.Id, GraphProperty.Asset(def.Name, RefOf(ctx, dropped)));
            }

            Gui.EndDropTarget();
        }
    }

    /// <summary>The path of the texture that <paramref name="node"/> samples, or null when it names none or the file is missing.</summary>
    internal static string? TextureOf(EditorContext ctx, ContentGraphNode node) =>
        TextureProperty(node) is { } def && node.FindProperty(def.Name) is { IsRef: true, Ref.IsEmpty: false } property ? ctx.Project.Session.World.Assets?.Resolve(property.Ref) : null;

    private static MaterialPropertyDef? TextureProperty(ContentGraphNode node) =>
        MaterialGraphRegistry.Find(node.Type)?.Properties.FirstOrDefault(static p => p.Kind == MaterialPropertyKind.Asset && p.AssetType == "texture");

    /// <summary>Draws the texture that <paramref name="node"/> samples in a square: larger while the pointer rests on it, and a texture dropped on it takes its place.</summary>
    internal static void DrawPicture(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, float side)
    {
        if (TextureProperty(node) is not { } def || TextureOf(ctx, node) is not { } path)
        {
            return;
        }

        Vector2 min = Gui.CursorScreen;
        Vector2 max = min + new Vector2(side, side);
        ImDrawList* draw = ImGui.GetWindowDrawList();
        if (!AssetPictures.Draw(draw, ctx.Thumbnails, path, min, side))
        {
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(max), EditorTheme.TileWell, 0f, ImDrawFlags.None);    // its picture is on its way
        }

        ImGui.ImDrawListAddRect(draw, Gui.V(min), Gui.V(max), GraphStyle.NodeOutline, 0f, 1f, ImDrawFlags.None);
        ImGui.Dummy(Gui.V(new Vector2(side, side)));    // no button: the node is dragged by its picture too
        AssetPictures.Tooltip(ctx.Thumbnails, path, path);
        AcceptDrop(ctx, model, node, def);
    }

    /// <summary>The reference to the file at <paramref name="path"/>, with its UID when the project knows one.</summary>
    internal static AssetRef RefOf(EditorContext ctx, string path) =>
        ctx.Project.Session.World.Assets?.RefOf(path) ?? AssetRef.FromPath(path);
}
