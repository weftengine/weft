using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Editor.Thumbnails;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// The files of the game, drawn: a folder tree on the left, and the folder shown as a grid of tiles or a list on the right, with a path bar, a filter, sorting, the <b>New</b> menu and the questions that make and
/// delete files. Everything it knows or decides is in <see cref="AssetBrowserModel"/> (tested without a window): this class only draws the model's rows, forwards clicks and keys to it, and shows its dialogs
/// (<see cref="AssetBrowserModel.Prompt"/>, <see cref="AssetBrowserModel.PendingDelete"/>).
/// <para>
/// A row is dragged out as an <c>ASSET</c> payload (one path) or <c>ASSETS</c> (the selection, one path a line): a model dropped on the viewport makes an entity, a path dropped on an asset field fills it. A double click
/// enters a folder or opens a scene.
/// </para>
/// </summary>
public sealed unsafe class AssetBrowserPanel
{
    private const float MinTreeWidth = 170f;
    private const float MinContentWidth = 200f;
    private const int StatusesPerFrame = 24;
    private const string PromptPopup = "###asset_prompt";   // the dialog's ID: its title says what it does (NamePrompt.Title)
    private const string DeletePopup = "Delete from the game";
    private const string MovePopup = "Rename or move";
    private const double SlowClickMin = 0.45, SlowClickMax = 1.6;

    private NamePrompt? _shownPrompt;
    private bool _promptNeedsFocus;
    private bool _openDelete;
    private MoveDialogModel? _shownMove;
    private bool _moveWorked;
    private string? _lastClicked;
    private double _lastClickTime;
    private double _now;
    private string _lastFolder = "";
    private string? _scrollTo;
    private Vector2 _contentMin;

    /// <summary>The folder the panel shows (a virtual path): where files dropped from the system are put.</summary>
    public string Folder { get; private set; } = "res://";

    /// <summary>The panel on the screen, in points, as it was drawn last; null when it was not drawn (hidden behind another tab). Where a file dropped from the system is routed.</summary>
    public (Vector2 Min, Vector2 Size)? WindowRect { get; private set; }

    public void Draw(EditorContext ctx, double now)
    {
        WindowRect = null;
        _now = now;
        AssetBrowserModel model = ctx.Project.Browser;
        model.Tick(now);

        // "Show in assets" from an inspector field: the folder of the file opens and the file is marked, and the window comes to the front.
        if (ctx.Project.Catalog.TakeReveal() is { } reveal && model.Reveal(reveal))
        {
            _scrollTo = reveal;
            ImGui.SetNextWindowFocus();
        }

        if (!Ui.Begin("Assets"))
        {
            Ui.End();
            return;
        }

        WindowRect = (Gui.N(ImGui.GetWindowPos()), Gui.N(ImGui.GetWindowSize()));
        Folder = model.Folder;
        if (ctx.Project.Session.Files is null)
        {
            Ui.Text("The game has no file system.");
            Ui.End();
            return;
        }

        bool locked = ctx.Project.IsPlaying;
        DrawToolbar(model, ctx.Icons, locked);
        Ui.Separator();

        float footer = ImGui.GetTextLineHeightWithSpacing() + 4f;
        Vector2 available = Gui.Available;
        bool folderChanged = model.Folder != _lastFolder;
        if (BeginTree(ctx.Icons, model, available.X, Math.Max(40f, available.Y - footer)))
        {
            foreach (string root in model.Roots)
            {
                DrawTree(ctx.Icons, model, root, RootLabel(root), folderChanged);
            }
        }

        Gui.EndChild();
        Gui.SameLine();
        if (Gui.BeginChild("##assetcontent", new Vector2(0, Math.Max(40f, available.Y - footer))))
        {
            DrawContent(ctx, model, locked);
        }

        Gui.EndChild();
        _lastFolder = model.Folder;
        DrawFooter(model);
        DrawDialogs(ctx, model);
        Ui.End();
    }

    // ---- The bar at the top ------------------------------------------------------------------------------------------------------------

    private static void DrawToolbar(AssetBrowserModel model, EditorIcons? icons, bool locked)
    {
        if (IconUi.SmallButton(icons, IconId.Up, "Up") && model.CanGoUp)
        {
            _ = model.GoUp();
        }

        foreach (Breadcrumb crumb in model.Breadcrumbs)
        {
            Gui.SameLine();
            if (Gui.SmallButton(crumb.Label + "##crumb" + crumb.Folder))
            {
                _ = model.Navigate(crumb.Folder);
            }
        }

        Gui.SameLine();
        Gui.Disabled(locked, () =>
        {
            if (IconUi.SmallButton(icons, IconId.New, "New"))
            {
                Gui.OpenPopup("assets_new");
            }
        });
        if (Gui.BeginPopup("assets_new"))
        {
            DrawNewMenu(model, icons);
            Gui.EndPopup();
        }

        ImGui.SetNextItemWidth(Gui.Scaled(150));
        string filter = model.Filter;
        if (Gui.InputText("##assetfilter", ref filter))
        {
            model.Filter = filter;
        }

        Gui.SameLine();
        int sort = (int)model.Sort;
        ImGui.SetNextItemWidth(Gui.Scaled(80));
        if (Ui.Combo("##assetsort", ref sort, "Name", "Kind", "Size"))
        {
            model.Sort = (BrowserSort)sort;
        }

        Gui.SameLine();
        bool descending = model.Descending;
        if (Gui.Checkbox("Reverse", ref descending))
        {
            model.Descending = descending;
        }

        Gui.SameLine();
        bool list = model.View == BrowserView.List;
        if (IconUi.SmallButton(icons, list ? IconId.GridView : IconId.ListView, list ? "Grid" : "List"))
        {
            list = !list; // the button shows the view it switches to
            model.View = list ? BrowserView.List : BrowserView.Grid;
        }

        if (!list)
        {
            Gui.SameLine();
            float tile = model.TileSize;
            ImGui.SetNextItemWidth(Gui.Scaled(90));
            if (Ui.SliderFloat("##assettile", ref tile, AssetBrowserModel.MinTile, AssetBrowserModel.MaxTile, "%.0f"))
            {
                model.TileSize = tile;
            }
        }
    }

    /// <summary>The New menu: a folder, then one entry for each kind of document the engine can start from nothing; a kind that needs something to point at and has none is greyed with the reason.</summary>
    private static void DrawNewMenu(AssetBrowserModel model, EditorIcons? icons)
    {
        if (IconUi.MenuItem(icons, IconId.NewFolder, "Folder"))
        {
            _ = model.BeginNewFolder();
        }

        Ui.Separator();
        foreach (AssetTemplate template in AssetTemplates.All)
        {
            string? reason = model.UnavailableReason(template);
            IReadOnlyList<TemplateOption> options = template.NeedsOption ? model.OptionsOf(template) : [];
            if (options.Count > 1)
            {
                if (IconUi.BeginMenu(icons, EditorIcons.ForFormat(template.Format), template.Label + "..."))
                {
                    foreach (TemplateOption option in options)
                    {
                        if (IconUi.MenuItem(icons, EditorIcons.ForFormat(template.Format), option.Label))
                        {
                            _ = model.BeginNew(template, option);
                        }
                    }

                    Gui.EndMenu();
                }
            }
            else
            {
                if (IconUi.MenuItem(icons, EditorIcons.ForFormat(template.Format), template.Label + "...", null, reason is null))
                {
                    _ = model.BeginNew(template, options.Count == 1 ? options[0] : null);
                }

                if (reason is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    Gui.Tooltip(reason);
                }
            }
        }
    }

    // ---- The tree ----------------------------------------------------------------------------------------------------------------------

    private static string RootLabel(string root) => root == "res://" ? "Game" : root["mod://".Length..] + " (package)";

    /// <summary>
    /// The column of the folder tree: a child window whose right edge is dragged (ImGui remembers the width with the layout), at first wide enough for the names of the roots, and never so wide that the folder shown
    /// has no room. A deeper folder that is longer still is reached with the scroll bar.
    /// </summary>
    private static bool BeginTree(EditorIcons? icons, AssetBrowserModel model, float panel, float height)
    {
        float widest = 0f;
        foreach (string root in model.Roots)
        {
            widest = Math.Max(widest, IconUi.TextWidth(RootLabel(root)));
        }

        float icon = IconUi.Pick(icons, IconId.FileFolder, IconUi.TextPoints).IsAvailable ? IconUi.TextWidth(IconUi.Gap(IconUi.TextPoints)) : 0f;
        widest += ImGui.GetTreeNodeToLabelSpacing() + icon + (ImGui.GetStyle()->WindowPadding.X * 2f);
        float first = FormLayout.TreeWidth(widest, MinTreeWidth, panel);
        if (panel < MinTreeWidth + MinContentWidth)
        {
            // No room for both, as in the first frame of a new layout: the column takes its share under another ID, so that ImGui does not remember this width as the one that was chosen.
            fixed (byte* narrow = Utf8.ToZeroTerminated("##assettree_narrow"))
            {
                return ImGui.BeginChildStr(narrow, new ImVec2 { X = first, Y = height }, ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar);
            }
        }

        ImGui.SetNextWindowSizeConstraints(new ImVec2 { X = 80f, Y = height }, new ImVec2 { X = panel - MinContentWidth, Y = height }, null, null);
        fixed (byte* id = Utf8.ToZeroTerminated("##assettree"))
        {
            return ImGui.BeginChildStr(id, new ImVec2 { X = first, Y = height }, ImGuiChildFlags.Borders | ImGuiChildFlags.ResizeX, ImGuiWindowFlags.HorizontalScrollbar);
        }
    }

    private static void DrawTree(EditorIcons? icons, AssetBrowserModel model, string folder, string label, bool folderChanged)
    {
        IReadOnlyList<string> children = model.Subfolders(folder);
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (folder == model.Folder)
        {
            flags |= ImGuiTreeNodeFlags.Selected;
        }

        if (children.Count == 0)
        {
            flags |= ImGuiTreeNodeFlags.Leaf;
        }

        // When the folder shown changes (a click on a breadcrumb, a double click on a tile) the tree opens the way to it.
        if (folderChanged && children.Count > 0 && VfsPath.IsUnder(model.Folder, folder) && folder != model.Folder)
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        }

        // The picture says whether the node is open, which ImGui knows from last frame (a click changes it for the next one).
        bool wasOpen = children.Count > 0 && IsNodeOpen(label + "##tree" + folder);
        bool open = IconUi.TreeNode(icons, wasOpen ? IconId.FileFolderOpen : IconId.FileFolder, label + "##tree" + folder, flags);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && !ImGui.IsItemToggledOpen())
        {
            _ = model.Navigate(folder);
        }

        if (!model.Project.IsPlaying)
        {
            DropOnFolder(model, folder);
        }

        if (open)
        {
            foreach (string child in children)
            {
                DrawTree(icons, model, child, VfsPath.FileName(child), folderChanged);
            }

            Gui.TreePop();
        }
    }

    // The ID is the one IconUi.TreeNode makes from the same label.
    private static bool IsNodeOpen(string label)
    {
        fixed (byte* id = Utf8.ToZeroTerminated(IconUi.Compose("", label)))
        {
            return ImGui.ImGuiStorageGetInt(ImGui.GetStateStorage(), ImGui.GetIDStr(id), 0) != 0;
        }
    }

    // ---- The folder ----------------------------------------------------------------------------------------------------------------------

    private void DrawContent(EditorContext ctx, AssetBrowserModel model, bool locked)
    {
        _contentMin = Gui.CursorScreen;
        _ = model.ComputeStatuses(StatusesPerFrame);
        IReadOnlyList<BrowserEntry> rows = model.Entries;
        if (rows.Count == 0)
        {
            Ui.Text(model.Filter.Length > 0 ? "Nothing here matches the filter." : "This folder is empty. Right-click to make something, or drop files here.");
        }
        else if (model.View == BrowserView.List)
        {
            DrawList(ctx, model, rows, locked);
        }
        else
        {
            DrawGrid(ctx, model, rows, locked);
        }

        // Empty space: a click clears the selection, a right click makes something.
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.None) && !ImGui.IsAnyItemHovered() && Gui.MouseClicked(ImGuiMouseButton.Left))
        {
            model.ClearSelection();
        }

        if (Gui.BeginContextMenu(null, onItem: false))
        {
            Gui.Disabled(locked, () => DrawNewMenu(model, ctx.Icons));
            Gui.EndPopup();
        }

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !locked && ctx.Pressed("assets.rename", KeyContext.Assets) && model.Selected.Count == 1)
        {
            _ = model.BeginRename(model.Selected[0]);
        }

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !locked && ctx.Pressed("assets.delete", KeyContext.Assets))
        {
            _ = model.BeginDelete();
            _openDelete = model.PendingDelete is not null;
        }
    }

    private void DrawGrid(EditorContext ctx, AssetBrowserModel model, IReadOnlyList<BrowserEntry> rows, bool locked)
    {
        float tile = model.TileSize;
        float spacing = ImGui.GetStyle()->ItemSpacing.X;
        float labelHeight = ImGui.GetTextLineHeight() * 2f + 4f;
        int columns = Math.Max(1, (int)((Gui.Available.X + spacing) / (tile + spacing)));
        for (int i = 0; i < rows.Count; i++)
        {
            if (i % columns != 0)
            {
                Gui.SameLine(spacing);
            }

            BrowserEntry row = rows[i];
            Gui.PushId(row.Path);
            Vector2 origin = Gui.CursorScreen;
            var size = new Vector2(tile, tile + labelHeight);
            bool selected = model.IsSelected(row.Path);
            bool pressed = SelectableSized("##tile", selected, size);
            bool visible = ImGui.IsItemVisible(); // only what is on the screen asks for a thumbnail, in the order it is drawn: that is the order they are made in
            ImDrawList* draw = ImGui.GetWindowDrawList();
            ThumbnailPicture picture = visible && ctx.Thumbnails is { } thumbnails
                ? thumbnails.PictureOf(row.Path, AssetThumbnails.KindOf(row), row.Icon)
                : ThumbnailPicture.Placeholder(row.Icon);
            if (picture.IsPlaceholder && visible)
            {
                // No thumbnail (yet, or ever: a font, a sound, a script): the icon of the kind of file, a picture of the size of the tile.
                picture = AssetThumbnails.IconFor(row.Icon, ctx.Icons, tile - 12, IconUi.Density);
            }

            DrawPicture(draw, row, picture, origin + new Vector2(6, 4), new Vector2(tile - 12, tile - 12));
            DrawBadge(draw, model, row, origin + new Vector2(tile - 10, 8));
            DrawLabel(draw, row.Name, origin + new Vector2(3, tile - 4), tile - 6, labelHeight);
            Interact(ctx, model, row, pressed, locked);
            Gui.PopId();
        }
    }

    private void DrawList(EditorContext ctx, AssetBrowserModel model, IReadOnlyList<BrowserEntry> rows, bool locked)
    {
        if (!Ui.BeginTable("##assetlist", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Resizable))
        {
            return;
        }

        Ui.TableHeader("Name", "Kind", "Status", "Size");
        foreach (BrowserEntry row in rows)
        {
            Ui.Row();
            ImGui.TableNextColumn();
            Gui.PushId(row.Path);
            string indent = row.IsSubAsset ? "    " : "";
            bool pressed = IconUi.Selectable(ctx.Icons, EditorIcons.ForEntry(row), indent, row.Name + "##row", model.IsSelected(row.Path), ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowDoubleClick);
            Interact(ctx, model, row, pressed, locked);
            Gui.PopId();
            Ui.Cell(row.KindLabel);
            Ui.Cell(row.Kind == BrowserRowKind.File ? AssetBrowserModel.StatusText(model.StatusOf(row.Path)) : "");
            Ui.Cell(row.Kind == BrowserRowKind.File || row.IsSubAsset ? SizeText(row.Size) : "");
        }

        Ui.EndTable();
    }

    // What a click, a drag and a right click on a row do: the same in the grid and the list.
    private void Interact(EditorContext ctx, AssetBrowserModel model, BrowserEntry row, bool pressed, bool locked)
    {
        if (pressed)
        {
            if (ImGui.IsMouseDoubleClickedNil(ImGuiMouseButton.Left))
            {
                _ = model.Open(row.Path, ctx.OpenHandlers);
                _lastClicked = null;
            }
            else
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
        }

        if (row.Path == _scrollTo)
        {
            ImGui.SetScrollHereY(0.5f);
            _scrollTo = null;
        }

        if (Gui.BeginDragSource())
        {
            BrowserDrag drag = model.DragOf(row.Path);
            Gui.PayloadText(drag.Type, drag.Text);
            Ui.Text(drag.Paths.Count > 1 ? $"{drag.Paths.Count} assets" : row.Name);
            Gui.EndDragSource();
        }

        if (row.IsFolder && !locked)
        {
            DropOnFolder(model, row.Path);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None))
        {
            Gui.Tooltip(row.Path + (row.CanWrite || row.IsSubAsset ? "" : "\n(read-only)"));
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

    /// <summary>A drop of assets on the last item (a folder): the move of what was dragged into it, with the preview. A folder dropped on itself does nothing.</summary>
    private static void DropOnFolder(AssetBrowserModel model, string folder)
    {
        if (!Gui.BeginDropTarget())
        {
            return;
        }

        string? text = Gui.AcceptText(BrowserDrag.Many) ?? Gui.AcceptText(BrowserDrag.One);
        Gui.EndDropTarget();
        if (text is null)
        {
            return;
        }

        IReadOnlyList<string> paths = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(p => p != folder)];
        if (paths.Count > 0)
        {
            _ = model.BeginMoveInto(paths, folder);
        }
    }

    private void RowMenu(EditorContext ctx, AssetBrowserModel model, BrowserEntry row, bool locked)
    {
        if ((row.IsFolder || row.IsScene) && IconUi.MenuItem(ctx.Icons, row.IsFolder ? IconId.FolderOpen : IconId.Play, row.IsFolder ? "Open folder" : "Open scene", null, !locked || row.IsFolder))
        {
            _ = model.Open(row.Path);
        }

        if (model.HasSubAssets(row.Path) && IconUi.MenuItem(ctx.Icons, model.IsExpanded(row.Path) ? IconId.Hidden : IconId.Visible, model.IsExpanded(row.Path) ? "Hide sub-assets" : "Show sub-assets"))
        {
            model.SetExpanded(row.Path, !model.IsExpanded(row.Path));
        }

        if (row.Kind == BrowserRowKind.File && IconUi.MenuItem(ctx.Icons, IconId.Refresh, "Re-import", null, model.CanReimport(row.Path)))
        {
            _ = model.Reimport(row.Path);
        }

        Ui.Separator();
        if (IconUi.BeginMenu(ctx.Icons, IconId.New, "New", !locked))
        {
            DrawNewMenu(model, ctx.Icons);
            Gui.EndMenu();
        }

        bool movable = !locked && !row.IsSubAsset && row.CanWrite;
        string renameShortcut = ctx.Shortcut("assets.rename") ?? "";
        if (IconUi.MenuItem(ctx.Icons, IconId.Rename, "Rename...", renameShortcut.Length > 0 ? renameShortcut : null, movable))
        {
            _ = model.BeginRename(row.Path);
        }

        bool deletable = !locked && !row.IsSubAsset && row.CanWrite;
        string shortcut = ctx.Shortcut("assets.delete") ?? "";
        if (IconUi.MenuItem(ctx.Icons, IconId.Delete, "Delete...", shortcut.Length > 0 ? shortcut : null, deletable))
        {
            if (!model.IsSelected(row.Path))
            {
                model.Click(row.Path);
            }

            _ = model.BeginDelete();
            _openDelete = model.PendingDelete is not null;
        }
    }

    // ---- Drawing a tile ------------------------------------------------------------------------------------------------------------------

    private static bool SelectableSized(string label, bool selected, Vector2 size)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            return ImGui.SelectableBool(text, selected, ImGuiSelectableFlags.AllowDoubleClick, Gui.V(size));
        }
    }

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
            // The icon of the kind of file, as it is, in the middle of the tile (it has its own colors and no ground).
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
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(min + size), 0xFF262626, 4f, ImDrawFlags.None);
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

    private static void DrawBadge(ImDrawList* draw, AssetBrowserModel model, BrowserEntry row, Vector2 at)
    {
        if (row.Kind != BrowserRowKind.File)
        {
            return;
        }

        uint? color = model.StatusOf(row.Path) switch
        {
            AssetStatus.UpToDate => 0xFF50C878,
            AssetStatus.Stale => 0xFF30A0F0,
            AssetStatus.NotImported => 0xFF9A9A9A,
            _ => null,
        };
        if (color is { } fill)
        {
            ImGui.ImDrawListAddCircleFilled(draw, Gui.V(at), 4f, fill, 12);
        }

        if (!row.IsFolder && model.HasSubAssets(row.Path))
        {
            DrawText(draw, at + new Vector2(-12, 8), 0xFFDDDDDD, model.IsExpanded(row.Path) ? "-" : "+");
        }
    }

    private static void DrawLabel(ImDrawList* draw, string name, Vector2 at, float width, float height)
    {
        ImGui.ImDrawListPushClipRect(draw, Gui.V(at), Gui.V(at + new Vector2(width, height)), true);
        DrawText(draw, at, 0xFFE6E6E6, name);
        ImGui.ImDrawListPopClipRect(draw);
    }

    private static void DrawText(ImDrawList* draw, Vector2 at, uint color, string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), color, bytes, null);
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

    private static string SizeText(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB",
    };

    // ---- The bottom line ---------------------------------------------------------------------------------------------------------------

    private static void DrawFooter(AssetBrowserModel model)
    {
        int selected = model.Selected.Count;
        string selection = selected switch { 0 => "", 1 => model.Active ?? "", _ => $"{selected} selected" };
        if (model.Notice.Length > 0)
        {
            Ui.TextColored(new Vector4(1f, 0.82f, 0.4f, 1f), model.Notice);
        }
        else
        {
            Ui.Text(selection.Length > 0 ? selection : Plural.Of(model.Entries.Count(e => !e.IsSubAsset), "item"));
        }
    }

    // ---- Questions -----------------------------------------------------------------------------------------------------------------------

    private void DrawDialogs(EditorContext ctx, AssetBrowserModel model)
    {
        DrawPrompt(model);
        DrawDeleteDialog(ctx, model);
        DrawMoveDialog(model);
    }

    private void DrawPrompt(AssetBrowserModel model)
    {
        if (model.Prompt is { } asked && !ReferenceEquals(asked, _shownPrompt))
        {
            _shownPrompt = asked;
            _promptNeedsFocus = true;
            Gui.OpenPopup(PromptPopup);
        }

        if (!Modal((_shownPrompt?.Title ?? "") + PromptPopup))
        {
            if (_shownPrompt is not null && ReferenceEquals(model.Prompt, _shownPrompt))
            {
                model.CancelPrompt();    // closed with Escape or a click outside
            }

            _shownPrompt = null;
            return;
        }

        if (model.Prompt is not { } current)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        Ui.Text(current.Question);
        string text = current.Text;
        if (_promptNeedsFocus)
        {
            ImGui.SetKeyboardFocusHere(0);
            _promptNeedsFocus = false;
        }

        ImGui.SetNextItemWidth(Gui.Scaled(260));
        bool enter = Gui.InputText("##newname", ref text, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        current.Text = text;
        if (current.Suffix.Length > 0)
        {
            Gui.SameLine();
            Ui.Text(current.Suffix);
        }

        if (current.Kind == PromptKind.Rename && current.FileName.Length > 0 && current.Source is { } renamed && Path.GetExtension(renamed).Length > 0)
        {
            bool change = current.ChangeExtension;
            if (Gui.Checkbox("Change the extension too", ref change))
            {
                current.ChangeExtension = change;
            }
        }

        if (current.Warning is { } warning)
        {
            Ui.TextColored(new Vector4(1f, 0.82f, 0.4f, 1f), warning);
        }

        string? problem = current.Problem;
        if (problem is not null)
        {
            Ui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f), problem);
        }

        Gui.Disabled(problem is not null, () =>
        {
            if (Gui.Button(current.AcceptLabel) || (enter && problem is null))
            {
                _ = model.AcceptPrompt();
                Gui.ClosePopup();
            }
        });
        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelPrompt();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private void DrawDeleteDialog(EditorContext ctx, AssetBrowserModel model)
    {
        if (_openDelete)
        {
            _openDelete = false;
            Gui.OpenPopup(DeletePopup);
        }

        if (!Modal(DeletePopup))
        {
            if (model.PendingDelete is not null)
            {
                model.CancelDelete();    // closed with Escape or a click outside
            }

            return;
        }

        if (model.PendingDelete is not { } plan)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        if (plan.Refused.Count > 0)
        {
            Ui.Text("This cannot be deleted:");
            foreach (DeleteRefusal refusal in plan.Refused)
            {
                Ui.TextColored(new Vector4(1f, 0.55f, 0.45f, 1f), (refusal.Path.Length > 0 ? refusal.Path + ": " : "") + refusal.Reason);
            }

            if (Gui.Button("Close"))
            {
                model.CancelDelete();
                Gui.ClosePopup();
            }

            Gui.EndPopup();
            return;
        }

        Ui.Text(plan.Folders.Count == 0
            ? $"Delete {Plural.Of(plan.Files.Count, "file")} from the game?"
            : $"Delete {Plural.Of(plan.Files.Count, "file")} and {Plural.Of(plan.Folders.Count, "folder")} from the game?");
        if (Gui.BeginChild("##deletelist", Gui.Scaled(560, 120)))
        {
            foreach (string target in plan.Targets.Take(40))
            {
                Ui.Text(target);
            }

            if (plan.Targets.Count > 40)
            {
                Ui.Text($"... and {plan.Targets.Count - 40} more");
            }
        }

        Gui.EndChild();
        if (plan.Sidecars.Count > 0)
        {
            Ui.Text($"Their import settings go too ({plan.Sidecars.Count} {AssetFormats.Sidecar.Extension} file(s)).");
        }

        if (plan.Artifacts.Count > 0)
        {
            Ui.Text($"The importer removes {plan.Artifacts.Count} imported file(s) made from them.");
        }

        foreach (string warning in plan.Warnings)
        {
            Ui.TextColored(new Vector4(1f, 0.82f, 0.4f, 1f), warning);
        }

        DrawReferences(plan);
        Ui.TextColored(new Vector4(1f, 0.82f, 0.4f, 1f), "This cannot be undone.");
        if (Gui.Button(plan.References.Count > 0 ? "Delete anyway" : "Delete"))
        {
            _ = model.ConfirmDelete();
            Gui.ClosePopup();
        }

        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelDelete();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private static void DrawReferences(DeletePlan plan)
    {
        if (plan.References.Count == 0 && plan.NotChecked.Count == 0)
        {
            Ui.Text("Nothing in the game refers to them.");
            return;
        }

        if (plan.References.Count > 0)
        {
            Ui.TextColored(new Vector4(1f, 0.55f, 0.45f, 1f), $"{Plural.Of(plan.References.Count, "place")} {(plan.References.Count == 1 ? "refers" : "refer")} to them and will break:");
            if (Gui.BeginChild("##deleterefs", Gui.Scaled(560, 160)))
            {
                foreach (DeleteReference reference in plan.References.Take(200))
                {
                    string where = reference.Kind switch
                    {
                        ReferenceKind.Script => $"{reference.Document}, line {reference.Line}: a script mentions it (scripts are never rewritten)",
                        ReferenceKind.Manifest => $"{reference.Document}, line {reference.Line}: <{reference.Element} path=\"…\"> in a manifest",
                        ReferenceKind.Text => $"{reference.Document}, line {reference.Line}: text in <{reference.Element}>",
                        _ => $"{reference.Document}, line {reference.Line}: {reference.Element}.{reference.Attribute}",
                    };
                    Ui.Text(where + (plan.Targets.Count > 1 || plan.Files.Count > 1 ? "  -> " + VfsPath.FileName(reference.Target) : ""));
                }

                if (plan.References.Count > 200)
                {
                    Ui.Text($"... and {plan.References.Count - 200} more");
                }
            }

            Gui.EndChild();
        }

        foreach (string note in plan.NotChecked.Take(6))
        {
            Ui.TextColored(new Vector4(1f, 0.82f, 0.4f, 1f), note);
        }
    }

    // ---- The move dialog -------------------------------------------------------------------------------------------------------------

    private const int MoveRowsShown = 200;

    private void DrawMoveDialog(AssetBrowserModel model)
    {
        if (model.PendingMove is { } asked && !ReferenceEquals(asked, _shownMove))
        {
            _shownMove = asked;
            Gui.OpenPopup(MovePopup);
        }

        if (!Modal(MovePopup))
        {
            if (_shownMove is not null && ReferenceEquals(model.PendingMove, _shownMove))
            {
                model.CancelMove();    // closed with Escape or a click outside
            }

            _shownMove = null;
            return;
        }

        if (model.PendingMove is not { } dialog)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        if (!dialog.IsPrepared)
        {
            // Looking at every document of the game takes a while and blocks this thread: the dialog says so on this frame, and does it on the next.
            Ui.Text("Looking at every document of the game for what names these files...");
            if (_moveWorked)
            {
                _moveWorked = false;
                dialog.EnsurePrepared();
            }
            else
            {
                _moveWorked = true;
            }

            Gui.EndPopup();
            return;
        }

        MovePreview preview = dialog.Preview;
        var red = new Vector4(1f, 0.55f, 0.45f, 1f);
        var yellow = new Vector4(1f, 0.82f, 0.4f, 1f);
        if (preview.Refused.Count > 0)
        {
            Ui.Text("This cannot be moved:");
            foreach (MoveRefusal refusal in preview.Refused.Take(MoveRowsShown))
            {
                Ui.TextColored(red, (refusal.Path.Length > 0 ? refusal.Path + ": " : "") + refusal.Reason);
            }

            if (Gui.Button("Close"))
            {
                model.CancelMove();
                Gui.ClosePopup();
            }

            Gui.EndPopup();
            return;
        }

        Ui.Text(preview.Requested.Count == 1
            ? $"Move {preview.Requested[0].From}\nto {preview.Requested[0].To}?"
            : $"Move {preview.Requested.Count} items?");
        Ui.Text($"{Plural.Of(preview.FileCount, "file")} {(preview.FileCount == 1 ? "moves" : "move")}, with their import settings and imported files.");
        if (dialog.SavesOpenScene)
        {
            Ui.TextColored(yellow, "The open scene has unsaved changes. A move needs its file saved first, and clears its undo history afterwards; there is no way to discard the changes here.");
            bool save = dialog.SaveSceneConsent;
            if (Gui.Checkbox("Save the open scene first", ref save))
            {
                dialog.SaveSceneConsent = save;
            }
        }

        if (dialog.ReloadsOpenScene)
        {
            Ui.TextColored(yellow, "The open scene names these files: it is read again from its file afterwards, and its undo history is cleared.");
        }

        DrawMoveSection($"Changes ({preview.Changes.Count})", preview.Changes.Count > 0, () =>
        {
            foreach (MoveChange change in preview.Changes.Take(MoveRowsShown))
            {
                Ui.Text($"{change.Document}, line {change.Line}: {change.Element}.{change.Attribute}\n    {change.Old}\n -> {change.New}");
            }

            MoveMore(preview.Changes.Count);
        });
        DrawMoveSection($"Named by UID alone ({preview.UnchangedDocuments.Count})", preview.UnchangedDocuments.Count > 0, () =>
        {
            Ui.Text("These name a moved file by its UID only: nothing to rewrite, they follow it.");
            foreach (string document in preview.UnchangedDocuments.Take(MoveRowsShown))
            {
                Ui.Text(document);
            }

            MoveMore(preview.UnchangedDocuments.Count);
        });
        DrawMoveSection($"Scripts to check ({preview.ScriptMentions.Count})", preview.ScriptMentions.Count > 0, () =>
        {
            Ui.TextColored(yellow, "Scripts are never rewritten. These mention a file that moves:");
            foreach (MoveMention mention in preview.ScriptMentions.Take(MoveRowsShown))
            {
                Ui.Text($"{mention.Document}, line {mention.Line}: {mention.Text}");
            }

            MoveMore(preview.ScriptMentions.Count);
        });
        DrawMoveSection($"Cannot be rewritten ({preview.BlockingUnrewritable.Count})", preview.BlockingUnrewritable.Count > 0, () =>
        {
            Ui.TextColored(yellow, "These name a file that moves and will be wrong afterwards; edit them by hand:");
            foreach (MoveMention mention in preview.BlockingUnrewritable.Take(MoveRowsShown))
            {
                string where = mention.Attribute.Length > 0 ? $"<{mention.Element} {mention.Attribute}>" : $"the text of <{mention.Element}>";
                Ui.Text($"{mention.Document}, line {mention.Line}: {where} says {mention.Text}");
            }

            MoveMore(preview.BlockingUnrewritable.Count);
        });
        DrawMoveSection($"Offered in the project settings ({preview.ManifestOffers.Count})", preview.ManifestOffers.Count > 0, () =>
        {
            Ui.Text("The project settings will offer to update these after the move:");
            foreach (MoveMention mention in preview.ManifestOffers.Take(MoveRowsShown))
            {
                Ui.Text($"{mention.Document}, line {mention.Line}: <{mention.Element} {mention.Attribute}> says {mention.Text}");
            }

            MoveMore(preview.ManifestOffers.Count);
        });
        DrawMoveSection($"Skipped ({preview.Skipped.Count})", preview.Skipped.Count > 0, () =>
        {
            foreach (SkippedDocument skipped in preview.Skipped.Take(MoveRowsShown))
            {
                Ui.TextColored(skipped.Blocking ? red : yellow, $"{skipped.Document}: {skipped.Reason}{(skipped.Blocking ? " (its references will break)" : "")}");
            }

            MoveMore(preview.Skipped.Count);
        });
        DrawMoveSection($"Warnings ({preview.Warnings.Count})", preview.Warnings.Count > 0, () =>
        {
            foreach (string warning in preview.Warnings.Take(MoveRowsShown))
            {
                Ui.TextColored(yellow, warning);
            }

            MoveMore(preview.Warnings.Count);
        });

        if (dialog.Blocker is { } blocker)
        {
            Ui.TextColored(red, blocker);
        }

        if (preview.NeedsConsent)
        {
            bool consent = dialog.Consent;
            if (Gui.Checkbox("I understand these references will break", ref consent))
            {
                dialog.Consent = consent;
            }
        }

        Gui.Disabled(!dialog.CanApply, () =>
        {
            if (Gui.Button("Move"))
            {
                _ = model.ConfirmMove();
                if (model.PendingMove is null)
                {
                    Gui.ClosePopup();
                }
            }
        });
        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelMove();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private static void DrawMoveSection(string title, bool any, Action rows)
    {
        if (!any)
        {
            Ui.TextColored(new Vector4(0.6f, 0.6f, 0.6f, 1f), title);
            return;
        }

        if (Gui.TreeNode(title + "##move" + title, ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (Gui.BeginChild("##moverows" + title, Gui.Scaled(620, 130)))
            {
                rows();
            }

            Gui.EndChild();
            Gui.TreePop();
        }
    }

    private static void MoveMore(int count)
    {
        if (count > MoveRowsShown)
        {
            Ui.Text($"... and {count - MoveRowsShown} more");
        }
    }

    private static bool Modal(string title)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(title))
        {
            return ImGui.BeginPopupModal(name, null, ImGuiWindowFlags.AlwaysAutoResize);
        }
    }
}
