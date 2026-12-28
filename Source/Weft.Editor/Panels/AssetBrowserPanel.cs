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
    private const string PromptPopup = "###asset_prompt";   // the dialog's ID: its title says what it does (NamePrompt.Title)
    private const string DeletePopup = "Delete from the game";
    private const string MovePopup = "Rename or move";
    private const string ViewPopup = "assets_view";
    private const string KindPopup = "assets_kind";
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

        if (!Ui.Begin("Assets", Gui.PanelFlags))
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

        float footer = ImGui.GetFrameHeightWithSpacing();
        Vector2 available = Gui.Available;
        bool folderChanged = model.Folder != _lastFolder;
        _lastFolder = model.Folder;     // before the files are drawn: a folder opened by a click in them is seen as changed on the next frame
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
        DrawFooter(ctx.Icons, model);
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

    private static void DrawToolbar(EditorContext ctx, AssetBrowserModel model, bool locked)
    {
        EditorIcons? icons = ctx.Icons;
        ImGui.BeginDisabled(locked);
        if (EditorUi.ToolButton(icons, IconId.New, "asset_new", "Make a folder, a package or a file here", text: "New", menu: true))
        {
            Gui.OpenMenu(NewPopup);
        }

        ImGui.EndDisabled();
        if (Gui.BeginPopup(NewPopup))
        {
            DrawNewItems(model, icons);
            Gui.EndPopup();
        }

        EditorUi.ToolbarSeparator();
        if (Way(IconId.Back, "asset_back", "Back", ctx.Shortcut("assets.back"), model.CanGoBack))
        {
            _ = model.GoBack();
        }

        if (Way(IconId.Forward, "asset_forward", "Forward", ctx.Shortcut("assets.forward"), model.CanGoForward))
        {
            _ = model.GoForward();
        }

        if (Way(IconId.Up, "asset_up", "Up one folder", null, model.CanGoUp))
        {
            _ = model.GoUp();
        }

        // The path takes what the search and the choices at the right leave.
        string kind = model.Kind?.ToString() ?? "All kinds";
        float search = Math.Clamp(Gui.Available.X * 0.3f, Gui.Scaled(110f), Gui.Scaled(220f));
        float right = search + EditorUi.ToolButtonWidth(icons, IconId.Filter, kind, menu: true) + EditorUi.ToolButtonWidth(icons, IconId.Sort, null, menu: true) + Gui.Scaled(8f);
        float end = ImGui.GetCursorPosX() + Gui.Available.X;
        DrawBreadcrumbs(model, Math.Max(Gui.Scaled(40f), Gui.Available.X - right - Gui.Scaled(8f)));
        Gui.SameLine(0f);
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX() + Gui.Scaled(8f), end - right));
        DrawSearch(icons, model, search);
        Gui.SameLine(Gui.Scaled(4f));
        if (EditorUi.ToolButton(icons, IconId.Filter, "asset_kind", "Show one kind of file", active: model.Kind is not null, text: kind, menu: true))
        {
            Gui.OpenMenu(KindPopup);
        }

        if (Gui.BeginPopup(KindPopup))
        {
            if (Gui.MenuItem("All kinds", null, model.Kind is null))
            {
                model.Kind = null;
            }

            Ui.Separator();
            foreach ((BrowserKind one, BrowserIcon icon) in BrowserKinds.All)
            {
                if (IconUi.MenuItem(icons, IconCatalog.ForKind(icon), one.ToString(), selected: model.Kind == one))
                {
                    model.Kind = one;
                }
            }

            Gui.EndPopup();
        }

        Gui.SameLine(0f);
        if (EditorUi.ToolButton(icons, IconId.Sort, "asset_view", "The order of the files", menu: true))
        {
            Gui.OpenMenu(ViewPopup);
        }

        bool Way(IconId icon, string id, string name, string? shortcut, bool enabled)
        {
            ImGui.BeginDisabled(!enabled);
            bool pressed = EditorUi.ToolButton(icons, icon, id, name, shortcut);
            ImGui.EndDisabled();
            Gui.SameLine(0f);
            return pressed;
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
        float separator = Gui.Scaled(10f);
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
                Gui.SameLine(0f);
                Vector2 at = Gui.CursorScreen;
                float height = ImGui.GetFrameHeight();
                ImGui.Dummy(new ImVec2 { X = Gui.Scaled(10f), Y = height });
                EditorUi.PathArrow(ImGui.GetWindowDrawList(), at + new Vector2(Gui.Scaled(5f), height * 0.5f), EditorTheme.TextMuted);
            }

            if (i > first || first > 0)
            {
                Gui.SameLine(0f);
            }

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
    private static void DrawSearch(EditorIcons? icons, AssetBrowserModel model, float width)
    {
        string filter = model.Filter;
        if (EditorUi.SearchField(icons, "##assetfilter", ref filter, width, "Filter this folder"))
        {
            model.Filter = filter;
        }
    }

    /// <summary>What the files are sorted by, and the order.</summary>
    private static void DrawViewPopup(EditorIcons? icons, AssetBrowserModel model)
    {
        foreach ((BrowserSort sort, string label) in new[] { (BrowserSort.Name, "Name"), (BrowserSort.Kind, "Type"), (BrowserSort.Date, "Date modified"), (BrowserSort.Size, "Size") })
        {
            if (CheckedRow(icons, label, model.Sort == sort))
            {
                model.Sort = sort;
            }
        }

        Ui.Separator();
        bool descending = model.Descending;
        if (Gui.Checkbox("Reverse order", ref descending))
        {
            model.Descending = descending;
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

    /// <summary>The things New makes: a folder, a package (which asks for its name), then one entry for each kind of document the engine can start from nothing, in the order of <see cref="AssetTemplates.All"/>; a kind that needs something to point at and has none is greyed with the reason. Making one is at once: the file gets a default name that is edited on its tile.</summary>
    private static void DrawNewItems(AssetBrowserModel model, EditorIcons? icons)
    {
        if (IconUi.MenuItem(icons, IconId.NewFolder, "Folder"))
        {
            _ = model.CreateFolder();
        }

        if (IconUi.MenuItem(icons, IconId.NewFolder, "Package..."))
        {
            _ = model.BeginNewPackage();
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

        float icon = IconUi.Pick(icons, IconId.Folder, IconUi.TextPoints).IsAvailable ? IconUi.TextWidth(IconUi.Gap(IconUi.TextPoints)) : 0f;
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
        EditorTheme.PushRow(folder == model.Folder);
        bool open = IconUi.TreeNode(icons, wasOpen ? IconId.FolderOpen : IconId.Folder, label + "##tree" + folder, flags);
        EditorTheme.PopRow();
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

        // Ctrl and the wheel over the files change the size of the tiles (ImGui does not scroll while Ctrl is held).
        float wheel = ImGui.GetIONil()->MouseWheel;
        if (wheel != 0f && Gui.Ctrl && model.View == BrowserView.Grid && ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
        {
            model.TileSize += wheel * WheelTileStep;
        }

        IReadOnlyList<BrowserEntry> rows = model.Entries;
        if (rows.Count == 0)
        {
            Ui.Text(model.Filter.Length > 0 || model.Kind is not null ? "Nothing here passes the filter." : "This folder is empty. Right-click to make something, or drop files here.");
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

    // ---- The bottom bar: summary on the left, inline tile size slider + Grid/List toggle on the right ---------------------------------

    private static void DrawFooter(EditorIcons? icons, AssetBrowserModel model)
    {
        ImGui.AlignTextToFramePadding();
        EditorUi.Muted(model.Summary);
        if (model.Notice.Length > 0)
        {
            Gui.SameLine(Gui.Scaled(12f));
            Ui.Text(model.Notice); // a file that was renamed as well as one that could not be: not a warning by itself
        }

        bool grid = model.View == BrowserView.Grid;
        float slider = Gui.Scaled(100f);
        float button = EditorUi.ToolButtonWidth(icons, IconId.GridView, null);
        float width = (button * 2f) + slider + Gui.Scaled(6f);
        Gui.SameLine(0f);
        float x = ImGui.GetWindowWidth() - width - ImGui.GetStyle()->WindowPadding.X;
        if (x < ImGui.GetCursorPosX() + Gui.Scaled(12f))
        {
            ImGui.NewLine();
            return;
        }

        ImGui.SetCursorPosX(x);
        ImGui.BeginDisabled(!grid);
        double tile = model.TileSize;
        if (EditorUi.Slider("##footer_tile", ref tile, slider, AssetBrowserModel.MinTile, AssetBrowserModel.MaxTile))
        {
            model.TileSize = (float)tile;
        }

        ImGui.EndDisabled();
        Gui.Tooltip("The size of the pictures. Ctrl and the wheel over the files change it too");
        Gui.SameLine(Gui.Scaled(6f));
        if (EditorUi.ToolButton(icons, IconId.GridView, "footer_grid", "Pictures", active: grid))
        {
            model.View = BrowserView.Grid;
        }

        Gui.SameLine(0f);
        if (EditorUi.ToolButton(icons, IconId.ListView, "footer_list", "A list with dates and sizes", active: !grid))
        {
            model.View = BrowserView.List;
        }
    }
}
