using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// The files of the game, drawn: a toolbar (back, forward, up, the path as links that take dropped files, a search field and the view options), a folder tree on the left, and the folder shown as a grid of cards or a
/// list on the right, with a line of counts at the bottom. Everything it knows or decides is in <see cref="AssetBrowserModel"/> (tested without a window): this class only draws the model's rows, forwards clicks and keys to
/// it, and shows its dialogs (<see cref="AssetBrowserModel.Prompt"/>, <see cref="AssetBrowserModel.PendingDelete"/>).
/// <para>
/// A row is dragged out as an <c>ASSET</c> payload (one path) or <c>ASSETS</c> (the selection, one path a line): a model dropped on the viewport makes an entity, a path dropped on an asset field fills it, a path dropped on a
/// folder (a tile, the tree, a link of the path) moves it there. A double click enters a folder or opens a scene. A new file is made at once with a default name and its name is edited on its tile.
/// </para>
/// </summary>
public sealed unsafe partial class AssetBrowserPanel
{
    private const float MinTreeWidth = 170f;
    private const float MinContentWidth = 200f;
    private const int StatusesPerFrame = 24;
    private const string PromptPopup = "###asset_prompt";   // the dialog's ID: its title says what it does (NamePrompt.Title)
    private const string DeletePopup = "Delete from the game";
    private const string MovePopup = "Rename or move";
    private const string ViewPopup = "assets_view";
    private const string NewPopup = "assets_new";
    private const double SlowClickMin = 0.45, SlowClickMax = 1.6;
    private const float WheelTileStep = 8f;

    private NamePrompt? _shownPrompt;
    private bool _promptNeedsFocus;
    private bool _openDelete;
    private MoveDialogModel? _shownMove;
    private bool _moveWorked;
    private string? _lastClicked;
    private string? _doubleClicked;
    private double _lastClickTime;
    private double _now;
    private string _lastFolder = "";
    private string? _scrollTo;
    private Vector2 _contentMin;
    private NamePrompt? _inlineShown;         // the rename the field on a tile was last set up for
    private bool _inlineFocus;
    private bool _inlineActive;
    private bool _renameInModal;              // "Change extension...": the rename that is a dialog, not a field on the tile
    private Vector2 _clearRect0, _clearRect1; // where the clear button of the search field was drawn last frame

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

        if (model.TakeReveal() is { } scroll)
        {
            _scrollTo = scroll;     // a file just made or shown from elsewhere: the grid scrolls to it
        }

        if (model.Prompt is null)
        {
            _renameInModal = false;
        }

        bool locked = ctx.Project.IsPlaying;
        HandleHistoryInput(ctx, model);
        DrawToolbar(ctx, model, locked);
        ImGui.Spacing();

        float footer = ImGui.GetTextLineHeightWithSpacing() + 4f;
        Vector2 available = Gui.Available;
        bool folderChanged = model.Folder != _lastFolder;
        _lastFolder = model.Folder;     // before the files are drawn: a folder opened by a click in them is seen as changed on the next frame
        if (BeginTree(ctx.Icons, model, available.X, Math.Max(40f, available.Y - footer)))
        {
            ImGui.PushStyleColorVec4(ImGuiCol.Header, EditorTheme.TreeSelected);
            ImGui.PushStyleColorVec4(ImGuiCol.HeaderHovered, EditorTheme.TreeHovered);
            ImGui.PushStyleColorVec4(ImGuiCol.HeaderActive, EditorTheme.TreeSelected);
            foreach (string root in model.Roots)
            {
                DrawTree(ctx.Icons, model, root, RootLabel(root), folderChanged);
            }

            ImGui.PopStyleColor(3);
        }

        Gui.EndChild();
        Gui.SameLine();
        if (Gui.BeginChild("##assetcontent", new Vector2(0, Math.Max(40f, available.Y - footer))))
        {
            DrawContent(ctx, model, locked);
        }

        Gui.EndChild();
        DrawFooter(model);
        DrawDialogs(ctx, model);
        Ui.End();
    }

    // Back and forward from the mouse's side buttons while the pointer is over the panel, and from the keyboard while it has the focus.
    private static void HandleHistoryInput(EditorContext ctx, AssetBrowserModel model)
    {
        bool typing = ImGui.GetIONil()->WantTextInput;
        bool hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
        bool focused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        if (hovered && ImGui.IsMouseClickedBool((ImGuiMouseButton)3, false))
        {
            _ = model.GoBack();
        }
        else if (hovered && ImGui.IsMouseClickedBool((ImGuiMouseButton)4, false))
        {
            _ = model.GoForward();
        }
        else if (focused && !typing && ctx.Pressed("assets.back", KeyContext.Assets))
        {
            _ = model.GoBack();
            ImGui.SetNavCursorVisible(false);      // Alt also starts keyboard navigation of the window, whose rectangle a mouse user does not want
        }
        else if (focused && !typing && ctx.Pressed("assets.forward", KeyContext.Assets))
        {
            _ = model.GoForward();
            ImGui.SetNavCursorVisible(false);
        }
    }

    // ---- The bar at the top ------------------------------------------------------------------------------------------------------------

    private void DrawToolbar(EditorContext ctx, AssetBrowserModel model, bool locked)
    {
        EditorIcons? icons = ctx.Icons;
        ImGuiStyle* style = ImGui.GetStyle();
        ImGui.BeginDisabled(!model.CanGoBack);
        if (IconUi.IconButton(icons, IconId.Back, "asset_back", "Back", ctx.Shortcut("assets.back")))
        {
            _ = model.GoBack();
        }

        ImGui.EndDisabled();
        Gui.SameLine();
        ImGui.BeginDisabled(!model.CanGoForward);
        if (IconUi.IconButton(icons, IconId.Forward, "asset_forward", "Forward", ctx.Shortcut("assets.forward")))
        {
            _ = model.GoForward();
        }

        ImGui.EndDisabled();
        Gui.SameLine();
        ImGui.BeginDisabled(!model.CanGoUp);
        if (IconUi.IconButton(icons, IconId.Up, "asset_up", "Up one folder"))
        {
            _ = model.GoUp();
        }

        ImGui.EndDisabled();
        Gui.SameLine(style->ItemSpacing.X * 2f);

        float button = ImGui.GetFrameHeight() + 6f;
        float searchMin = Gui.Scaled(150f);
        float reserved = (button * 2f) + searchMin + (style->ItemSpacing.X * 4f);
        IconUi.Inline(icons, IconId.FileFolderOpen, field: true);
        DrawBreadcrumbs(model, Math.Max(40f, Gui.Available.X - reserved));

        Gui.SameLine();
        ImGui.BeginDisabled(locked);
        if (IconUi.IconButton(icons, IconId.New, "asset_new", "New"))
        {
            Gui.OpenPopup(NewPopup);
        }

        ImGui.EndDisabled();
        if (Gui.BeginPopup(NewPopup))
        {
            DrawNewItems(model, icons);
            Gui.EndPopup();
        }

        Gui.SameLine();
        DrawSearch(icons, model, Math.Max(searchMin, Gui.Available.X - button - style->ItemSpacing.X));
        Gui.SameLine();
        if (IconUi.IconButton(icons, IconId.Preferences, "asset_view", "View options: sort, grid or list, tile size"))
        {
            Gui.OpenPopup(ViewPopup);
        }

        if (Gui.BeginPopup(ViewPopup))
        {
            DrawViewPopup(icons, model);
            Gui.EndPopup();
        }
    }

    /// <summary>The path as links: each one opens its folder, and takes what is dropped on it (a move into that folder). A path too long for the room starts with an ellipsis that goes to the folder above the first link shown.</summary>
    private static void DrawBreadcrumbs(AssetBrowserModel model, float room)
    {
        IReadOnlyList<Breadcrumb> crumbs = model.Breadcrumbs;
        ImGuiStyle* style = ImGui.GetStyle();
        float separator = IconUi.TextWidth("/") + (style->ItemSpacing.X * 2f);
        float Width(int i) => IconUi.TextWidth(AssetBrowserModel.DisplayName(crumbs[i].Folder)) + (style->FramePadding.X * 2f) + separator;
        int first = 0;
        float total = 0f;
        for (int i = 0; i < crumbs.Count; i++)
        {
            total += Width(i);
        }

        while (first < crumbs.Count - 1 && total > room)
        {
            total -= Width(first++);
        }

        bool locked = model.Project.IsPlaying;
        if (first > 0)
        {
            if (FlatButton("...##crumb_more", muted: true))
            {
                _ = model.Navigate(crumbs[first - 1].Folder);
            }

            Gui.Tooltip(crumbs[first - 1].Folder);
            Crumbs(model, crumbs, first, locked);
            return;
        }

        Crumbs(model, crumbs, 0, locked);
    }

    private static void Crumbs(AssetBrowserModel model, IReadOnlyList<Breadcrumb> crumbs, int first, bool locked)
    {
        for (int i = first; i < crumbs.Count; i++)
        {
            if (i > first || first > 0)
            {
                Gui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
                Ui.Text("/");
                ImGui.PopStyleColor(1);
            }

            Gui.SameLine();
            Breadcrumb crumb = crumbs[i];
            if (FlatButton(AssetBrowserModel.DisplayName(crumb.Folder) + "##crumb" + crumb.Folder, muted: i < crumbs.Count - 1))
            {
                _ = model.Navigate(crumb.Folder);
            }

            if (!locked)
            {
                DropOnFolder(model, crumb.Folder);
            }
        }
    }

    // A button that is only its text until the pointer is over it.
    private static bool FlatButton(string label, bool muted)
    {
        ImGui.PushStyleColorVec4(ImGuiCol.Button, default);
        ImGui.PushStyleVarFloat(ImGuiStyleVar.FrameBorderSize, 0f);
        if (muted)
        {
            ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
        }

        bool pressed = Gui.Button(label);
        ImGui.PopStyleColor(muted ? 2 : 1);
        ImGui.PopStyleVar(1);
        return pressed;
    }

    /// <summary>The search field: a magnifier at its left, a hint, and a cross at its right that clears it.</summary>
    private void DrawSearch(EditorIcons? icons, AssetBrowserModel model, float width)
    {
        ImGuiStyle* style = ImGui.GetStyle();
        float points = IconUi.TextPoints;
        string filter = model.Filter;
        if (filter.Length > 0 && ImGui.IsMouseHoveringRect(Gui.V(_clearRect0), Gui.V(_clearRect1), true) && Gui.MouseClicked(ImGuiMouseButton.Left))
        {
            model.Filter = "";
            filter = "";
        }

        ImGui.PushStyleVarVec2(ImGuiStyleVar.FramePadding, new ImVec2 { X = (style->FramePadding.X * 2f) + points, Y = style->FramePadding.Y });
        ImGui.SetNextItemWidth(width);
        if (Gui.InputText("##assetfilter", ref filter, hint: "Search..."))
        {
            model.Filter = filter;
        }

        ImGui.PopStyleVar(1);
        Vector2 min = Gui.N(ImGui.GetItemRectMin());
        Vector2 max = Gui.N(ImGui.GetItemRectMax());
        ImDrawList* draw = ImGui.GetWindowDrawList();
        float y = min.Y + (((max.Y - min.Y) - points) * 0.5f);
        IconUi.Draw(draw, IconUi.Pick(icons, IconId.Search, points), new Vector2(min.X + style->FramePadding.X, y), points, EditorTheme.TextMuted);
        if (filter.Length > 0)
        {
            _clearRect0 = new Vector2(max.X - points - (style->FramePadding.X * 2f), min.Y);
            _clearRect1 = max;
            bool over = ImGui.IsMouseHoveringRect(Gui.V(_clearRect0), Gui.V(_clearRect1), true);
            IconUi.Draw(draw, IconUi.Pick(icons, IconId.Close, points), new Vector2(max.X - points - style->FramePadding.X, y), points, over ? IconUi.TextTint : EditorTheme.TextMuted);
        }
        else
        {
            _clearRect0 = _clearRect1 = default;
        }
    }

    /// <summary>The view options: what the files are sorted by, the order, grid or list, and the size of a tile.</summary>
    private static void DrawViewPopup(EditorIcons? icons, AssetBrowserModel model)
    {
        Gui.SeparatorText("Sort by");
        foreach ((BrowserSort sort, string label) in new[] { (BrowserSort.Name, "Name"), (BrowserSort.Kind, "Type"), (BrowserSort.Date, "Date modified"), (BrowserSort.Size, "Size") })
        {
            if (CheckedRow(icons, label, model.Sort == sort))
            {
                model.Sort = sort;
            }
        }

        bool descending = model.Descending;
        if (Gui.Checkbox("Reverse order", ref descending))
        {
            model.Descending = descending;
        }

        Gui.SeparatorText("View");
        if (CheckedRow(icons, "Grid", model.View == BrowserView.Grid))
        {
            model.View = BrowserView.Grid;
        }

        if (CheckedRow(icons, "List", model.View == BrowserView.List))
        {
            model.View = BrowserView.List;
        }

        if (model.View == BrowserView.Grid)
        {
            Gui.SeparatorText("Tile size");
            float tile = model.TileSize;
            ImGui.SetNextItemWidth(Gui.Scaled(160f));
            if (Ui.SliderFloat("##assettile", ref tile, AssetBrowserModel.MinTile, AssetBrowserModel.MaxTile, ""))
            {
                model.TileSize = tile;
            }

            Gui.SameLine();
            Ui.Text($"{(int)model.TileSize}");
            ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
            Ui.Text("Ctrl and the wheel over the files also do this.");
            ImGui.PopStyleColor(1);
        }
    }

    // A row of a choice in a popup that stays open: a check mark before the one that is chosen.
    private static bool CheckedRow(EditorIcons? icons, string label, bool chosen)
    {
        float points = IconUi.TextPoints;
        Vector2 at = Gui.CursorScreen;
        bool pressed = Gui.Selectable(IconUi.Gap(points) + label + "##view_" + label, chosen, ImGuiSelectableFlags.NoAutoClosePopups);
        if (chosen)
        {
            IconUi.Draw(ImGui.GetWindowDrawList(), IconUi.Pick(icons, IconId.Check, points), at, points, IconUi.TextTint);
        }

        return pressed;
    }

    /// <summary>The things New makes: a folder, then one entry for each kind of document the engine can start from nothing, in the order of <see cref="AssetTemplates.All"/>; a kind that needs something to point at and has none is greyed with the reason. Making one is at once: the file gets a default name that is edited on its tile.</summary>
    private static void DrawNewItems(AssetBrowserModel model, EditorIcons? icons)
    {
        if (IconUi.MenuItem(icons, IconId.NewFolder, "Folder"))
        {
            _ = model.CreateFolder();
        }

        Ui.Separator();
        foreach (AssetTemplate template in AssetTemplates.All)
        {
            string? reason = model.UnavailableReason(template);
            IReadOnlyList<TemplateOption> options = template.NeedsOption ? model.OptionsOf(template) : [];
            IconId icon = EditorIcons.ForFormat(template.Format);
            if (options.Count > 1)
            {
                if (IconUi.BeginMenu(icons, icon, template.Label))
                {
                    foreach (TemplateOption option in options)
                    {
                        if (IconUi.MenuItem(icons, icon, option.Label))
                        {
                            _ = model.Create(template, option);
                        }
                    }

                    Gui.EndMenu();
                }
            }
            else
            {
                if (IconUi.MenuItem(icons, icon, template.Label, null, reason is null))
                {
                    _ = model.Create(template, options.Count == 1 ? options[0] : null);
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
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanFullWidth;
        if (folder == model.Folder)
        {
            flags |= ImGuiTreeNodeFlags.Selected;
        }

        if (children.Count == 0)
        {
            flags |= ImGuiTreeNodeFlags.Leaf;
        }

        // When the folder shown changes (a click on a link of the path, a double click on a tile) the tree opens the way to it.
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

        // Ctrl and the wheel over the files change the size of the tiles (ImGui does not scroll while Ctrl is held).
        float wheel = ImGui.GetIONil()->MouseWheel;
        if (wheel != 0f && Gui.Ctrl && model.View == BrowserView.Grid && ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
        {
            model.TileSize += wheel * WheelTileStep;
        }

        IReadOnlyList<BrowserEntry> rows = model.Entries;
        if (rows.Count == 0)
        {
            Ui.Text(model.Filter.Length > 0 ? "Nothing here matches the search." : "This folder is empty. Right-click to make something, or drop files here.");
        }
        else if (model.View == BrowserView.List)
        {
            DrawList(ctx, model, rows, locked);
        }
        else
        {
            DrawGrid(ctx, model, rows, locked);
        }

        if (!Gui.MouseDown(ImGuiMouseButton.Left))
        {
            _doubleClicked = null;     // the double click is over (its release was read above)
        }

        // Empty space: a click clears the selection, a right click makes something.
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.None) && !ImGui.IsAnyItemHovered() && Gui.MouseClicked(ImGuiMouseButton.Left))
        {
            model.ClearSelection();
        }

        if (Gui.BeginContextMenu(null, onItem: false))
        {
            SpaceMenu(ctx, model, locked);
            Gui.EndPopup();
        }

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !locked && model.Prompt is null && ctx.Pressed("assets.rename", KeyContext.Assets) && model.Selected.Count == 1)
        {
            _ = model.BeginRename(model.Selected[0]);
        }

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !locked && model.Prompt is null && ctx.Pressed("assets.delete", KeyContext.Assets))
        {
            _ = model.BeginDelete();
            _openDelete = model.PendingDelete is not null;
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

        IReadOnlyList<string> paths = [.. System.Linq.Enumerable.Where(text.Split('\n', StringSplitOptions.RemoveEmptyEntries), p => p != folder)];
        if (paths.Count > 0)
        {
            _ = model.BeginMoveInto(paths, folder);
        }
    }

    // ---- The bottom line ---------------------------------------------------------------------------------------------------------------

    private static void DrawFooter(AssetBrowserModel model)
    {
        Ui.Text(model.Summary);
        if (model.Notice.Length > 0)
        {
            Gui.SameLine(Gui.Scaled(16f));
            Ui.TextColored(new Vector4(1f, 0.82f, 0.4f, 1f), model.Notice);
        }
    }
}
