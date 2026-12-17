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
using Weft.Host.Editing;
using Weft.Interop;
using Weft.Native.CImGui;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;

namespace Weft.Editor.Panels;

/// <summary>
/// The widgets of the properties of a node in the material graph editor. What a property is (a number, a colour, a choice, an asset) comes from the node type's <see cref="MaterialPropertyDef"/> in
/// <see cref="MaterialGraphRegistry"/>; this class only draws the widget of each <see cref="MaterialPropertyKind"/> and writes the edit to the <see cref="GraphEditorModel"/>.
/// </summary>
internal static unsafe class MaterialGraphProperties
{
    /// <summary>Draws the properties of <paramref name="node"/>. <paramref name="pickAsset"/> is called when the button of an asset property is pressed: the caller opens its picker.</summary>
    public static void Draw(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, Action<ContentGraphNode, MaterialPropertyDef> pickAsset)
    {
        MaterialNodeDef? def = MaterialGraphRegistry.Find(node.Type);
        foreach (GraphProperty prop in node.Properties)
        {
            if (prop.IsRef)
            {
                continue;   // an asset property: drawn below, from the registry
            }

            MaterialPropertyDef? propDef = def?.Properties.FirstOrDefault(p => p.Name == prop.Name);
            DrawValue(model, node, prop, propDef ?? MaterialPropertyDef.Text(prop.Name, ""));
        }

        if (def is null)
        {
            return;
        }

        foreach (MaterialPropertyDef propDef in def.Properties.Where(p => p.Kind == MaterialPropertyKind.Asset))
        {
            DrawAsset(ctx, model, node, propDef, pickAsset);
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

    private static void DrawValue(GraphEditorModel model, ContentGraphNode node, GraphProperty prop, MaterialPropertyDef def)
    {
        string id = $"##{node.Id}_{prop.Name}";
        switch (def.Kind)
        {
            case MaterialPropertyKind.Float:
            {
                float[] v = ParseFloats(prop.Value, ParseFloats(def.Default, [0f]));
                ImGui.SetNextItemWidth(Gui.Scaled(100f));
                if (Gui.DragFloat(id, ref v[0], 0.01f, float.MinValue, float.MaxValue, "%.3f"))
                {
                    Set(model, node, prop, v);
                }

                break;
            }

            case MaterialPropertyKind.Vec2 or MaterialPropertyKind.Vec3:
            {
                float[] v = ParseFloats(prop.Value, ParseFloats(def.Default, new float[def.Kind == MaterialPropertyKind.Vec2 ? 2 : 3]));
                ImGui.SetNextItemWidth(Gui.Scaled(v.Length == 2 ? 140f : 180f));
                if (DragVector(id, v))
                {
                    Set(model, node, prop, v);
                }

                break;
            }

            case MaterialPropertyKind.Color:
            {
                float[] v = ParseFloats(prop.Value, [1f, 1f, 1f, 1f]);
                ImGui.SetNextItemWidth(Gui.Scaled(180f));
                if (ColorEdit(id, v))
                {
                    Set(model, node, prop, v);
                }

                break;
            }

            case MaterialPropertyKind.Choice:
            {
                string[] options = [.. def.Options ?? []];
                int selected = Math.Max(0, Array.IndexOf(options, prop.Value));
                ImGui.SetNextItemWidth(Gui.Scaled(140f));
                if (Ui.Combo(id, ref selected, options))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, options[selected]));
                }

                break;
            }

            default:
            {
                string text = prop.Value;
                ImGui.SetNextItemWidth(Gui.Scaled(120f));
                if (Gui.InputText(id, ref text))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, text));
                }

                break;
            }
        }
    }

    private static void Set(GraphEditorModel model, ContentGraphNode node, GraphProperty prop, float[] values) =>
        model.SetProperty(node.Id, GraphProperty.Text(prop.Name, FormatFloats(values)));

    private static bool DragVector(string id, float[] values)
    {
        fixed (byte* label = Utf8.ToZeroTerminated(id))
        fixed (byte* fmt = Utf8.ToZeroTerminated("%.3f"))
        fixed (float* ptr = values)
        {
            return values.Length == 2
                ? ImGui.DragFloat2(label, ptr, 0.01f, 0f, 0f, fmt, ImGuiSliderFlags.ColorMarkers)
                : ImGui.DragFloat3(label, ptr, 0.01f, 0f, 0f, fmt, ImGuiSliderFlags.ColorMarkers);
        }
    }

    private static bool ColorEdit(string id, float[] values)
    {
        fixed (byte* label = Utf8.ToZeroTerminated(id))
        fixed (float* ptr = values)
        {
            return ImGui.ColorEdit4(label, ptr, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.AlphaPreviewHalf);
        }
    }

    // An asset property: a button with the file's name that opens the caller's picker, a drop target for a file of the property's type, and a button that takes the property off the node.
    private static void DrawAsset(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, MaterialPropertyDef def, Action<ContentGraphNode, MaterialPropertyDef> pickAsset)
    {
        GraphProperty? prop = node.FindProperty(def.Name);
        bool has = prop is { IsRef: true, Ref.IsEmpty: false };
        string? resolved = has ? ctx.Project.Session.World.Assets?.Resolve(prop!.Ref) : null;
        string display = !has
            ? def.EmptyText ?? "None"
            : resolved is not null
                ? VfsPath.FileName(resolved)
                : prop!.Ref.ToString();

        if (Gui.Button($"{display}##{def.Name}_{node.Id}", new Vector2(Gui.Scaled(140f), 0f)))
        {
            pickAsset(node, def);
        }

        if (resolved is not null)
        {
            Gui.Tooltip(resolved);
        }

        if (Gui.BeginDropTarget())
        {
            if (Gui.AcceptText("ASSET") is { } dropped && AssetKinds.TypeOfPath(dropped) == def.AssetType)
            {
                model.SetProperty(node.Id, GraphProperty.Asset(def.Name, RefOf(ctx, dropped)));
            }

            Gui.EndDropTarget();
        }

        if (has)
        {
            Ui.SameLine();
            if (Gui.SmallButton($"x##clr_{def.Name}_{node.Id}"))
            {
                model.RemoveProperty(node.Id, def.Name);
            }
        }
    }

    /// <summary>The reference to the file at <paramref name="path"/>, with its UID when the project knows one.</summary>
    internal static AssetRef RefOf(EditorContext ctx, string path) =>
        ctx.Project.Session.World.Assets?.RefOf(path) ?? AssetRef.FromPath(path);
}
