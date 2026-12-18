using System;
using System.Collections.Generic;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Inspector;

/// <summary>
/// The inspector's widgets as Dear ImGui draws them. It has no logic of its own (what a field shows and what an edit does is in <see cref="BuiltInDrawers"/> and <see cref="InspectorView"/>, which are
/// tested through a fake), only the calls: a field the selected entities disagree on has ImGui's <c>MixedValue</c> flag pushed around it, so a drag field or a checkbox shows that.
/// </summary>
public sealed unsafe class ImGuiInspectorUi : IInspectorUi
{
    private bool _active;
    private bool _deactivated;
    private bool _sameLine;

    /// <summary>The editor's icons for the buttons and menus; null (tests, no GPU) for text alone.</summary>
    public EditorIcons? Icons { get; set; }

    /// <inheritdoc />
    public bool ItemActive => _active;

    /// <inheritdoc />
    public bool ItemDeactivatedAfterEdit => _deactivated;

    /// <inheritdoc />
    public void PushId(string id)
    {
        Gui.PushId(id);
        _active = false;
        _deactivated = false;
    }

    /// <inheritdoc />
    public void PopId() => Gui.PopId();

    /// <inheritdoc />
    public void BeginDisabled(bool disabled) => ImGui.BeginDisabled(disabled);

    /// <inheritdoc />
    public void EndDisabled() => ImGui.EndDisabled();

    /// <inheritdoc />
    public void Heading(string text) => Gui.SeparatorText(text);

    /// <inheritdoc />
    public void Text(string text) => Ui.Text(text);

    /// <inheritdoc />
    public void Tooltip(string text) => Gui.Tooltip(text);

    /// <inheritdoc />
    public bool Drag(string label, Span<double> values, double speed, double min, double max, string format, bool mixed)
    {
        string widget = Gui.Field(label);
        Mixed(mixed);
        bool changed = Gui.DragDoubles(widget, values, speed, min, max, format);
        Unmixed(mixed);
        Remember(false);
        return changed;
    }

    /// <inheritdoc />
    public bool Toggle(string label, ref bool value, bool mixed)
    {
        Mixed(mixed);
        bool changed = Gui.Checkbox(label, ref value);
        Unmixed(mixed);
        Remember(false);
        return changed;
    }

    /// <inheritdoc />
    public int Combo(string label, string preview, IReadOnlyList<string> items, int selected)
    {
        int picked = -1;
        fixed (byte* text = Utf8.ToZeroTerminated(Gui.Field(label)))
        fixed (byte* shown = Utf8.ToZeroTerminated(preview))
        {
            if (ImGui.BeginCombo(text, shown, ImGuiComboFlags.None))
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (Gui.Selectable($"{items[i]}##{i}", i == selected))
                    {
                        picked = i;
                    }
                }

                ImGui.EndCombo();
            }
        }

        Remember(false);
        return picked;
    }

    /// <inheritdoc />
    public bool BeginNode(string id, string text) => Gui.TreeNode($"{text}##{id}", ImGuiTreeNodeFlags.None);

    /// <inheritdoc />
    public void EndNode() => Gui.TreePop();

    /// <inheritdoc />
    public bool Color(string label, Span<float> rgb, bool mixed)
    {
        bool changed;
        string widget = Gui.Field(label);
        Mixed(mixed);
        fixed (byte* text = Utf8.ToZeroTerminated(widget))
        fixed (float* channels = rgb)
        {
            // HDR keeps what is above one (the fields take any number); Float shows the channels as 0 to 1 numbers, not 0 to 255.
            changed = ImGui.ColorEdit3(text, channels, ImGuiColorEditFlags.Hdr | ImGuiColorEditFlags.Float);
        }

        Unmixed(mixed);

        // The picker is a popup of its own: while a drag in it goes on, some item is active even though the colour button is not.
        Remember(true);
        return changed;
    }

    /// <inheritdoc />
    public bool EntityReference(string label, string text, ref ulong id, bool mixed)
    {
        Gui.PushId(label);
        bool changed = false;
        float width = ReferenceWidth(label, out bool beside);
        Gui.Button($"{text}##ref", new System.Numerics.Vector2(width, 0));
        if (Gui.BeginDropTarget())
        {
            if (Gui.AcceptId("ENTITY") is { } dropped)
            {
                id = dropped;
                changed = true;
            }

            Gui.EndDropTarget();
        }

        Gui.SameLine();
        if (IconUi.SmallButton(Icons, IconId.Close, "Clear"))
        {
            id = 0;
            changed = true;
        }

        ReferenceLabel(label, beside);
        Gui.PopId();
        return changed;
    }

    /// <inheritdoc />
    public AssetFieldResult AssetReference(string label, in AssetFieldView view, AssetPicker picker)
    {
        Gui.PushId(label);
        AssetFieldResult result = default;
        bool broken = view.Broken;
        float width = ReferenceWidth(label, out bool beside);
        if (broken)
        {
            ImGui.PushStyleColorVec4(ImGuiCol.Text, new ImVec4 { X = 1f, Y = 0.35f, Z = 0.3f, W = 1f });
        }

        ImGui.PushStyleVarVec2(ImGuiStyleVar.ButtonTextAlign, new ImVec2 { X = 0f, Y = 0.5f });
        bool open = Gui.Button($"{view.Text}##asset", new System.Numerics.Vector2(width, 0));
        ImGui.PopStyleVar(1);
        if (broken)
        {
            ImGui.PopStyleColor(1);
        }

        if (view.Detail is { } detail)
        {
            Gui.Tooltip(detail);
        }

        if (Gui.BeginDropTarget())
        {
            if (Gui.AcceptText("ASSET") is { } dropped)
            {
                result = new AssetFieldResult(AssetFieldAction.Drop, dropped);
            }

            Gui.EndDropTarget();
        }

        if (Gui.BeginContextMenu("assetmenu"))
        {
            if (IconUi.MenuItem(Icons, IconId.Search, "Show in assets", null, view.CanShow))
            {
                result = new AssetFieldResult(AssetFieldAction.Show);
            }

            Gui.EndPopup();
        }

        if (open)
        {
            picker.Open();
            Gui.OpenPopup("pick");
        }

        if (DrawPicker(picker) is { } picked)
        {
            result = new AssetFieldResult(AssetFieldAction.Pick, picked);
        }

        Gui.SameLine();
        ImGui.PushStyleColorVec4(ImGuiCol.Button, new ImVec4 { X = 0f, Y = 0f, Z = 0f, W = 0f });
        if (IconUi.SmallButton(Icons, IconId.Close, "Clear"))
        {
            result = new AssetFieldResult(AssetFieldAction.Clear);
        }

        ImGui.PopStyleColor(1);

        ReferenceLabel(label, beside);
        if (view.Problem is { } problem)
        {
            Ui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.3f, 1f), problem);
        }

        Gui.PopId();
        Remember(false);
        return result;
    }

    // The button of a reference field and its Clear button take the place of one field, so the label starts where the labels of the other fields do. Gives the width of the button.
    private float ReferenceWidth(string label, out bool beside)
    {
        _ = Gui.FieldLabel(label, out float width, out bool above);
        beside = !above;
        float clear = IconUi.ButtonWidth(Icons, IconId.Close, "Clear") + ImGui.GetStyle()->ItemSpacing.X;
        return Math.Max(ImGui.GetFontSize() * 3f, width - clear);
    }

    private static void ReferenceLabel(string label, bool beside)
    {
        if (beside)
        {
            Gui.SameLine(ImGui.GetStyle()->ItemInnerSpacing.X);
            Ui.Text(label);
        }
    }

    // The popup: a filter box and the files that match, drawn through a clipper so that only the rows on the screen cost anything. Returns the path chosen this frame.
    private static string? DrawPicker(AssetPicker picker)
    {
        if (!Gui.BeginPopup("pick"))
        {
            return null;
        }

        string? picked = null;
        Ui.Text($"Pick a {picker.Label.ToLowerInvariant()}");
        if (ImGui.IsWindowAppearing())
        {
            ImGui.SetKeyboardFocusHere(0);
        }

        ImGui.SetNextItemWidth(Gui.Scaled(420));
        string filter = picker.Filter;
        if (Gui.InputText("##filter", ref filter))
        {
            picker.Filter = filter;
        }

        IReadOnlyList<CatalogEntry> results = picker.Results;
        if (picker.Loading)
        {
            Ui.Text("Listing the assets...");
        }
        else if (results.Count == 0)
        {
            Ui.Text(picker.Filter.Length == 0 ? $"The game has no {picker.Label.ToLowerInvariant()} files." : "Nothing matches.");
        }
        else
        {
            Ui.Text(picker.Truncated ? $"{Plural.Of(results.Count, "file")} (the list is cut short: the project has too many)" : Plural.Of(results.Count, "file"));
        }

        if (Gui.BeginChild("##list", Gui.Scaled(420, 260)))
        {
            ImGuiListClipper* clipper = ImGui.ImGuiListClipperImGuiListClipper();
            ImGui.ImGuiListClipperBegin(clipper, results.Count, -1f);
            while (ImGui.ImGuiListClipperStep(clipper))
            {
                for (int i = clipper->DisplayStart; i < clipper->DisplayEnd; i++)
                {
                    CatalogEntry entry = results[i];
                    string folder = VfsFolder(entry.Path);
                    if (Gui.Selectable($"{entry.Name}   {folder}##{i}", false))
                    {
                        picked = entry.Path;
                    }

                    Gui.Tooltip(entry.Path);
                }
            }

            ImGui.ImGuiListClipperEnd(clipper);
            ImGui.ImGuiListClipperDestroy(clipper);
        }

        Gui.EndChild();
        if (picked is not null)
        {
            Gui.ClosePopup();
        }

        Gui.EndPopup();
        return picked;
    }

    private static string VfsFolder(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : "";
    }

    /// <inheritdoc />
    public bool TextInput(string label, ref string value, bool multiline)
    {
        // The buffer is sized to the text and a margin to type in: the inspector keeps what it shows under a size it can edit (see ObjectInspector.MaxEditableText).
        int bytes = System.Text.Encoding.UTF8.GetByteCount(value);
        int capacity = Math.Max(512, (bytes * 2) + 1024);
        byte[] buffer = new byte[capacity];
        System.Text.Encoding.UTF8.GetBytes(value, 0, value.Length, buffer, 0);
        bool changed;
        fixed (byte* text = Utf8.ToZeroTerminated(Gui.Field(label)))
        fixed (byte* data = buffer)
        {
            changed = multiline
                ? ImGui.InputTextMultiline(text, data, (nuint)capacity, new ImVec2 { X = 0, Y = ImGui.GetTextLineHeight() * 6 }, ImGuiInputTextFlags.None, null, null)
                : ImGui.InputText(text, data, (nuint)capacity, ImGuiInputTextFlags.None, null, null);
        }

        if (changed)
        {
            int length = Array.IndexOf(buffer, (byte)0);
            value = System.Text.Encoding.UTF8.GetString(buffer, 0, length < 0 ? capacity : length);
        }

        Remember(false);
        return changed;
    }

    /// <inheritdoc />
    public bool Button(string label, IconId? icon = null)
    {
        // After SameLine, a button that would end past the window's edge goes to the next line instead.
        float width = icon is { } shown ? IconUi.ButtonWidth(Icons, shown, label) : IconUi.TextWidth(IconUi.Visible(label)) + (ImGui.GetStyle()->FramePadding.X * 2f);
        if (_sameLine && width > Gui.Available.X)
        {
            ImGui.NewLine();
        }

        _sameLine = false;
        bool pressed = icon is { } pictured ? IconUi.SmallButton(Icons, pictured, label) : Gui.SmallButton(label);
        Remember(false);
        return pressed;
    }

    /// <inheritdoc />
    public void SameLine()
    {
        Gui.SameLine();
        _sameLine = true;
    }

    /// <inheritdoc />
    public void ErrorText(string text) => Ui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.3f, 1f), text);

    /// <inheritdoc />
    public bool ContextMenuItem(string label)
    {
        if (!Gui.BeginContextMenu("context"))
        {
            return false;
        }

        bool chosen = IconUi.MenuItem(Icons, IconId.Undo, label);
        Gui.EndPopup();
        return chosen;
    }

    /// <inheritdoc />
    public void BeginOverridden(bool overridden)
    {
        if (!overridden)
        {
            return;
        }

        System.Numerics.Vector2 cursor = Gui.CursorScreen;
        float height = ImGui.GetFrameHeight();
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(new System.Numerics.Vector2(cursor.X - Gui.Scaled(4f), cursor.Y)), Gui.V(new System.Numerics.Vector2(cursor.X - Gui.Scaled(1f), cursor.Y + height)), 0xFFFFC278, 0f, ImDrawFlags.None);
        ImGui.PushStyleColorVec4(ImGuiCol.Text, new ImVec4 { X = 0.47f, Y = 0.76f, Z = 1f, W = 1f });
    }

    /// <inheritdoc />
    public void EndOverridden(bool overridden)
    {
        if (overridden)
        {
            ImGui.PopStyleColor(1);
        }
    }

    /// <inheritdoc />
    public bool BeginFieldContextMenu() => Gui.BeginContextMenu("context");

    /// <inheritdoc />
    public bool ContextMenuOption(string label, bool enabled = true) => IconUi.MenuItem(Icons, IconId.Undo, label, null, enabled);

    /// <inheritdoc />
    public void EndFieldContextMenu() => Gui.EndPopup();

    private static void Mixed(bool mixed)
    {
        if (mixed)
        {
            ImGui.PushItemFlag(ImGuiItemFlags.MixedValue, true);
        }
    }

    private static void Unmixed(bool mixed)
    {
        if (mixed)
        {
            ImGui.PopItemFlag();
        }
    }

    /// <summary>Takes the state of the item just drawn: held, or let go of after a change. A colour picker counts as held while any item is.</summary>
    private void Remember(bool anyItem)
    {
        _active = ImGui.IsItemActive() || (anyItem && ImGui.IsAnyItemActive());
        _deactivated = ImGui.IsItemDeactivatedAfterEdit();
    }
}
