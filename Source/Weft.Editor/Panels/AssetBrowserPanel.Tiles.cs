using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Content.Import;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Editor.Thumbnails;
using Weft.Interop;
using Weft.Native.CImGui;
using SDL = Weft.Native.Sdl.SDL;

namespace Weft.Editor.Panels;

// The rows of a folder: the cards of the grid, the table of the list, what a click, a drag, a right click and a name being typed do on them.
public sealed unsafe partial class AssetBrowserPanel
{
    private readonly Dictionary<(string Text, int Width, int Font), IReadOnlyList<string>> _wrapped = [];

    /// <summary>The measures of a card, in points: its square for the picture, the bar under it, the place of the name and the type label.</summary>
    private readonly record struct TileLayout(float Tile, float Pad, float Thumb, float BarHeight, float NameTop, float Line, float Small, bool ShowType, float Height)
    {
        public static TileLayout Of(float tile)
        {
            float pad = Gui.Scaled(6f);
            float thumb = tile - (pad * 2f);
            float bar = Gui.Scaled(3f);
            float line = ImGui.GetTextLineHeight();
            float small = ImGui.GetFontSize() * 0.86f;
            bool showType = tile >= Gui.Scaled(72f);
            float nameTop = pad + thumb + Gui.Scaled(5f) + bar + Gui.Scaled(4f);
            return new TileLayout(tile, pad, thumb, bar, nameTop, line, small, showType, nameTop + (line * 2f) + (showType ? small + Gui.Scaled(3f) : 0f) + pad);
        }
    }

    private NamePrompt? InlinePrompt(AssetBrowserModel model) =>
        model.Prompt is { Kind: PromptKind.Rename, Source: not null } prompt && !_renameInModal ? prompt : null;

    // ---- The grid -------------------------------------------------------------------------------------------------------------------------

    private void DrawGrid(EditorContext ctx, AssetBrowserModel model, IReadOnlyList<BrowserEntry> rows, bool locked)
    {
        TileLayout lay = TileLayout.Of(model.TileSize);
        float gap = Gui.Scaled(8f);
        int columns = Math.Max(1, (int)((Gui.Available.X + gap) / (lay.Tile + gap)));
        Vector2 start = Gui.CursorScreen;
        var size = new Vector2(lay.Tile, lay.Height);
        NamePrompt? renaming = InlinePrompt(model);
        for (int i = 0; i < rows.Count; i++)
        {
            BrowserEntry row = rows[i];
            Vector2 min = start + new Vector2(i % columns * (lay.Tile + gap), i / columns * (lay.Height + gap));
            ImGui.SetCursorScreenPos(Gui.V(min));
            Gui.PushId(row.Path);
            bool isRenamed = renaming is not null && renaming.Source == row.Path;
            bool pressed = false;
            if (isRenamed)
            {
                ImGui.Dummy(Gui.V(size));
            }
            else
            {
                pressed = Gui.InvisibleButton("##tile", size);
            }

            bool hovered = !isRenamed && ImGui.IsItemHovered(ImGuiHoveredFlags.None);
            bool dotHovered = false;
            if (ImGui.IsItemVisible())
            {
                dotHovered = DrawTile(ctx, model, row, min, lay, model.IsSelected(row.Path), hovered, isRenamed);
            }

            if (isRenamed)
            {
                DrawRenameField(model, renaming!, min + new Vector2(lay.Pad, lay.NameTop - Gui.Scaled(2f)), lay.Tile - (lay.Pad * 2f));
            }
            else
            {
                Interact(ctx, model, row, pressed, locked, dotHovered);
            }

            Gui.PopId();
        }

        int lines = (rows.Count + columns - 1) / columns;
        ImGui.SetCursorScreenPos(Gui.V(start + new Vector2(0, (lines * (lay.Height + gap)) - gap)));
        ImGui.Dummy(new ImVec2 { X = 1f, Y = 1f });
    }

    /// <summary>Draws a card: its ground and border (hover and selection show there), the picture, the bar in the colour of the kind of file, the name on up to two lines and the type under it. True when the pointer is on the status dot.</summary>
    private bool DrawTile(EditorContext ctx, AssetBrowserModel model, BrowserEntry row, Vector2 min, TileLayout lay, bool selected, bool hovered, bool renaming)
    {
        ImDrawList* draw = ImGui.GetWindowDrawList();
        Vector2 max = min + new Vector2(lay.Tile, lay.Height);
        float round = Gui.Scaled(6f);
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(max), hovered ? EditorTheme.TileCardHovered : EditorTheme.TileCard, round, ImDrawFlags.None);
        if (selected)
        {
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(max), EditorTheme.TileSelectedFill, round, ImDrawFlags.None);
        }

        ImGui.ImDrawListAddRect(draw, Gui.V(min), Gui.V(max), selected ? EditorTheme.TileSelectedBorder : hovered ? EditorTheme.TileBorderHovered : EditorTheme.TileBorder, round, selected ? 1.6f : 1f, ImDrawFlags.None);

        Vector2 well = min + new Vector2(lay.Pad, lay.Pad);
        ThumbnailPicture picture = ctx.Thumbnails is { } thumbnails ? thumbnails.PictureOf(row.Path, AssetThumbnails.KindOf(row), row.Icon) : ThumbnailPicture.Placeholder(row.Icon);
        if (picture.IsPlaceholder)
        {
            // No thumbnail (yet, or ever: a font, a sound, a script): the icon of the kind of file, a picture of the size of the tile.
            picture = AssetThumbnails.IconFor(row.Icon, ctx.Icons, lay.Thumb, IconUi.Density);
        }

        DrawPicture(draw, row, picture, well, new Vector2(lay.Thumb, lay.Thumb));
        bool dot = DrawBadge(draw, model, row, new Vector2(max.X - lay.Pad - Gui.Scaled(7f), well.Y + Gui.Scaled(7f)), well + new Vector2(Gui.Scaled(3f), lay.Thumb - lay.Line));

        float barY = well.Y + lay.Thumb + Gui.Scaled(5f);
        uint tint = IconCatalog.TintOf(row);
        ImGui.ImDrawListAddRectFilled(draw, new ImVec2 { X = well.X, Y = barY }, new ImVec2 { X = well.X + lay.Thumb, Y = barY + lay.BarHeight }, tint, lay.BarHeight * 0.5f, ImDrawFlags.None);

        float width = lay.Tile - (lay.Pad * 2f);
        float y = min.Y + lay.NameTop;
        uint text = IconUi.TextTint;
        if (!renaming)
        {
            foreach (string line in Wrapped(row.Name, width, 2, lay.Line, fontSize: ImGui.GetFontSize(), IconUi.TextWidth))
            {
                DrawText(draw, new Vector2(min.X + ((lay.Tile - IconUi.TextWidth(line)) * 0.5f), y), text, line);
                y += lay.Line;
            }
        }

        if (lay.ShowType)
        {
            string type = Wrapped(row.KindLabel, width, 1, lay.Small, fontSize: lay.Small, s => SmallWidth(s, lay.Small))[0];
            float typeY = min.Y + lay.NameTop + (lay.Line * 2f) + Gui.Scaled(1f);
            DrawSmallText(draw, new Vector2(min.X + ((lay.Tile - SmallWidth(type, lay.Small)) * 0.5f), typeY), EditorTheme.TextMuted, type, lay.Small);
        }

        return dot;
    }

    // The lines of a name, kept until the width or the font changes.
    private IReadOnlyList<string> Wrapped(string text, float width, int maxLines, float unused, float fontSize, Func<string, float> measure)
    {
        _ = unused;
        var key = (text, (int)(width * 10f), (int)(fontSize * 10f));
        if (!_wrapped.TryGetValue(key, out IReadOnlyList<string>? lines))
        {
            if (_wrapped.Count > 4000)
            {
                _wrapped.Clear();
            }

            lines = LabelLayout.Wrap(text, width, maxLines, measure);
            if (lines.Count == 0)
            {
                lines = [""];
            }

            _wrapped[key] = lines;
        }

        return lines;
    }

    /// <summary>The name of a file being renamed, as a field on its card (or in its row): Enter and a click elsewhere keep what was typed, Escape keeps the name it had.</summary>
    private void DrawRenameField(AssetBrowserModel model, NamePrompt prompt, Vector2 at, float width)
    {
        if (!ReferenceEquals(_inlineShown, prompt))
        {
            _inlineShown = prompt;
            _inlineFocus = true;
            _inlineActive = false;
        }

        ImGui.SetCursorScreenPos(Gui.V(at));
        ImGui.SetNextItemWidth(width);
        if (_inlineFocus)
        {
            ImGui.SetKeyboardFocusHere(0);
            _inlineFocus = false;
        }

        string unchanged = Weft.Content.FileSystem.VfsPath.FileName(prompt.Source!);
        bool problem = prompt.FileName != unchanged && prompt.Problem is not null;
        if (problem)
        {
            ImGui.PushStyleColorVec4(ImGuiCol.Border, new ImVec4 { X = 1f, Y = 0.45f, Z = 0.4f, W = 1f });
        }

        string text = prompt.Text;
        bool enter = Gui.InputText("##rename", ref text, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        prompt.Text = text;
        if (problem)
        {
            ImGui.PopStyleColor(1);
            if (ImGui.IsItemActive() && prompt.Problem is { } why && ImGui.BeginTooltip())
            {
                Ui.TextColored(new Vector4(1f, 0.55f, 0.45f, 1f), why);
                ImGui.EndTooltip();
            }
        }

        bool active = ImGui.IsItemActive();
        bool escape = (active || _inlineActive) && Gui.KeyPressed(ImGuiKey.ImGuiKeyEscape);
        bool left = _inlineActive && !active;
        _inlineActive = active;
        if (escape)
        {
            model.CancelPrompt();
            ImGui.SetNavCursorVisible(false);
        }
        else if (prompt.FileName == unchanged && (enter || left))
        {
            model.CancelPrompt();
            ImGui.SetNavCursorVisible(false);
        }
        else if (enter || left)
        {
            if (prompt.Problem is null)
            {
                _ = model.AcceptPrompt();
                ImGui.SetNavCursorVisible(false);
                _openDelete = false;
            }
            else if (enter)
            {
                _inlineFocus = true;      // the name is not one that can be used: the field stays, with the reason under the pointer
            }
            else
            {
                model.CancelPrompt();
            }
        }
    }

    // ---- The list -------------------------------------------------------------------------------------------------------------------------

    private void DrawList(EditorContext ctx, AssetBrowserModel model, IReadOnlyList<BrowserEntry> rows, bool locked)
    {
        if (!Ui.BeginTable("##assetlist", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Resizable))
        {
            return;
        }

        Ui.TableHeader("Name", "Type", "Modified", "Status", "Size");
        NamePrompt? renaming = InlinePrompt(model);
        foreach (BrowserEntry row in rows)
        {
            Ui.Row();
            ImGui.TableNextColumn();
            Gui.PushId(row.Path);
            string indent = row.IsSubAsset ? "    " : "";
            if (renaming is not null && renaming.Source == row.Path)
            {
                IconUi.Inline(ctx.Icons, EditorIcons.ForEntry(row));
                DrawRenameField(model, renaming, Gui.CursorScreen, Math.Max(80f, Gui.Available.X));
            }
            else
            {
                bool pressed = IconUi.Selectable(ctx.Icons, EditorIcons.ForEntry(row), indent, row.Name + "##row", model.IsSelected(row.Path), ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowDoubleClick);
                Interact(ctx, model, row, pressed, locked, false);
            }

            Gui.PopId();
            ImGui.TableNextColumn();
            DrawTypeCell(row);
            Ui.Cell(row.Modified == DateTime.MinValue || row.IsSubAsset ? "" : DateText(row.Modified));
            Ui.Cell(row.Kind == BrowserRowKind.File ? AssetBrowserModel.StatusText(model.StatusOf(row.Path)) : "");
            Ui.Cell(row.Kind == BrowserRowKind.File || row.IsSubAsset ? SizeText(row.Size) : "");
        }

        Ui.EndTable();
    }

    // The same label and colour as under a tile: a small bar in the colour of the kind of file, then its name.
    private static void DrawTypeCell(BrowserEntry row)
    {
        Vector2 at = Gui.CursorScreen;
        float height = ImGui.GetTextLineHeight();
        float bar = Gui.Scaled(3f);
        ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), new ImVec2 { X = at.X, Y = at.Y + 1f }, new ImVec2 { X = at.X + bar, Y = at.Y + height - 1f }, IconCatalog.TintOf(row), bar * 0.5f, ImDrawFlags.None);
        ImGui.Dummy(new ImVec2 { X = bar, Y = height });
        Gui.SameLine(Gui.Scaled(6f));
        ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
        Ui.Text(row.KindLabel);
        ImGui.PopStyleColor(1);
    }

    // ---- What a click, a drag and a right click do -----------------------------------------------------------------------------------

    // The same in the grid and the list.
    private void Interact(EditorContext ctx, AssetBrowserModel model, BrowserEntry row, bool pressed, bool locked, bool onStatusDot)
    {
        // A tile reports a click when the button is let go, which is after the second click of a double click has begun: the double click is read from the press.
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None) && ImGui.IsMouseDoubleClickedNil(ImGuiMouseButton.Left))
        {
            _ = model.Open(row.Path, ctx.OpenHandlers);
            _lastClicked = null;
            _doubleClicked = row.Path;
        }
        else if (pressed && _doubleClicked == row.Path)
        {
            _doubleClicked = null;      // the end of that double click
        }
        else if (pressed)
        {
            // A second click on the one row that is already the whole selection, a moment after the first and not a double click: rename it (as file managers do).
            bool slow = !locked && !Gui.Ctrl && !Gui.Shift && !row.IsSubAsset && model.Selected.Count == 1 && model.Selected[0] == row.Path
                && _lastClicked == row.Path && _now - _lastClickTime is > SlowClickMin and < SlowClickMax;
            model.Click(row.Path, Gui.Ctrl, Gui.Shift);
            _lastClicked = row.Path;
            _lastClickTime = _now;
            if (slow && model.BeginRename(row.Path))
            {
                _lastClicked = null;
            }
        }

        if (row.Path == _scrollTo)
        {
            ImGui.SetScrollHereY(0.5f);
            _scrollTo = null;
        }

        if (Gui.BeginDragSource())
        {
            // What is dragged is the row it started on, with the rest of the selection when it is part of it: a row that was not selected is selected by being picked up.
            if (!model.IsSelected(row.Path))
            {
                model.Click(row.Path);
            }

            BrowserDrag drag = model.DragOf(row.Path);
            Gui.PayloadText(drag.Type, drag.Text);
            Ui.Text(drag.Paths.Count > 1 ? $"{drag.Paths.Count} assets" : row.Name);
            Gui.EndDragSource();
        }

        if (row.IsFolder && !locked)
        {
            DropOnFolder(model, row.Path);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
        {
            if (onStatusDot)
            {
                Gui.Tooltip(AssetBrowserModel.StatusDescription(model.StatusOf(row.Path)));
            }
            else
            {
                RowTooltip(model, row);
            }
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && !model.IsSelected(row.Path))
        {
            model.Click(row.Path);
        }

        if (Gui.BeginContextMenu())
        {
            RowMenu(ctx, model, row, locked);
            Gui.EndPopup();
        }
    }

    // Name, type, size, when it was written, where it is; and what is wrong or special about it.
    private static void RowTooltip(AssetBrowserModel model, BrowserEntry row)
    {
        if (!ImGui.BeginTooltip())
        {
            return;
        }

        Ui.Text(row.Name);
        ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
        Ui.Text("Type: " + row.KindLabel);
        if (row.Kind != BrowserRowKind.Folder)
        {
            Ui.Text("Size: " + SizeText(row.Size));
        }

        if (row.Modified != DateTime.MinValue)
        {
            Ui.Text("Modified: " + DateText(row.Modified));
        }

        Ui.Text("Path: " + row.Path);
        if (row.Kind == BrowserRowKind.File && AssetBrowserModel.StatusDescription(model.StatusOf(row.Path)) is { Length: > 0 } status)
        {
            Ui.Text(status);
        }

        if (!row.CanWrite && !row.IsSubAsset)
        {
            Ui.Text("Read-only.");
        }

        ImGui.PopStyleColor(1);
        ImGui.EndTooltip();
    }

    // ---- The menus ------------------------------------------------------------------------------------------------------------------------

    /// <summary>What a right click on empty space offers: New (the same submenu as on a file), refresh, the folder in the file manager and its path.</summary>
    private static void SpaceMenu(EditorContext ctx, AssetBrowserModel model, bool locked)
    {
        if (IconUi.BeginMenu(ctx.Icons, IconId.New, "New", !locked))
        {
            DrawNewItems(model, ctx.Icons);
            Gui.EndMenu();
        }

        Ui.Separator();
        if (IconUi.MenuItem(ctx.Icons, IconId.Refresh, "Refresh"))
        {
            model.Invalidate();
        }

        FolderMenuItems(ctx.Icons, model, model.Folder);
    }

    private void RowMenu(EditorContext ctx, AssetBrowserModel model, BrowserEntry row, bool locked)
    {
        EditorIcons? icons = ctx.Icons;
        if ((row.IsFolder || row.IsScene) && IconUi.MenuItem(icons, row.IsFolder ? IconId.FolderOpen : IconId.Play, row.IsFolder ? "Open folder" : "Open scene", null, !locked || row.IsFolder))
        {
            _ = model.Open(row.Path, ctx.OpenHandlers);
        }

        if (model.HasSubAssets(row.Path) && IconUi.MenuItem(icons, model.IsExpanded(row.Path) ? IconId.Hidden : IconId.Visible, model.IsExpanded(row.Path) ? "Hide sub-assets" : "Show sub-assets"))
        {
            model.SetExpanded(row.Path, !model.IsExpanded(row.Path));
        }

        if (row.Kind == BrowserRowKind.File && IconUi.MenuItem(icons, IconId.Refresh, "Re-import", null, model.CanReimport(row.Path)))
        {
            _ = model.Reimport(row.Path);
        }

        Ui.Separator();
        if (IconUi.BeginMenu(icons, IconId.New, "New", !locked))
        {
            DrawNewItems(model, icons);
            Gui.EndMenu();
        }

        string? why = locked ? "Stop the game first: its files are open while it runs." : row.IsSubAsset ? model.ReadOnlyReason(row.Path) : row.CanWrite ? null : model.ReadOnlyReason(row.Path);
        bool movable = why is null && !row.IsSubAsset;
        string renameShortcut = ctx.Shortcut("assets.rename") ?? "";
        if (IconUi.MenuItem(icons, IconId.Rename, "Rename", renameShortcut.Length > 0 ? renameShortcut : null, movable))
        {
            _ = model.BeginRename(row.Path);
        }

        ReasonTip(movable ? null : why);
        if (row.Kind == BrowserRowKind.File && System.IO.Path.GetExtension(row.Name).Length > 0
            && IconUi.MenuItem(icons, IconId.Rename, "Change extension...", null, movable))
        {
            // Its extension tells the game what kind of file it is, so changing it asks (and warns) in a dialog of its own.
            if (model.BeginRename(row.Path) && model.Prompt is { } prompt)
            {
                prompt.ChangeExtension = true;
                _renameInModal = true;
            }
        }

        string shortcut = ctx.Shortcut("assets.delete") ?? "";
        if (IconUi.MenuItem(icons, IconId.Delete, "Delete...", shortcut.Length > 0 ? shortcut : null, movable))
        {
            if (!model.IsSelected(row.Path))
            {
                model.Click(row.Path);
            }

            _ = model.BeginDelete();
            _openDelete = model.PendingDelete is not null;
        }

        ReasonTip(movable ? null : why);
        Ui.Separator();
        FolderMenuItems(icons, model, row.IsFolder ? row.Path : VfsPath.DirectoryOf(row.Path), row.Path);
    }

    // Copy path, and the folder in the system's file manager (greyed, with the reason, for what is not an ordinary folder on disk: inside a pack).
    private static void FolderMenuItems(EditorIcons? icons, AssetBrowserModel model, string folder, string? copy = null)
    {
        if (IconUi.MenuItem(icons, IconId.Copy, "Copy path"))
        {
            CopyText(copy ?? folder);
        }

        Ui.Separator();
        string? physical = model.PhysicalPathOf(folder);
        if (IconUi.MenuItem(icons, IconId.OpenExternal, "Show in file manager", null, physical is not null) && physical is not null)
        {
            OpenFolder(physical);
        }

        ReasonTip(physical is null ? "It is not an ordinary folder on disk (it is in a pack or an archive), so the file manager has nothing to show." : null);
    }

    // A tooltip on the menu item just drawn that is greyed: why.
    private static void ReasonTip(string? reason)
    {
        if (reason is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled | ImGuiHoveredFlags.DelayShort) && ImGui.BeginTooltip())
        {
            Ui.Text(reason);
            ImGui.EndTooltip();
        }
    }

    private static void CopyText(string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            ImGui.SetClipboardText(bytes);
        }
    }

    private static void OpenFolder(string folder)
    {
        string uri = new Uri(System.IO.Path.GetFullPath(folder)).AbsoluteUri;
        fixed (byte* url = Utf8.ToZeroTerminated(uri))
        {
            _ = SDL.OpenURL(url);
        }
    }

    // ---- Drawing a tile ------------------------------------------------------------------------------------------------------------------

    /// <summary>The thumbnail of the row fitted in the square, on a dark ground; a placeholder (none yet, or none can be made) is the icon of the kind of file.</summary>
    private static void DrawPicture(ImDrawList* draw, BrowserEntry row, ThumbnailPicture picture, Vector2 min, Vector2 size)
    {
        if (picture.IsPlaceholder)
        {
            DrawPlainIcon(draw, row, min, size);
            return;
        }

        if (picture.IsIcon)
        {
            // The icon of the kind of file, as it is, in the middle of the card (it has its own colors and no ground).
            float side = Math.Min(size.X, size.Y) * 0.88f;
            IconUi.Draw(draw, new IconPicture(picture.Texture, picture.Width), min + ((size - new Vector2(side, side)) * 0.5f), side, IconUi.WhiteTint);
            if (row.IsSubAsset)
            {
                ImGui.ImDrawListAddRect(draw, Gui.V(min), Gui.V(min + size), 0xFFCCCCCC, 4f, 1f, ImDrawFlags.None);
            }

            return;
        }

        float scale = Math.Min(size.X / picture.Width, size.Y / picture.Height);
        Vector2 shown = new(Math.Max(1f, picture.Width * scale), Math.Max(1f, picture.Height * scale));
        Vector2 at = min + ((size - shown) * 0.5f);
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(min + size), EditorTheme.TileWell, 4f, ImDrawFlags.None);
        ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = picture.Texture }, Gui.V(at), Gui.V(at + shown), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        if (row.IsSubAsset)
        {
            ImGui.ImDrawListAddRect(draw, Gui.V(min), Gui.V(min + size), 0xFFCCCCCC, 4f, 1f, ImDrawFlags.None);
        }
    }

    /// <summary>What a tile shows when there is no icon texture (no GPU, a picture that did not load): a grey page with the extension on it, or a grey folder shape.</summary>
    private static void DrawPlainIcon(ImDrawList* draw, BrowserEntry row, Vector2 min, Vector2 size)
    {
        Vector2 max = min + size;
        if (row.IsFolder)
        {
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(min + new Vector2(0, size.Y * 0.2f)), Gui.V(max - new Vector2(0, size.Y * 0.1f)), 0xFF8A8A8A, 4f, ImDrawFlags.None);
            return;
        }

        ImGui.ImDrawListAddRectFilled(draw, Gui.V(min + new Vector2(size.X * 0.14f, 0)), Gui.V(max - new Vector2(size.X * 0.14f, 0)), 0xFF3A3A3A, 4f, ImDrawFlags.None);
        string extension = ExtensionText(row);
        if (extension.Length > 0)
        {
            Vector2 text = TextSize(extension);
            DrawText(draw, min + new Vector2((size.X - text.X) * 0.5f, (size.Y - text.Y) * 0.5f), 0xFFE6E6E6, extension);
        }

        if (row.IsSubAsset)
        {
            ImGui.ImDrawListAddRect(draw, Gui.V(min + new Vector2(size.X * 0.14f, 0)), Gui.V(max - new Vector2(size.X * 0.14f, 0)), 0xFFCCCCCC, 4f, 1f, ImDrawFlags.None);
        }
    }

    // The dot that says where a file's import stands (green: up to date, orange: changed, grey: not imported yet), and the + or - of a file that has sub-assets. True when the pointer is on the dot.
    private static bool DrawBadge(ImDrawList* draw, AssetBrowserModel model, BrowserEntry row, Vector2 dot, Vector2 marker)
    {
        if (row.Kind != BrowserRowKind.File)
        {
            return false;
        }

        bool over = false;
        uint? color = model.StatusOf(row.Path) switch
        {
            AssetStatus.UpToDate => EditorTheme.StatusImported,
            AssetStatus.Stale => EditorTheme.StatusChanged,
            AssetStatus.NotImported => EditorTheme.StatusNotImported,
            _ => null,
        };
        if (color is { } fill)
        {
            float reach = Gui.Scaled(5f);
            ImGui.ImDrawListAddCircleFilled(draw, Gui.V(dot), reach + 1.5f, 0xB0000000, 14);
            ImGui.ImDrawListAddCircleFilled(draw, Gui.V(dot), reach - 0.5f, fill, 14);
            over = Vector2.Distance(Gui.Mouse, dot) <= reach + 3f;
        }

        if (!row.IsFolder && model.HasSubAssets(row.Path))
        {
            DrawText(draw, marker, 0xFFDDDDDD, model.IsExpanded(row.Path) ? "-" : "+");
        }

        return over;
    }

    private static void DrawText(ImDrawList* draw, Vector2 at, uint color, string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), color, bytes, null);
        }
    }

    private static void DrawSmallText(ImDrawList* draw, Vector2 at, uint color, string text, float size)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextFontPtr(draw, ImGui.GetFont(), size, Gui.V(at), color, bytes, null, 0f, null);
        }
    }

    private static float SmallWidth(string text, float size)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            return ImGui.ImFontCalcTextSizeA(ImGui.GetFont(), size, float.MaxValue, 0f, bytes, null, null).X;
        }
    }

    private static Vector2 TextSize(string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            return Gui.N(ImGui.CalcTextSize(bytes, null, false, -1f));
        }
    }

    private static string ExtensionText(BrowserEntry row)
    {
        string name = row.Path;
        int dot = name.LastIndexOf('.');
        return dot > name.LastIndexOf('/') + 1 && dot < name.Length - 1 ? name[(dot + 1)..].ToUpperInvariant()[..Math.Min(4, name.Length - dot - 1)] : "";
    }

    private static string DateText(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string SizeText(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB",
    };
}
