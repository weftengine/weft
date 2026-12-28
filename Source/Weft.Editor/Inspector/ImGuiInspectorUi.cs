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
    public void Text(string text)
    {
        // A long note wraps at the edge of the panel instead of running out of it.
        ImGui.PushTextWrapPos(0f);
        Ui.Text(text);
        ImGui.PopTextWrapPos();
    }

    /// <inheritdoc />
    public void Row(string label, string value)
    {
        _ = Gui.BeginField(label);
        ImGui.AlignTextToFramePadding();
        Text(value);
    }

    /// <inheritdoc />
    public void Tooltip(string text) => Gui.Tooltip(text);

    /// <inheritdoc />
    public bool Drag(string label, Span<double> values, double speed, double min, double max, string format, bool mixed)
    {
        bool changed = EditorUi.NumberFields(label, values, speed, min, max, format, mixed, out bool active, out bool deactivated);
        _active = active;
        _deactivated = deactivated;
        return changed;
    }

    /// <inheritdoc />
    public bool Toggle(string label, ref bool value, bool mixed)
    {
        bool changed = Gui.FieldCheckbox(label, ref value, mixed);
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
    public bool BeginNode(string id, string text) => Gui.TreeNode($"{text}###{id}", ImGuiTreeNodeFlags.None);

    /// <inheritdoc />
    public bool BeginNode(string id, string text, bool defaultOpen) => Gui.TreeNode($"{text}###{id}", defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);

    /// <inheritdoc />
    public void Progress(float fraction, string text) => Ui.ProgressBar(Math.Clamp(fraction, 0f, 1f), new System.Numerics.Vector2(-1f, 0f), text);

    /// <inheritdoc />
    public bool ShiftHeld => Gui.Shift;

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
        float width = ReferenceWidth(label, id != 0);
        _ = ReferenceButton(IconId.EntityEmpty, text, id == 0 && !mixed, false, width);
        if (Gui.BeginDropTarget())
        {
            if (Gui.AcceptId("ENTITY") is { } dropped)
            {
                id = dropped;
                changed = true;
            }

            Gui.EndDropTarget();
        }

        if (ClearButton(id != 0))
        {
            id = 0;
            changed = true;
        }

        Gui.PopId();
        return changed;
    }

    /// <inheritdoc />
    public AssetFieldResult AssetReference(string label, in AssetFieldView view, AssetPicker picker)
    {
        Gui.PushId(label);
        AssetFieldResult result = default;
        float width = ReferenceWidth(label, !view.Empty);
        IconId icon = view.FilePath is { } file ? IconCatalog.ForPath(file) : view.Broken ? IconId.Warning : IconId.Document;
        bool open = ReferenceButton(icon, view.ShownText, view.Empty || view.Mixed, view.Broken, width);
        if (view.Detail is { } detail)
        {
            Gui.Tooltip(detail);
        }

        if (open)
        {
            picker.Open();
            Gui.OpenMenu("pick");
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

        if (DrawPicker(picker) is { } picked)
        {
            result = new AssetFieldResult(AssetFieldAction.Pick, picked);
        }

        if (ClearButton(!view.Empty))
        {
            result = new AssetFieldResult(AssetFieldAction.Clear);
        }

        if (view.Problem is { } problem)
        {
            Ui.TextColored(EditorTheme.Error.ToVector4(), problem);
        }

        Gui.PopId();
        Remember(false);
        return result;
    }

    private string _nameFilter = "";

    /// <inheritdoc/>
    public AssetFieldResult NameReference(string label, in AssetFieldView view, string title, IReadOnlyList<ListedName> names)
    {
        Gui.PushId(label);
        AssetFieldResult result = default;
        bool open = ReferenceButton(view.Broken ? IconId.Warning : IconId.Transform, view.ShownText, view.Empty || view.Mixed, view.Broken, ReferenceWidth(label, !view.Empty));
        if (view.Detail is { } detail)
        {
            Gui.Tooltip(detail);
        }

        if (open)
        {
            _nameFilter = "";
            Gui.OpenMenu("pick");
        }

        if (DrawNames(title, names) is { } picked)
        {
            result = new AssetFieldResult(AssetFieldAction.Pick, picked);
        }

        if (ClearButton(!view.Empty))
        {
            result = new AssetFieldResult(AssetFieldAction.Clear);
        }

        if (view.Problem is { } problem)
        {
            Ui.TextColored(EditorTheme.Error.ToVector4(), problem);
        }

        Gui.PopId();
        Remember(false);
        return result;
    }

    private string? DrawNames(string title, IReadOnlyList<ListedName> names)
    {
        if (!Gui.BeginPopup("pick"))
        {
            return null;
        }

        string? picked = null;
        Ui.Text(title);
        ImGui.SetNextItemWidth(Gui.Scaled(320));
        Gui.SearchField("##filter", ref _nameFilter);
        if (Gui.BeginChild("##list", Gui.Scaled(320, 320)))
        {
            bool any = false;
            for (int i = 0; i < names.Count; i++)
            {
                ListedName row = names[i];
                if (_nameFilter.Length > 0 && !row.Name.Contains(_nameFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                any = true;
                float indent = _nameFilter.Length > 0 ? 0f : row.Depth * ImGui.GetFontSize() * 0.75f;
                if (indent > 0f)
                {
                    ImGui.Indent(indent);
                }

                if (Gui.Selectable($"{row.Name}##{i}", false))
                {
                    picked = row.Name;
                }

                if (row.Note is { } note)
                {
                    Gui.SameLine();
                    Ui.TextColored(EditorTheme.TextMutedColor.ToVector4(), note);
                }

                if (indent > 0f)
                {
                    ImGui.Unindent(indent);
                }
            }

            if (!any)
            {
                Ui.Text(names.Count == 0 ? "There is none." : "Nothing matches.");
            }
        }

        Gui.EndChild();
        if (picked is not null)
        {
            Gui.ClosePopup();
        }

        Gui.EndPopup();
        return picked;
    }

    // The label in its column, then the room for the field: all but the width of the small x that clears it (the room is kept when there is nothing to clear, so the fields of a form end at the same place).
    // An empty field takes the whole row; one that holds something leaves room for the cross.
    private float ReferenceWidth(string label, bool cross) => Math.Max(ImGui.GetFontSize() * 3f, Gui.BeginField(label) - (cross ? EditorUi.ToolButtonWidth(Icons, IconId.Close, null) : 0f));

    /// <summary>
    /// The face of a reference field: a box as high as a field and <paramref name="width"/> wide with the picture of what it holds and its name (cut with an ellipsis, grey when <paramref name="empty"/>, red when
    /// <paramref name="broken"/>). True when it was clicked.
    /// </summary>
    private bool ReferenceButton(IconId icon, string text, bool empty, bool broken, float width)
    {
        ImGuiStyle* style = ImGui.GetStyle();
        float points = IconUi.TextPoints;
        bool pictured = !empty && IconUi.Pick(Icons, icon, points).IsAvailable;
        float lead = pictured ? points + style->ItemInnerSpacing.X : 0f;
        float room = Math.Max(1f, width - (style->FramePadding.X * 2f) - lead);
        string fitted = IconUi.TextWidth(text) > room ? Assets.LabelLayout.Wrap(text, room, 1, IconUi.TextWidth)[0] : text;
        System.Numerics.Vector2 at = Gui.CursorScreen;
        ImGui.PushStyleVarVec2(ImGuiStyleVar.ButtonTextAlign, new ImVec2 { X = 0f, Y = 0.5f });
        ImGui.PushStyleColorVec4(ImGuiCol.Button, style->Colors[(int)ImGuiCol.FrameBg]);
        ImGui.PushStyleColorVec4(ImGuiCol.ButtonHovered, style->Colors[(int)ImGuiCol.FrameBgHovered]);
        ImGui.PushStyleColorVec4(ImGuiCol.ButtonActive, style->Colors[(int)ImGuiCol.FrameBgActive]);
        ImGui.PushStyleColorVec4(ImGuiCol.Text, broken ? EditorTheme.Error.ToImVec4() : empty ? EditorTheme.TextMutedVec : style->Colors[(int)ImGuiCol.Text]);
        bool pressed = Gui.Button((pictured ? IconUi.Gap(points) : "") + fitted + "###ref", new System.Numerics.Vector2(width, 0));
        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(1);
        if (pictured)
        {
            IconPicture picture = IconUi.Pick(Icons, icon, points);
            System.Numerics.Vector2 size = Gui.N(ImGui.GetItemRectSize());
            IconUi.Draw(ImGui.GetWindowDrawList(), picture, new System.Numerics.Vector2(at.X + style->FramePadding.X, at.Y + ((size.Y - points) * 0.5f)), points, IconUi.TintOf(icon));
        }

        return pressed;
    }

    /// <summary>The small x after a reference field, shown only when there is something to clear (<paramref name="shown"/>). True when it was pressed.</summary>
    private bool ClearButton(bool shown)
    {
        if (!shown)
        {
            return false;
        }

        Gui.SameLine(0f);
        bool pressed = EditorUi.ToolButton(Icons, IconId.Close, "clear", "Clear", tint: EditorTheme.TextMuted);
        return pressed;
    }

    /// <summary>The popup <c>pick</c> of an asset field, when it is open: a filter box and the files that match, drawn through a clipper so that only the rows on the screen cost anything. Returns the path chosen this frame.</summary>
    internal static string? DrawPicker(AssetPicker picker)
    {
        if (!Gui.BeginPopup("pick"))
        {
            return null;
        }

        string? picked = null;
        Ui.Text($"Pick {Plural.A(picker.Label.ToLowerInvariant())}");
        ImGui.SetNextItemWidth(Gui.Scaled(420));
        string filter = picker.Filter;
        if (Gui.SearchField("##filter", ref filter))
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
            Ui.Text(picker.Filter.Length == 0 ? $"The game has no {picker.Label.ToLowerInvariant()}{(picker.Noun == "file" ? " files" : "s")}." : "Nothing matches.");
        }
        else
        {
            Ui.Text(picker.Truncated ? $"{Plural.Of(results.Count, picker.Noun)} (the list is cut short: the project has too many)" : Plural.Of(results.Count, picker.Noun));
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
        path = Weft.Content.Assets.AssetPart.FileOf(path);
        int slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : "";
    }

    /// <inheritdoc />
    public bool TextInput(string label, ref string value, bool multiline, string hint = "")
    {
        // The buffer is sized to the text and a margin to type in: the inspector keeps what it shows under a size it can edit (see ObjectInspector.MaxEditableText).
        int bytes = System.Text.Encoding.UTF8.GetByteCount(value);
        int capacity = Math.Max(512, (bytes * 2) + 1024);
        byte[] buffer = new byte[capacity];
        System.Text.Encoding.UTF8.GetBytes(value, 0, value.Length, buffer, 0);
        bool changed;
        fixed (byte* text = Utf8.ToZeroTerminated(Gui.Field(label)))
        fixed (byte* shownHint = Utf8.ToZeroTerminated(hint))
        fixed (byte* data = buffer)
        {
            changed = multiline
                ? ImGui.InputTextMultiline(text, data, (nuint)capacity, new ImVec2 { X = 0, Y = ImGui.GetTextLineHeight() * 6 }, ImGuiInputTextFlags.None, null, null)
                : ImGui.InputTextWithHint(text, shownHint, data, (nuint)capacity, ImGuiInputTextFlags.None, null, null);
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
        bool pressed = icon is { } pictured ? IconUi.Button(Icons, pictured, label) : Gui.Button(label);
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
    public void ErrorText(string text)
    {
        ImGui.PushTextWrapPos(0f);
        Ui.TextColored(EditorTheme.Error.ToVector4(), text);
        ImGui.PopTextWrapPos();
    }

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
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(new System.Numerics.Vector2(cursor.X - Gui.Scaled(4f), cursor.Y)), Gui.V(new System.Numerics.Vector2(cursor.X - Gui.Scaled(1f), cursor.Y + height)), EditorTheme.PrefabText.ToAbgr(), 0f, ImDrawFlags.None);
        ImGui.PushStyleColorVec4(ImGuiCol.Text, EditorTheme.PrefabText.ToImVec4());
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
    public void BeginResettable(bool changed) => Gui.OfferReset(changed ? Icons : null, changed);

    /// <inheritdoc />
    public bool EndResettable() => Gui.TakeReset();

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
