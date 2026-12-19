using System;
using Weft.Native.CImGui;

namespace Weft.Editor;

/// <summary>
/// Cohesive dark studio theme for the editor: neutral charcoal surfaces, subtle borders, compact-pro spacing, and a single restrained accent colour.
/// </summary>
public static unsafe class EditorTheme
{
    /// <summary>Primary accent colour for active toggles, selection highlights, and focused tab overlines.</summary>
    public static readonly ImVec4 Accent = Rgba(0x4C, 0x8B, 0xF5, 1.00f);

    /// <summary>Hover state of <see cref="Accent"/>.</summary>
    public static readonly ImVec4 AccentHovered = Rgba(0x62, 0x9B, 0xF7, 1.00f);

    /// <summary>Pressed state of <see cref="Accent"/>.</summary>
    public static readonly ImVec4 AccentActive = Rgba(0x3B, 0x79, 0xE0, 1.00f);

    /// <summary>The Play button while the game plays.</summary>
    public static readonly ImVec4 PlayingGreen = Rgba(0x2F, 0x9E, 0x5E, 1.00f);

    /// <summary>The Pause button while the game is paused.</summary>
    public static readonly ImVec4 PausedAmber = Rgba(0xD9, 0x95, 0x2B, 1.00f);

    // ---- Rows: the selected, hovered and pressed states of a row (a tree node, a list entry) ----------------------------------------
    // One accent family: a hovered row is a light wash, a selected row is the accent, and a selected row under the pointer is a brighter accent, so that the selection is never lost to the hover.

    /// <summary>A selected row: the accent, see through, so that the text on it stays readable.</summary>
    public static readonly ImVec4 RowSelected = Rgba(0x4C, 0x8B, 0xF5, 0.42f);

    /// <summary>A selected row under the pointer.</summary>
    public static readonly ImVec4 RowSelectedHovered = Rgba(0x62, 0x9B, 0xF7, 0.55f);

    /// <summary>A selected row while the button is held on it.</summary>
    public static readonly ImVec4 RowSelectedActive = Rgba(0x62, 0x9B, 0xF7, 0.68f);

    /// <summary>A row under the pointer that is not selected.</summary>
    public static readonly ImVec4 RowHovered = Rgba(0xFF, 0xFF, 0xFF, 0.09f);

    /// <summary>A row that is not selected, while the button is held on it.</summary>
    public static readonly ImVec4 RowActive = Rgba(0xFF, 0xFF, 0xFF, 0.15f);

    /// <summary>The header of a component in the inspector (a framed node): a neutral bar, not the accent of a selection.</summary>
    public static readonly ImVec4 PanelHeader = Rgba(0x27, 0x2A, 0x32, 1.00f);

    /// <summary>The header of a component under the pointer.</summary>
    public static readonly ImVec4 PanelHeaderHovered = Rgba(0x31, 0x35, 0x40, 1.00f);

    /// <summary>The header of a component while the button is held on it.</summary>
    public static readonly ImVec4 PanelHeaderActive = Rgba(0x3B, 0x40, 0x4E, 1.00f);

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

    // ---- The asset browser ----------------------------------------------------------------------------------------------------------
    // Colours for what the panel draws itself with a draw list (so as 0xAABBGGRR, what the draw list takes).

    /// <summary>A tile of the asset grid: a dark card a little lighter than the panel behind it.</summary>
    public static readonly uint TileCard = Packed(0x21, 0x24, 0x2B, 1.00f);

    /// <summary>A tile under the pointer.</summary>
    public static readonly uint TileCardHovered = Packed(0x2A, 0x2E, 0x38, 1.00f);

    /// <summary>The border of a tile.</summary>
    public static readonly uint TileBorder = Packed(0x2E, 0x31, 0x3A, 1.00f);

    /// <summary>The border of a tile under the pointer.</summary>
    public static readonly uint TileBorderHovered = Packed(0x4A, 0x50, 0x61, 1.00f);

    /// <summary>The wash over a selected tile or row: the accent, see through.</summary>
    public static readonly uint TileSelectedFill = Packed(0x4C, 0x8B, 0xF5, 0.20f);

    /// <summary>The border of a selected tile.</summary>
    public static readonly uint TileSelectedBorder = Packed(0x4C, 0x8B, 0xF5, 1.00f);

    /// <summary>The ground a picture of a file is drawn on, in the tile.</summary>
    /// <summary>The line that shows where a dragged entity would go between two rows of the hierarchy, and the outline of the row it would become a child of.</summary>
    public static readonly uint DropMark = Packed(0x4C, 0x8B, 0xF5, 1.00f);

    /// <summary>The fill of the row a dragged entity would become a child of.</summary>
    public static readonly uint DropFill = Packed(0x4C, 0x8B, 0xF5, 0.22f);

    public static readonly uint TileWell = Packed(0x17, 0x19, 0x1E, 1.00f);

    /// <summary>The text of a tile's type label and of the quiet parts of a row (the path separators, the dimmed path).</summary>
    public static readonly uint TextMuted = Packed(0x85, 0x8A, 0x96, 1.00f);

    /// <summary>The same as an <see cref="ImVec4"/>, for the widgets that take one.</summary>
    public static readonly ImVec4 TextMutedVec = Rgba(0x85, 0x8A, 0x96, 1.00f);

    /// <summary>The row of the current folder in the folder tree (the accent, see through): clearly visible against the panel.</summary>
    public static readonly ImVec4 TreeSelected = RowSelected;

    /// <summary>The row of the folder tree under the pointer.</summary>
    public static readonly ImVec4 TreeHovered = RowHovered;

    /// <summary>The ground of a file's name while it is being typed on its tile.</summary>
    public static readonly uint RenameField = Packed(0x10, 0x11, 0x14, 1.00f);

    /// <summary>The dot of a file that is imported and up to date.</summary>
    public static readonly uint StatusImported = Packed(0x50, 0xC8, 0x78, 1.00f);

    /// <summary>The dot of a file that changed since it was imported.</summary>
    public static readonly uint StatusChanged = Packed(0xF0, 0xA0, 0x30, 1.00f);

    /// <summary>The dot of a file that has not been imported.</summary>
    public static readonly uint StatusNotImported = Packed(0x9A, 0x9A, 0x9A, 1.00f);

    /// <summary>Applies the editor's geometry, spacing, and colour palette to the active Dear ImGui context.</summary>
    public static void Apply()
    {
        ImGuiStyle* style = ImGui.GetStyle();

        // Geometry & spacing
        style->WindowRounding = 0f;
        style->ChildRounding = 3f;
        style->FrameRounding = 3f;
        style->PopupRounding = 4f;
        style->ScrollbarRounding = 6f;
        style->GrabRounding = 2f;
        style->TabRounding = 3f;

        style->WindowBorderSize = 1f;
        style->ChildBorderSize = 1f;
        style->PopupBorderSize = 1f;
        style->FrameBorderSize = 1f;
        style->TabBorderSize = 0f;
        style->TabBarBorderSize = 1f;
        style->TabBarOverlineSize = 2f;
        style->DockingSeparatorSize = 2f;

        style->WindowPadding = new ImVec2 { X = 8f, Y = 8f };
        style->FramePadding = new ImVec2 { X = 6f, Y = 4f };
        style->CellPadding = new ImVec2 { X = 5f, Y = 3f };
        style->ItemSpacing = new ImVec2 { X = 6f, Y = 5f };
        style->ItemInnerSpacing = new ImVec2 { X = 4f, Y = 4f };
        style->IndentSpacing = 14f;
        style->ScrollbarSize = 12f;
        style->GrabMinSize = 8f;

        style->WindowMenuButtonPosition = ImGuiDir.None;
        style->SeparatorTextBorderSize = 1f;
        style->SeparatorTextPadding = new ImVec2 { X = 12f, Y = 3f };

        // Palette
        ref var colors = ref style->Colors;

        colors[(int)ImGuiCol.Text] = Rgba(0xE4, 0xE6, 0xEB, 1.00f);
        colors[(int)ImGuiCol.TextDisabled] = Rgba(0x85, 0x8A, 0x96, 1.00f);
        colors[(int)ImGuiCol.TextSelectedBg] = Rgba(0x4C, 0x8B, 0xF5, 0.30f);

        colors[(int)ImGuiCol.WindowBg] = Rgba(0x1E, 0x20, 0x25, 1.00f);
        colors[(int)ImGuiCol.ChildBg] = Rgba(0x15, 0x17, 0x1B, 1.00f);
        colors[(int)ImGuiCol.PopupBg] = Rgba(0x22, 0x24, 0x2A, 0.98f);

        colors[(int)ImGuiCol.Border] = Rgba(0x2E, 0x31, 0x3A, 1.00f);
        colors[(int)ImGuiCol.BorderShadow] = Rgba(0x00, 0x00, 0x00, 0.00f);

        colors[(int)ImGuiCol.FrameBg] = Rgba(0x15, 0x17, 0x1B, 1.00f);
        colors[(int)ImGuiCol.FrameBgHovered] = Rgba(0x24, 0x27, 0x2F, 1.00f);
        colors[(int)ImGuiCol.FrameBgActive] = Rgba(0x2A, 0x2E, 0x38, 1.00f);

        colors[(int)ImGuiCol.TitleBg] = Rgba(0x14, 0x15, 0x18, 1.00f);
        colors[(int)ImGuiCol.TitleBgActive] = Rgba(0x1E, 0x20, 0x25, 1.00f);
        colors[(int)ImGuiCol.TitleBgCollapsed] = Rgba(0x14, 0x15, 0x18, 0.85f);
        colors[(int)ImGuiCol.MenuBarBg] = Rgba(0x18, 0x19, 0x1D, 1.00f);

        colors[(int)ImGuiCol.ScrollbarBg] = Rgba(0x15, 0x17, 0x1B, 1.00f);
        colors[(int)ImGuiCol.ScrollbarGrab] = Rgba(0x32, 0x36, 0x42, 1.00f);
        colors[(int)ImGuiCol.ScrollbarGrabHovered] = Rgba(0x41, 0x46, 0x54, 1.00f);
        colors[(int)ImGuiCol.ScrollbarGrabActive] = Rgba(0x52, 0x58, 0x69, 1.00f);

        colors[(int)ImGuiCol.CheckMark] = Accent;
        colors[(int)ImGuiCol.SliderGrab] = Accent;
        colors[(int)ImGuiCol.SliderGrabActive] = AccentHovered;

        colors[(int)ImGuiCol.Button] = Rgba(0x2B, 0x2E, 0x36, 1.00f);
        colors[(int)ImGuiCol.ButtonHovered] = Rgba(0x36, 0x3A, 0x45, 1.00f);
        colors[(int)ImGuiCol.ButtonActive] = Rgba(0x41, 0x46, 0x54, 1.00f);

        // Header is what a selected row, a selected list entry and a hovered menu item are drawn with.
        colors[(int)ImGuiCol.Header] = RowSelected;
        colors[(int)ImGuiCol.HeaderHovered] = Rgba(0x36, 0x40, 0x56, 1.00f);
        colors[(int)ImGuiCol.HeaderActive] = RowSelectedActive;

        colors[(int)ImGuiCol.Separator] = Rgba(0x2E, 0x31, 0x3A, 1.00f);
        colors[(int)ImGuiCol.SeparatorHovered] = Accent;
        colors[(int)ImGuiCol.SeparatorActive] = AccentHovered;

        colors[(int)ImGuiCol.ResizeGrip] = Rgba(0x32, 0x36, 0x42, 0.45f);
        colors[(int)ImGuiCol.ResizeGripHovered] = Accent;
        colors[(int)ImGuiCol.ResizeGripActive] = AccentActive;

        colors[(int)ImGuiCol.Tab] = Rgba(0x18, 0x19, 0x1D, 1.00f);
        colors[(int)ImGuiCol.TabHovered] = Rgba(0x2D, 0x31, 0x3B, 1.00f);
        colors[(int)ImGuiCol.TabSelected] = Rgba(0x25, 0x28, 0x30, 1.00f);
        colors[(int)ImGuiCol.TabSelectedOverline] = Accent;
        colors[(int)ImGuiCol.TabDimmed] = Rgba(0x14, 0x15, 0x18, 1.00f);
        colors[(int)ImGuiCol.TabDimmedSelected] = Rgba(0x1E, 0x20, 0x25, 1.00f);
        colors[(int)ImGuiCol.TabDimmedSelectedOverline] = Rgba(0x3E, 0x43, 0x52, 1.00f);

        colors[(int)ImGuiCol.DockingPreview] = Rgba(0x4C, 0x8B, 0xF5, 0.45f);
        colors[(int)ImGuiCol.DockingEmptyBg] = Rgba(0x14, 0x15, 0x18, 1.00f);

        colors[(int)ImGuiCol.TableHeaderBg] = Rgba(0x22, 0x24, 0x2A, 1.00f);
        colors[(int)ImGuiCol.TableBorderStrong] = Rgba(0x2E, 0x31, 0x3A, 1.00f);
        colors[(int)ImGuiCol.TableBorderLight] = Rgba(0x26, 0x29, 0x31, 1.00f);
        colors[(int)ImGuiCol.TableRowBg] = Rgba(0x00, 0x00, 0x00, 0.00f);
        colors[(int)ImGuiCol.TableRowBgAlt] = Rgba(0xFF, 0xFF, 0xFF, 0.02f);

        colors[(int)ImGuiCol.DragDropTarget] = Accent;
        colors[(int)ImGuiCol.NavCursor] = AccentHovered;
    }

    private static uint Packed(byte r, byte g, byte b, float a) =>
        ((uint)Math.Round(a * 255f) << 24) | ((uint)b << 16) | ((uint)g << 8) | r;

    private static ImVec4 Rgba(byte r, byte g, byte b, float a) =>
        new() { X = r / 255f, Y = g / 255f, Z = b / 255f, W = a };
}
