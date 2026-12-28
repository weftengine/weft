using System;
using Weft.Editor.Themes;
using Weft.Native.CImGui;

namespace Weft.Editor;

/// <summary>
/// The look of the editor: the geometry and spacing of Dear ImGui, and the colours of the current <see cref="ThemePalette"/> (a <see cref="ThemePreset"/> and an accent colour, both kept in the preferences). The palette can
/// change while the editor runs: <see cref="Sync"/> sets Dear ImGui's style colours again, and everything the panels draw themselves reads its colour from here each frame, so nothing needs a restart.
/// <para>
/// The colours that mean something (errors, warnings, the three axes) stay recognisable in every theme and are tuned for contrast; the viewport's overlays are drawn over the 3D scene and keep their own dark chips in every
/// theme (see <c>Docs/manual/editor/appearance.md</c>).
/// </para>
/// </summary>
public static unsafe class EditorTheme
{
    private static ThemePalette s_palette = ThemePreset.Dark.Build(ThemePreset.DefaultAccent);
    private static string? s_appliedTheme;
    private static string? s_appliedAccent;

    /// <summary>The Play button while the game plays.</summary>
    public static readonly ImVec4 PlayingGreen = Rgba(0x2F, 0x9E, 0x5E, 1.00f);

    /// <summary>The Pause button while the game is paused.</summary>
    public static readonly ImVec4 PausedAmber = Rgba(0xD9, 0x95, 0x2B, 1.00f);

    /// <summary>The Stop button highlight when stopping a running session.</summary>
    public static readonly ImVec4 StopRed = Rgba(0xC9, 0x44, 0x44, 1.00f);

    /// <summary>The palette in use.</summary>
    public static ThemePalette Palette => s_palette;

    /// <summary>Counts the palettes that were in use: each window of the editor has a style of its own, which takes the colors of a new one (<see cref="ApplyColors"/>) when it is drawn next.</summary>
    public static int Version { get; private set; }

    /// <summary>Makes <paramref name="palette"/> the palette in use. Only the data changes: <see cref="ApplyColors"/> (or <see cref="Sync"/>) carries it into Dear ImGui's style.</summary>
    public static void Select(ThemePalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        s_palette = palette;
        Version++;
    }

    /// <summary>
    /// Makes the theme and accent of the preferences the ones in use, and gives Dear ImGui's style its colours, when they differ from the ones applied last. Call it every frame: a frame in which nothing changed costs two comparisons.
    /// </summary>
    public static void Sync(EditorPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        string theme = preferences.Theme;
        string accent = preferences.AccentHex;
        if (theme == s_appliedTheme && accent == s_appliedAccent)
        {
            return;
        }

        s_appliedTheme = theme;
        s_appliedAccent = accent;
        Select(preferences.BuildPalette());
        ApplyColors();
    }

    // ---- The accent family --------------------------------------------------------------------------------------------------------

    /// <summary>Primary accent colour for active toggles, selection highlights, and focused tab overlines.</summary>
    public static ImVec4 Accent => V(ThemeSlot.Accent);

    /// <summary>Hover state of <see cref="Accent"/>.</summary>
    public static ImVec4 AccentHovered => V(ThemeSlot.AccentHovered);

    /// <summary>Pressed state of <see cref="Accent"/>.</summary>
    public static ImVec4 AccentActive => V(ThemeSlot.AccentActive);

    /// <summary>The accent as <c>0xAABBGGRR</c>, for draw lists and the node editor.</summary>
    public static uint AccentPacked => U(ThemeSlot.Accent);

    /// <summary>Foreground colour drawn on top of <see cref="Accent"/>, as <c>0xAABBGGRR</c>.</summary>
    public static uint OnAccentPacked => U(ThemeSlot.OnAccent);

    // ---- Studio chrome (toolbar, status bar, cards, switches, pills, axis caps) ----------------------------------------------------

    /// <summary>Background of the dedicated main editor toolbar.</summary>
    public static ImVec4 ToolbarBg => V(ThemeSlot.ToolbarBg);

    /// <summary>Background of the bottom status bar.</summary>
    public static ImVec4 StatusBarBg => V(ThemeSlot.StatusBarBg);

    /// <summary>Subtle alternating row tint for lists and trees.</summary>
    public static uint RowAlt => U(ThemeSlot.RowAlt);

    /// <summary>X axis cap colour for vector inputs.</summary>
    public static uint AxisX => U(ThemeSlot.AxisX);

    /// <summary>Y axis cap colour for vector inputs.</summary>
    public static uint AxisY => U(ThemeSlot.AxisY);

    /// <summary>Z axis cap colour for vector inputs.</summary>
    public static uint AxisZ => U(ThemeSlot.AxisZ);

    /// <summary>W axis cap colour for 4-component vector inputs.</summary>
    public static uint AxisW => U(ThemeSlot.AxisW);

    // ---- Rows: the selected, hovered and pressed states of a row (a tree node, a list entry) ----------------------------------------
    // One accent family: a hovered row is a light wash, a selected row is the accent, and a selected row under the pointer is a brighter accent, so that the selection is never lost to the hover.

    /// <summary>A selected row: the accent, see through, so that the text on it stays readable.</summary>
    public static ImVec4 RowSelected => V(ThemeSlot.RowSelected);

    /// <summary>A selected row under the pointer.</summary>
    public static ImVec4 RowSelectedHovered => V(ThemeSlot.RowSelectedHovered);

    /// <summary>A selected row while the button is held on it.</summary>
    public static ImVec4 RowSelectedActive => V(ThemeSlot.RowSelectedActive);

    /// <summary>A row under the pointer that is not selected.</summary>
    public static ImVec4 RowHovered => V(ThemeSlot.RowHovered);

    /// <summary>A row that is not selected, while the button is held on it.</summary>
    public static ImVec4 RowActive => V(ThemeSlot.RowActive);

    /// <summary>The header of a component in the inspector (a framed node): a neutral bar, not the accent of a selection.</summary>
    public static ImVec4 PanelHeader => V(ThemeSlot.PanelHeader);

    /// <summary>The header of a component under the pointer.</summary>
    public static ImVec4 PanelHeaderHovered => V(ThemeSlot.PanelHeaderHovered);

    /// <summary>The header of a component while the button is held on it.</summary>
    public static ImVec4 PanelHeaderActive => V(ThemeSlot.PanelHeaderActive);

    /// <summary>
    /// Sets the colours of the next row (a tree node, a selectable) for its state: <paramref name="selected"/> or not. Pushes three colours; <see cref="PopRow"/> takes them off, after the row has been drawn.
    /// </summary>
    public static void PushRow(bool selected)
    {
        ImGui.PushStyleColorVec4(ImGuiCol.Header, selected ? RowSelected : RowHovered);
        ImGui.PushStyleColorVec4(ImGuiCol.HeaderHovered, selected ? RowSelectedHovered : RowHovered);
        ImGui.PushStyleColorVec4(ImGuiCol.HeaderActive, selected ? RowSelectedActive : RowActive);
    }

    /// <summary>Takes off what <see cref="PushRow"/> pushed.</summary>
    public static void PopRow() => ImGui.PopStyleColor(3);

    /// <summary>Gives the framed headers of the inspector their neutral bars (the global header colours are the accent of a selection). Pushes three colours; <see cref="PopRow"/> takes them off.</summary>
    public static void PushPanelHeader()
    {
        ImGui.PushStyleColorVec4(ImGuiCol.Header, PanelHeader);
        ImGui.PushStyleColorVec4(ImGuiCol.HeaderHovered, PanelHeaderHovered);
        ImGui.PushStyleColorVec4(ImGuiCol.HeaderActive, PanelHeaderActive);
    }

    /// <summary>Fills the next button with the accent (a toggle that is on): the button, its hover and press, and a text that reads on it. Pushes four colours; <see cref="PopAccentButton"/> takes them off.</summary>
    public static void PushAccentButton()
    {
        ImGui.PushStyleColorVec4(ImGuiCol.Button, Accent);
        ImGui.PushStyleColorVec4(ImGuiCol.ButtonHovered, AccentHovered);
        ImGui.PushStyleColorVec4(ImGuiCol.ButtonActive, AccentActive);
        ImGui.PushStyleColorVec4(ImGuiCol.Text, V(ThemeSlot.OnAccent));
    }

    /// <summary>Takes off what <see cref="PushAccentButton"/> pushed.</summary>
    public static void PopAccentButton() => ImGui.PopStyleColor(4);

    // ---- The asset browser ----------------------------------------------------------------------------------------------------------
    // Colours for what the panel draws itself with a draw list (so as 0xAABBGGRR, what the draw list takes).

    /// <summary>A tile of the asset grid: a card a little apart from the panel behind it.</summary>
    public static uint TileCard => U(ThemeSlot.TileCard);

    /// <summary>A tile under the pointer.</summary>
    public static uint TileCardHovered => U(ThemeSlot.TileCardHovered);

    /// <summary>The border of a tile.</summary>
    public static uint TileBorder => U(ThemeSlot.TileBorder);

    /// <summary>The border of a tile under the pointer.</summary>
    public static uint TileBorderHovered => U(ThemeSlot.TileBorderHovered);

    /// <summary>The wash over a selected tile or row: the accent, see through.</summary>
    public static uint TileSelectedFill => U(ThemeSlot.TileSelectedFill);

    /// <summary>The border of a selected tile.</summary>
    public static uint TileSelectedBorder => U(ThemeSlot.Accent);

    /// <summary>The line that shows where a dragged entity would go between two rows of the hierarchy, and the outline of the row it would become a child of.</summary>
    public static uint DropMark => U(ThemeSlot.Accent);

    /// <summary>The fill of the row a dragged entity would become a child of.</summary>
    public static uint DropFill => U(ThemeSlot.DropFill);

    /// <summary>The ground a picture of a file is drawn on, in the tile.</summary>
    public static uint TileWell => U(ThemeSlot.TileWell);

    /// <summary>The text of a tile's type label and of the quiet parts of a row (the path separators, the dimmed path).</summary>
    public static uint TextMuted => U(ThemeSlot.TextMuted);

    /// <summary>The same as an <see cref="ImVec4"/>, for the widgets that take one.</summary>
    public static ImVec4 TextMutedVec => V(ThemeSlot.TextMuted);

    /// <summary>The same as a <see cref="ThemeColor"/>, for <c>Ui.TextColored</c> (<see cref="ThemeColor.ToVector4"/>).</summary>
    public static ThemeColor TextMutedColor => C(ThemeSlot.TextMuted);

    /// <summary>The row of the current folder in the folder tree (the accent, see through): clearly visible against the panel.</summary>
    public static ImVec4 TreeSelected => RowSelected;

    /// <summary>The row of the folder tree under the pointer.</summary>
    public static ImVec4 TreeHovered => RowHovered;

    /// <summary>The ground of a file's name while it is being typed on its tile.</summary>
    public static uint RenameField => U(ThemeSlot.RenameField);

    /// <summary>The dot of a file that is imported and up to date.</summary>
    public static uint StatusImported => U(ThemeSlot.StatusImported);

    /// <summary>The dot of a file that changed since it was imported.</summary>
    public static uint StatusChanged => U(ThemeSlot.StatusChanged);

    /// <summary>The dot of a file that has not been imported.</summary>
    public static uint StatusNotImported => U(ThemeSlot.StatusNotImported);

    /// <summary>The page drawn for a file that has no picture: its body.</summary>
    public static uint DocFill => U(ThemeSlot.DocFill);

    /// <summary>The page drawn for a file that has no picture: its folded corner.</summary>
    public static uint DocFold => U(ThemeSlot.DocFold);

    /// <summary>The text on that page (the file's extension).</summary>
    public static uint DocText => U(ThemeSlot.DocText);

    /// <summary>The outline of that page, and of a picture that is shown in a tile.</summary>
    public static uint DocOutline => U(ThemeSlot.DocOutline);

    /// <summary>The plus or minus of a row that can be expanded.</summary>
    public static uint DocMarker => U(ThemeSlot.DocMarker);

    // ---- What the editor says ----------------------------------------------------------------------------------------------------

    /// <summary>The colour of ordinary text.</summary>
    public static ThemeColor Text => C(ThemeSlot.Text);

    /// <summary>The text of an error: a problem, a log line, a missing prefab.</summary>
    public static ThemeColor Error => C(ThemeSlot.Error);

    /// <summary>A softer red, for the explanation under an error in a dialog.</summary>
    public static ThemeColor ErrorSoft => C(ThemeSlot.ErrorSoft);

    /// <summary>The text of a warning.</summary>
    public static ThemeColor Warning => C(ThemeSlot.Warning);

    /// <summary>The colour of what went well (a graph that compiles).</summary>
    public static ThemeColor Good => C(ThemeSlot.Good);

    /// <summary>The text that names a prefab and the marker beside the properties that come from one.</summary>
    public static ThemeColor PrefabText => C(ThemeSlot.PrefabText);

    /// <summary>The text of a member of a prefab instance.</summary>
    public static ThemeColor PrefabMember => C(ThemeSlot.PrefabMember);

    /// <summary>The bar over the hierarchy and the inspector that says a prefab is being edited.</summary>
    public static ThemeColor PrefabBar => C(ThemeSlot.PrefabBar);

    /// <summary>The ground that pictures, previews and waveforms are shown on.</summary>
    public static uint PreviewWell => U(ThemeSlot.PreviewWell);

    /// <summary>The darker squares of the checkerboard behind a picture with transparency.</summary>
    public static uint CheckerDark => U(ThemeSlot.CheckerDark);

    /// <summary>The lighter squares of that checkerboard.</summary>
    public static uint CheckerLight => U(ThemeSlot.CheckerLight);

    /// <summary>The waveform of a sound.</summary>
    public static uint WaveLine => U(ThemeSlot.WaveLine);

    /// <summary>The part of the waveform that a sound's loop or selection covers.</summary>
    public static uint WaveSelection => U(ThemeSlot.WaveSelection);

    /// <summary>The line through the middle of the waveform.</summary>
    public static uint WaveMid => U(ThemeSlot.WaveMid);

    /// <summary>The colour the window is cleared with, behind the docked panels.</summary>
    public static System.Numerics.Vector4 ClearColor => C(ThemeSlot.ClearColor).ToVector4();

    // ---- Applying the palette ----------------------------------------------------------------------------------------------------

    /// <summary>Applies the editor's geometry and spacing, and the colours of the palette in use, to the active Dear ImGui context. Done once at the start; <see cref="Sync"/> keeps the colours up to date after that.</summary>
    public static void Apply()
    {
        ImGuiStyle* style = ImGui.GetStyle();

        // Square and dense, like the desktop tools an editor stands beside: panels meet in a dark line, and only what can be pressed or typed in is a little rounded.
        style->WindowRounding = 0f;
        style->ChildRounding = 0f;
        style->TabRounding = 0f;
        style->FrameRounding = 2f;
        style->PopupRounding = 2f;
        style->ScrollbarRounding = 2f;
        style->GrabRounding = 2f;

        style->WindowBorderSize = 1f;
        style->ChildBorderSize = 1f;
        style->PopupBorderSize = 1f;
        style->FrameBorderSize = 1f;
        style->TabBorderSize = 0f;
        style->TabBarBorderSize = 0f;
        style->TabBarOverlineSize = 2f;
        style->DockingSeparatorSize = 3f;

        style->WindowPadding = new ImVec2 { X = 6f, Y = 6f };
        style->FramePadding = new ImVec2 { X = 6f, Y = 3f };
        style->CellPadding = new ImVec2 { X = 4f, Y = 2f };
        style->ItemSpacing = new ImVec2 { X = 6f, Y = 4f };
        style->ItemInnerSpacing = new ImVec2 { X = 4f, Y = 4f };
        style->IndentSpacing = 14f;
        style->ScrollbarSize = 12f;
        style->ScrollbarPadding = 2f;
        style->GrabMinSize = 10f;

        style->WindowMenuButtonPosition = ImGuiDir.None;
        style->DockingNodeHasCloseButton = false; // the tab has one
        style->SeparatorTextBorderSize = 1f;
        style->SeparatorTextPadding = new ImVec2 { X = 0f, Y = 3f };

        ApplyColors();
    }

    /// <summary>Gives Dear ImGui's style the colours of the palette in use (not the geometry: that is done once, and the interface scale is a font scale).</summary>
    public static void ApplyColors()
    {
        ImGuiStyle* style = ImGui.GetStyle();
        ref var colors = ref style->Colors;
        ThemePalette p = s_palette;

        Set(ref colors, ImGuiCol.Text, p, ThemeSlot.Text);
        Set(ref colors, ImGuiCol.TextDisabled, p, ThemeSlot.TextDisabled);
        Set(ref colors, ImGuiCol.TextSelectedBg, p, ThemeSlot.TextSelectedBg);

        Set(ref colors, ImGuiCol.WindowBg, p, ThemeSlot.WindowBg);
        Set(ref colors, ImGuiCol.ChildBg, p, ThemeSlot.ChildBg);
        Set(ref colors, ImGuiCol.PopupBg, p, ThemeSlot.PopupBg);

        Set(ref colors, ImGuiCol.Border, p, ThemeSlot.Border);
        colors[(int)ImGuiCol.BorderShadow] = Rgba(0x00, 0x00, 0x00, 0.00f);

        Set(ref colors, ImGuiCol.FrameBg, p, ThemeSlot.FrameBg);
        Set(ref colors, ImGuiCol.FrameBgHovered, p, ThemeSlot.FrameBgHovered);
        Set(ref colors, ImGuiCol.FrameBgActive, p, ThemeSlot.FrameBgActive);

        Set(ref colors, ImGuiCol.TitleBg, p, ThemeSlot.TitleBg);
        Set(ref colors, ImGuiCol.TitleBgActive, p, ThemeSlot.TitleBgActive);
        Set(ref colors, ImGuiCol.TitleBgCollapsed, p, ThemeSlot.TitleBgCollapsed);
        Set(ref colors, ImGuiCol.MenuBarBg, p, ThemeSlot.MenuBarBg);

        Set(ref colors, ImGuiCol.ScrollbarBg, p, ThemeSlot.ScrollbarBg);
        Set(ref colors, ImGuiCol.ScrollbarGrab, p, ThemeSlot.ScrollbarGrab);
        Set(ref colors, ImGuiCol.ScrollbarGrabHovered, p, ThemeSlot.ScrollbarGrabHovered);
        Set(ref colors, ImGuiCol.ScrollbarGrabActive, p, ThemeSlot.ScrollbarGrabActive);

        Set(ref colors, ImGuiCol.CheckMark, p, ThemeSlot.OnAccent);
        Set(ref colors, ImGuiCol.CheckboxSelectedBg, p, ThemeSlot.CheckboxSelectedBg);
        Set(ref colors, ImGuiCol.SliderGrab, p, ThemeSlot.ScrollbarGrabHovered);
        Set(ref colors, ImGuiCol.SliderGrabActive, p, ThemeSlot.Accent);

        Set(ref colors, ImGuiCol.Button, p, ThemeSlot.Button);
        Set(ref colors, ImGuiCol.ButtonHovered, p, ThemeSlot.ButtonHovered);
        Set(ref colors, ImGuiCol.ButtonActive, p, ThemeSlot.ButtonActive);

        // Header is what a selected row, a selected list entry and a hovered menu item are drawn with.
        Set(ref colors, ImGuiCol.Header, p, ThemeSlot.RowSelected);
        Set(ref colors, ImGuiCol.HeaderHovered, p, ThemeSlot.HeaderHovered);
        Set(ref colors, ImGuiCol.HeaderActive, p, ThemeSlot.RowSelectedActive);

        Set(ref colors, ImGuiCol.Separator, p, ThemeSlot.Separator);
        Set(ref colors, ImGuiCol.SeparatorHovered, p, ThemeSlot.Accent);
        Set(ref colors, ImGuiCol.SeparatorActive, p, ThemeSlot.AccentHovered);

        Set(ref colors, ImGuiCol.ResizeGrip, p, ThemeSlot.ResizeGrip);
        Set(ref colors, ImGuiCol.ResizeGripHovered, p, ThemeSlot.Accent);
        Set(ref colors, ImGuiCol.ResizeGripActive, p, ThemeSlot.AccentActive);

        Set(ref colors, ImGuiCol.InputTextCursor, p, ThemeSlot.Text);

        Set(ref colors, ImGuiCol.Tab, p, ThemeSlot.Tab);
        Set(ref colors, ImGuiCol.TabHovered, p, ThemeSlot.TabHovered);
        Set(ref colors, ImGuiCol.TabSelected, p, ThemeSlot.TabSelected);
        Set(ref colors, ImGuiCol.TabSelectedOverline, p, ThemeSlot.Accent);
        Set(ref colors, ImGuiCol.TabDimmed, p, ThemeSlot.TabDimmed);
        Set(ref colors, ImGuiCol.TabDimmedSelected, p, ThemeSlot.TabDimmedSelected);
        Set(ref colors, ImGuiCol.TabDimmedSelectedOverline, p, ThemeSlot.TabDimmedSelectedOverline);

        Set(ref colors, ImGuiCol.DockingPreview, p, ThemeSlot.DockingPreview);
        Set(ref colors, ImGuiCol.DockingEmptyBg, p, ThemeSlot.DockingEmptyBg);

        Set(ref colors, ImGuiCol.PlotLines, p, ThemeSlot.PlotLines);
        Set(ref colors, ImGuiCol.PlotLinesHovered, p, ThemeSlot.PlotLinesHovered);
        Set(ref colors, ImGuiCol.PlotHistogram, p, ThemeSlot.Accent);
        Set(ref colors, ImGuiCol.PlotHistogramHovered, p, ThemeSlot.AccentHovered);

        Set(ref colors, ImGuiCol.TableHeaderBg, p, ThemeSlot.TableHeaderBg);
        Set(ref colors, ImGuiCol.TableBorderStrong, p, ThemeSlot.TableBorderStrong);
        Set(ref colors, ImGuiCol.TableBorderLight, p, ThemeSlot.TableBorderLight);
        colors[(int)ImGuiCol.TableRowBg] = Rgba(0x00, 0x00, 0x00, 0.00f);
        Set(ref colors, ImGuiCol.TableRowBgAlt, p, ThemeSlot.TableRowBgAlt);

        Set(ref colors, ImGuiCol.TextLink, p, ThemeSlot.AccentHovered);
        Set(ref colors, ImGuiCol.TreeLines, p, ThemeSlot.Border);
        Set(ref colors, ImGuiCol.DragDropTarget, p, ThemeSlot.Accent);
        colors[(int)ImGuiCol.DragDropTargetBg] = Rgba(0x00, 0x00, 0x00, 0.00f);
        Set(ref colors, ImGuiCol.UnsavedMarker, p, ThemeSlot.Text);
        Set(ref colors, ImGuiCol.NavCursor, p, ThemeSlot.AccentHovered);
        Set(ref colors, ImGuiCol.NavWindowingHighlight, p, ThemeSlot.NavWindowingHighlight);
        Set(ref colors, ImGuiCol.NavWindowingDimBg, p, ThemeSlot.NavWindowingDimBg);
        Set(ref colors, ImGuiCol.ModalWindowDimBg, p, ThemeSlot.ModalWindowDimBg);
    }

    private static void Set(ref InlineArray63_ImVec4 colors, ImGuiCol color, ThemePalette palette, ThemeSlot slot) =>
        colors[(int)color] = palette[slot].ToImVec4();

    /// <summary>A slot of the palette in use as <c>0xAABBGGRR</c>, for the panels that draw with a draw list or the node editor.</summary>
    internal static uint Slot(ThemeSlot slot) => U(slot);

    private static ThemeColor C(ThemeSlot slot) => s_palette[slot];

    private static ImVec4 V(ThemeSlot slot) => s_palette[slot].ToImVec4();

    private static uint U(ThemeSlot slot) => s_palette[slot].ToAbgr();

    private static ImVec4 Rgba(byte r, byte g, byte b, float a) =>
        new() { X = r / 255f, Y = g / 255f, Z = b / 255f, W = a };
}
