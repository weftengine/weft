using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Native.CImGui;
using Weft.Reflection;

namespace Weft.Editor.Panels;

/// <summary>
/// The scene as a tree: select (click, Ctrl-click to toggle, Shift-click for a range, drag a box on the empty space), rename, create, duplicate, delete, and drag the selected entities onto another to
/// make them children (or onto the empty space below to make them roots). Selecting happens when the button is let go (<c>SelectOnClickRelease</c>): pressing a row and dragging carries that row, selected or not, without
/// changing the selection first. ImGui's multi-select does the clicking and the box; what it asks for is applied to the project's selection by
/// <see cref="SelectionRequests"/>, against the list of nodes that are visible (a collapsed branch is skipped by a range).
/// </summary>
public sealed unsafe class HierarchyPanel
{
    private Entity? _renaming;
    private string _renameText = "";
    private bool _focusRename;
    private readonly List<Row> _rows = [];    // the rows of this frame, top to bottom: every node that is not under a closed one
    private readonly Stack<Row> _pending = new();
    private readonly HashSet<Entity> _closed = [];
    private List<Entity> _visible = [];       // the entities of the rows: what a multi-select request's item indexes mean
    private List<Entity> _drawnBefore = [];   // and last frame's, which the requests ImGui makes at the start of a frame refer to
    private Entity? _dragged;
    private Entity? _clicked;
    private Entity? _markHeld;                // the row whose eye or lock button is being held down
    private World? _lastWorld;
    private Action? _afterTree;               // what a menu item or a drop asked for: the rows are drawn from lists read before, so the world changes only once they are all drawn
    private string _filter = "";
    private HashSet<Entity>? _found;          // the entities the filter is about; null while there is none
    private int _count;                       // the entities of the scene, counted now and then
    private int _counted = -1000;             // the frame they were counted in
    private World? _countedWorld;             // and the world: a prefab that opens is another one

    public void Draw(EditorContext ctx)
    {
        if (!Ui.Begin("Hierarchy", Gui.PanelFlags))
        {
            Ui.End();
            return;
        }

        EditorProject project = ctx.Project;
        bool locked = project.IsPlaying;

        PrefabBreadcrumb.Draw(ctx, "hierarchy_crumb");
        World world = project.World;
        if (!ReferenceEquals(_lastWorld, world))
        {
            _lastWorld = world;
            _renaming = null;
            _renameText = "";
            _drawnBefore.Clear();
            _closed.Clear();
            _markHeld = null;
        }

        // Alt+Up and Alt+Down move the selection among its siblings. ImGui reads the arrow as keyboard navigation too, which would move the selection to the row above or below: that is called off. It is done
        // before the rows are drawn, so that they are drawn as the move left them.
        if (!locked && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && project.Selection is not null)
        {
            bool up = ctx.Pressed("entity.move_up", KeyContext.Hierarchy);
            if (up || ctx.Pressed("entity.move_down", KeyContext.Hierarchy))
            {
                ImGui.NavMoveRequestCancel();
                if (!project.MoveSelection(up ? -1 : 1, out string? refusal) && refusal is not null)
                {
                    ctx.Message = refusal;
                }
            }
        }

        Selection selection = project.Selected;
        DrawBar(ctx, world, locked);
        float status = ImGui.GetTextLineHeightWithSpacing();
        ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2 { X = Gui.Scaled(2f), Y = Gui.Scaled(3f) });
        bool list = Gui.BeginChild("##tree", new Vector2(0f, -status), ImGuiChildFlags.Borders, ImGuiWindowFlags.None);
        ImGui.PopStyleVar(1);
        if (list)
        {
            DrawTree(ctx, world, locked);
        }

        Gui.EndChild();
        DrawCount(world, selection);

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !locked && project.Selection is { } selected)
        {
            if (ctx.Pressed("edit.delete", KeyContext.Hierarchy))
            {
                project.Delete(selection.TopLevel());
            }
            else if (ctx.Pressed("entity.rename", KeyContext.Hierarchy))
            {
                BeginRename(world, selected);
            }
            else if (ctx.Pressed("view.frame", KeyContext.Viewport))
            {
                ctx.FrameSelection();     // the key that the menu of a row shows
            }
        }

        _afterTree?.Invoke();
        _afterTree = null;

        Ui.End();
    }

    private void DrawBar(EditorContext ctx, World world, bool locked)
    {
        Gui.Disabled(locked, () =>
        {
            if (EditorUi.ToolButton(ctx.Icons, IconId.New, "hier_create", "Create an entity", menu: true))
            {
                Gui.OpenMenu("create_root");
            }

            if (Gui.BeginPopup("create_root"))
            {
                CreateMenu(ctx.Icons, ctx.Project, default)?.Invoke();
                Gui.EndPopup();
            }
        });

        Gui.SameLine(Gui.Scaled(4f));
        float side = EditorUi.ToolButtonWidth(ctx.Icons, IconId.ExpandAll, null);
        _ = EditorUi.SearchField(ctx.Icons, "##hier_filter", ref _filter, MathF.Max(Gui.Scaled(60f), Gui.Available.X - (side * 2f) - Gui.Scaled(4f)), "Filter: a name, or t:light");
        Gui.Tooltip("Words of the name. t:light finds what has a component with that name");
        Gui.SameLine(Gui.Scaled(4f));
        if (EditorUi.ToolButton(ctx.Icons, IconId.ExpandAll, "hier_open", "Open every branch"))
        {
            _closed.Clear();
        }

        Gui.SameLine(0f);
        if (EditorUi.ToolButton(ctx.Icons, IconId.CollapseAll, "hier_close", "Close every branch"))
        {
            CollapseAll(world);
        }
    }

    // The line under the tree: how many entities there are, whatever is open, and how many of them are selected or found.
    private void DrawCount(World world, Selection selection)
    {
        int frame = ImGui.GetFrameCount();
        if (frame - _counted > 20 || frame < _counted || !ReferenceEquals(world, _countedWorld))
        {
            _count = world.UserEntities().Count;
            _counted = frame;
            _countedWorld = world;
        }

        string text = Plural.Of(_count, "entity", "entities");
        text += _found is { } found ? $", {found.Count} found" : "";
        text += selection.Count > 0 ? $", {selection.Count} selected" : "";
        EditorUi.Muted(text);
    }

    private void DrawTree(EditorContext ctx, World world, bool locked)
    {
        Selection selection = ctx.Project.Selected;
        ImGuiMultiSelectIO* io = ImGui.BeginMultiSelect(ImGuiMultiSelectFlags.BoxSelect1d | ImGuiMultiSelectFlags.SelectOnClickRelease | ImGuiMultiSelectFlags.ClearOnEscape | ImGuiMultiSelectFlags.ClearOnClickVoid, selection.Count, _drawnBefore.Count);
        ApplyRequests(io, selection, _drawnBefore);
        ListRows(world);
        _clicked = null;
        _afterTree = null;

        // ImGui draws the keyboard cursor on the focused row of a multi-select whatever the mouse does (it is how it shows the last row clicked); only a person who navigates with the keyboard gets to see it.
        bool hideCursor = !Gui.KeyboardNavigation;
        if (hideCursor)
        {
            ImGui.PushStyleColorVec4(ImGuiCol.NavCursor, new ImVec4());
        }

        DrawRows(ctx, locked, (int)io->RangeSrcItem);

        if (hideCursor)
        {
            ImGui.PopStyleColor(1);
        }

        if (!locked)
        {
            EmptyMenu(ctx);
        }

        io = ImGui.EndMultiSelect();
        ApplyRequests(io, selection, _visible);
        if (_clicked is { } clicked)
        {
            selection.SetActive(clicked);
        }

        (_visible, _drawnBefore) = (_drawnBefore, _visible);

        // Empty space: a drop here makes the dragged entities roots, a click clears the selection (the multi-select does), a drag draws the selection box, a right click creates.
        EmptySpace(ctx, locked);
    }

    /// <summary>
    /// Translates what ImGui's multi-select asked for (select all or none, select or deselect a range of items) into <see cref="SelectionRequest"/>s and applies them. <paramref name="visible"/> is the list the
    /// item indexes were numbered from.
    /// </summary>
    private static void ApplyRequests(ImGuiMultiSelectIO* io, Selection selection, IReadOnlyList<Entity> visible)
    {
        var requests = new List<SelectionRequest>(io->Requests.Size);
        for (int i = 0; i < io->Requests.Size; i++)
        {
            ImGuiSelectionRequest request = io->Requests.Data[i];
            bool selected = request.Selected == true;
            if (request.Type == ImGuiSelectionRequestType.SetAll)
            {
                requests.Add(SelectionRequest.SetAll(selected));
            }
            else if (request.Type == ImGuiSelectionRequestType.SetRange)
            {
                requests.Add(SelectionRequest.SetRange(selected, (int)request.RangeFirstItem, (int)request.RangeLastItem, request.RangeDirection));
            }
        }

        SelectionRequests.Apply(selection, visible, requests);
    }

    /// <summary>The entities a drag carries: one under "ENTITY", several under "ENTITIES" (their ids in a row). Null when it carries none. <paramref name="dropped"/> says whether they were let go here or only hover.</summary>
    internal static List<Entity>? PeekEntities(out bool dropped)
    {
        if (Gui.PeekPayload("ENTITY", out dropped) is { Length: 8 } one)
        {
            return [new Entity(BitConverter.ToUInt64(one))];
        }

        if (Gui.PeekPayload("ENTITIES", out dropped) is { } bytes)
        {
            var entities = new List<Entity>(bytes.Length / 8);
            for (int i = 0; i + 8 <= bytes.Length; i += 8)
            {
                entities.Add(new Entity(BitConverter.ToUInt64(bytes, i)));
            }

            return entities;
        }

        return null;
    }

    /// <summary>Where on a row a drag is: in its upper quarter it goes before the row, in its lower quarter after it, and in between it becomes a child of it.</summary>
    private enum DropZone
    {
        Before,
        Onto,
        After,
    }

    private static DropZone ZoneOf(float top, float bottom, float mouseY)
    {
        float t = bottom > top ? (mouseY - top) / (bottom - top) : 0.5f;
        return t < 0.25f ? DropZone.Before : t > 0.75f ? DropZone.After : DropZone.Onto;
    }

    // What a drop on a row of the hierarchy means, as the place it names: the parent and the child it goes before (none: last). "After" a row that shows its children is before the first of them: it
    // goes in as the first child, which is where it is drawn; after a row that does not it goes before the sibling that follows.
    private static (Entity Parent, Entity Before) PlaceOf(World world, Entity row, DropZone zone, List<Entity> children, bool showsChildren)
    {
        Entity parent = world.GetParent(row);
        switch (zone)
        {
            case DropZone.Before:
                return (parent, row);
            case DropZone.After when showsChildren && children.Count > 0:
                return (row, children[0]);
            case DropZone.After:
                List<Entity> siblings = parent.IsNull ? world.Roots() : world.Children(parent);
                int next = siblings.IndexOf(row) + 1;
                return (parent, next < siblings.Count ? siblings[next] : default);
            default:
                return (row, default);
        }
    }

    // The mark of a drag over a row: a line between two rows where it would go in, the outline of the row it would become a child of, and nothing when it cannot go there.
    private static void DrawDropMark(DropZone zone, bool allowed)
    {
        if (!allowed)
        {
            return;
        }

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImVec2 min = ImGui.GetItemRectMin();
        ImVec2 max = ImGui.GetItemRectMax();
        if (zone == DropZone.Onto)
        {
            ImGui.ImDrawListAddRectFilled(draw, min, max, EditorTheme.DropFill, 3f, ImDrawFlags.None);
            ImGui.ImDrawListAddRect(draw, min, max, EditorTheme.DropMark, 3f, 1.5f, ImDrawFlags.None);
            return;
        }

        float y = zone == DropZone.Before ? min.Y : max.Y;
        ImGui.ImDrawListAddLine(draw, new ImVec2 { X = min.X, Y = y }, new ImVec2 { X = max.X, Y = y }, EditorTheme.DropMark, 2.5f, ImDrawFlags.None);
        ImGui.ImDrawListAddCircleFilled(draw, new ImVec2 { X = min.X + 3f, Y = y }, 3.5f, EditorTheme.DropMark, 12);
    }

    // A drag of entities over a row: shows where it would land (or why it cannot), and moves them when it is let go.
    private void DropOnRow(EditorContext ctx, Entity row, bool isStageRoot, List<Entity> children, bool showsChildren)
    {
        EditorProject project = ctx.Project;
        if (PeekEntities(out bool dropped) is { } carried)
        {
            ImVec2 min = ImGui.GetItemRectMin();
            ImVec2 max = ImGui.GetItemRectMax();
            DropZone zone = isStageRoot ? DropZone.Onto : ZoneOf(min.Y, max.Y, Gui.Mouse.Y);
            (Entity parent, Entity before) = PlaceOf(project.World, row, zone, children, showsChildren);
            bool allowed = project.CanMove(carried, parent, before, out string? why);
            DrawDropMark(zone, allowed);
            if (!allowed && why is not null)
            {
                if (ImGui.BeginTooltip())
                {
                    Ui.Text(why);
                    ImGui.EndTooltip();
                }
            }

            if (dropped)
            {
                _afterTree = () =>
                {
                    if (!project.Move(carried, parent, before, out string? refusal) && refusal is not null)
                    {
                        ctx.Message = refusal;
                    }
                };
            }

            return;
        }

        if (Gui.AcceptText("ASSET") is { } assetPath && AssetFormats.Prefab.Matches(assetPath))
        {
            _afterTree = () =>
            {
                if (!project.TryInstantiatePrefab(assetPath, row, null, out _, out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            };
        }
        else if (Gui.AcceptText("ASSET") is { } scriptPath && AssetFormats.Luau.Matches(scriptPath))
        {
            // A script dropped on a node is a behaviour of that entity (of the selection too, when it is part of it).
            Selection selection = project.Selected;
            IReadOnlyList<Entity> onto = selection.Contains(row) ? selection.Items : [row];
            _afterTree = () =>
            {
                if (!new Inspector.InspectorEditor(project).AddBehaviour(onto, scriptPath, out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            };
        }
        else if (Gui.AcceptText("ASSET") is { } animation && (AssetPart.TrySplit(animation, out _, out _) || AssetFormats.AnimationGraph.Matches(animation)))
        {
            Selection selection = project.Selected;
            IReadOnlyList<Entity> onto = selection.Contains(row) ? selection.Items : [row];
            _afterTree = () =>
            {
                if (!new Inspector.InspectorEditor(project).SetAnimation(onto, animation, out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            };
        }
    }

    private static void EmptySpace(EditorContext ctx, bool locked)
    {
        // The space below the nodes is not an item (ImGui starts the selection box from empty space, and an item would be in the way): the drop target is a rectangle.
        Vector2 size = Gui.Available;
        if (size.Y < 8)
        {
            size.Y = 8;
        }

        Vector2 min = Gui.CursorScreen;
        var area = new ImRect { Min = Gui.V(min), Max = Gui.V(min + size) };
        uint dropId;
        fixed (byte* name = Weft.Interop.Utf8.ToZeroTerminated("##empty_drop"))
        {
            dropId = ImGui.GetIDStr(name);
        }

        if (!locked && ImGui.BeginDragDropTargetCustom(area, dropId))
        {
            if (PeekEntities(out bool released) is { } dropped)
            {
                if (released && !ctx.Project.Move(dropped, default, default, out string? refusal) && refusal is not null)
                {
                    ctx.Message = refusal;
                }
            }
            else if (Gui.AcceptText("ASSET") is { } assetPath && AssetFormats.Prefab.Matches(assetPath))
            {
                if (!ctx.Project.TryInstantiatePrefab(assetPath, default, null, out _, out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            }

            Gui.EndDropTarget();
        }

        // A right click on the empty space opens the menu (drawn by EmptyMenu, before the multi-select ends).
        if (!locked && Gui.MouseReleased(ImGuiMouseButton.Right) && ImGui.IsWindowHovered(ImGuiHoveredFlags.None) && !ImGui.IsAnyItemHovered() && !Gui.AnyPopupOpen())
        {
            Gui.OpenPopup("empty_menu");
        }
    }

    /// <summary>
    /// The menu of the empty space: <i>Paste</i> and what can be created. It is drawn inside the multi-select, with the rows' own menus: ImGui's multi-select takes a click on any window opened from its window (a popup is one) that
    /// lands while nothing is hovered as a click on the empty space (it starts a box and focuses the window, which closes the popup under the click), and a popup that is submitted after the multi-select has ended has not
    /// said yet that it is hovered.
    /// </summary>
    private static void EmptyMenu(EditorContext ctx)
    {
        if (!Gui.BeginPopup("empty_menu"))
        {
            return;
        }

        if (IconUi.MenuItem(ctx.Icons, IconId.Paste, "Paste", ctx.Shortcut("edit.paste"), ClipboardScene.LooksLikeScene(ctx.Clipboard.GetText())))
        {
            ctx.Project.Paste(ctx.Clipboard, default(Entity));
        }

        Ui.Separator();
        CreateMenu(ctx.Icons, ctx.Project, default)?.Invoke();
        Gui.EndPopup();
    }

    private static void OpenPrefab(EditorContext ctx, string path)
    {
        if (!ctx.Project.TryOpenPrefab(path, out string? error) && error is not null)
        {
            ctx.Message = error;
        }
    }

    private static void Unpack(EditorContext ctx, Entity root, bool completely)
    {
        if (!ctx.Project.TryUnpackPrefab(root, completely, out _, out string? error) && error is not null)
        {
            ctx.Message = error;
        }
    }

    private void BeginRename(World world, Entity entity)
    {
        _renaming = entity;
        _renameText = world.GetName(entity) ?? "";
        _focusRename = true;
    }

    /// <summary>The entities the editor can create, as menu items: the <i>Create</i> button, the context menus and the <i>Entity</i> menu have the same ones. Returns what makes the chosen one, for the caller to run when nothing is drawing the world any more; null when nothing was chosen.</summary>
    internal static Action? CreateMenu(EditorIcons? icons, EditorProject project, Entity parent)
    {
        Action? chosen = null;
        if (IconUi.MenuItem(icons, IconId.EntityEmpty, "Empty"))
        {
            chosen = () => project.CreateEmpty(parent);
        }

        if (IconUi.MenuItem(icons, IconId.Camera, "Camera"))
        {
            chosen = () => project.CreateCamera(parent);
        }

        if (IconUi.BeginMenu(icons, IconId.Light, "Light"))
        {
            if (IconUi.MenuItem(icons, IconId.Light, "Point light"))
            {
                chosen = () => project.CreatePointLight(parent);
            }

            if (IconUi.MenuItem(icons, IconId.SpotLight, "Spot light"))
            {
                chosen = () => project.CreateSpotLight(parent);
            }

            if (IconUi.MenuItem(icons, IconId.Sun, "Sun"))
            {
                chosen = () => project.CreateSun(parent);
            }

            if (IconUi.MenuItem(icons, IconId.Sky, "Sky"))
            {
                chosen = () => project.CreateSky(parent);
            }

            if (IconUi.MenuItem(icons, IconId.Sky, "Fog"))
            {
                chosen = () => project.CreateFog(parent);
            }

            Gui.EndMenu();
        }

        if (IconUi.BeginMenu(icons, IconId.Body, "Physics"))
        {
            foreach (PhysicsPreset preset in Enum.GetValues<PhysicsPreset>())
            {
                if (IconUi.MenuItem(icons, IconId.Body, PhysicsPresets.LabelOf(preset)))
                {
                    chosen = () => project.CreatePhysics(preset, parent);
                }
            }

            Gui.EndMenu();
        }

        if (IconUi.BeginMenu(icons, IconId.Navigation, "Navigation"))
        {
            if (IconUi.MenuItem(icons, IconId.Navigation, "Navigation volume"))
            {
                chosen = () => project.CreateNavigationVolume(parent);
            }

            if (IconUi.MenuItem(icons, IconId.Navigation, "Navigation area"))
            {
                chosen = () => project.CreateNavigationArea(parent);
            }

            if (IconUi.MenuItem(icons, IconId.Navigation, "Navigation obstacle"))
            {
                chosen = () => project.CreateNavigationObstacle(parent);
            }

            if (IconUi.MenuItem(icons, IconId.NavLink, "Navigation link"))
            {
                chosen = () => project.CreateNavigationLink(parent);
            }

            Gui.EndMenu();
        }

        if (IconUi.MenuItem(icons, IconId.Terrain, "Terrain"))
        {
            chosen = () => project.CreateTerrain(parent);
        }

        string? document = project.SelectedUiDocument;
        if (IconUi.MenuItem(icons, IconId.Layout, document is null ? "UI panel" : $"UI panel ({VfsPath.FileName(document)})"))
        {
            chosen = () => project.CreateUiPanel(document, parent);
        }

        if (document is null)
        {
            Gui.Tooltip("Select a UI document (.html) in the Assets panel first and the panel shows it.");
        }

        if (IconUi.BeginMenu(icons, IconId.Particles, "Effects"))
        {
            string? effect = project.SelectedEffectAsset;
            string label = effect is null ? "Particle emitter" : $"Particle emitter ({VfsPath.FileName(effect)})";
            if (IconUi.MenuItem(icons, IconId.Particles, label))
            {
                chosen = () => project.CreateEffectEmitter(effect, parent);
            }

            if (effect is null)
            {
                Gui.Tooltip("Select an effect (.wfx) in the Assets panel first and the emitter plays it.");
            }

            Gui.EndMenu();
        }

        return chosen;
    }

    private void CollapseAll(World world)
    {
        var stack = new Stack<Entity>(world.Roots());
        while (stack.TryPop(out Entity e))
        {
            List<Entity> children = world.Children(e);
            if (children.Count > 0)
            {
                _closed.Add(e);
                foreach (Entity c in children)
                {
                    stack.Push(c);
                }
            }
        }
    }

    /// <summary>A row of the tree: an entity, how deep it is and whether it has children.</summary>
    private readonly record struct Row(Entity Entity, int Depth, bool HasChildren);

    // The rows from top to bottom. Made each frame (a script or an undo changes the scene when it likes), and nothing is asked of the entities but their children: what a row shows is read when it is drawn.
    private void ListRows(World world)
    {
        _rows.Clear();
        _visible.Clear();
        HashSet<Entity>? matching = null;
        _found = HierarchyFilter.Parse(_filter)?.Find(world, out matching);

        void Push(List<Entity> siblings, int depth)
        {
            for (int i = siblings.Count - 1; i >= 0; i--)
            {
                if (matching is null || matching.Contains(siblings[i]))
                {
                    _pending.Push(new Row(siblings[i], depth, false));
                }
            }
        }

        Push(world.Roots(), 0);
        while (_pending.TryPop(out Row row))
        {
            List<Entity> children = world.Children(row.Entity);
            bool hasVisibleChildren = matching is null ? children.Count > 0 : children.Any(matching.Contains);
            _rows.Add(row with { HasChildren = hasVisibleChildren });
            _visible.Add(row.Entity);
            if (hasVisibleChildren && (matching is not null || !_closed.Contains(row.Entity)))
            {
                Push(children, row.Depth + 1);
            }
        }
    }

    /// <summary>Menu items for hiding, locking and showing entities in the Viewport: shared by a row's context menu and the Entity menu.</summary>
    internal static void DrawMarksMenu(EditorContext ctx)
    {
        EditorProject project = ctx.Project;
        ViewportMarks marks = project.Marks;
        IReadOnlyList<Entity> items = project.Selected.Items;
        bool hasSelection = items.Count > 0;
        bool allHidden = hasSelection && marks.AllHiddenSelf(items);
        bool allLocked = hasSelection && marks.AllLockedSelf(items);
        if (IconUi.MenuItem(ctx.Icons, allHidden ? IconId.Visible : IconId.Hidden, allHidden ? "Unhide" : "Hide in the Viewport", ctx.Shortcut("entity.hide"), hasSelection))
        {
            marks.SetHidden(items, !allHidden);
        }

        if (IconUi.MenuItem(ctx.Icons, IconId.Locked, allLocked ? "Unlock" : "Lock against clicks", ctx.Shortcut("entity.lock"), hasSelection))
        {
            marks.SetLocked(items, !allLocked);
        }

        Gui.Tooltip("Not clickable in the Viewport");
        if (IconUi.MenuItem(ctx.Icons, IconId.Visible, "Show everything", ctx.Shortcut("entity.show_all"), marks.Any))
        {
            marks.Clear();
        }
    }

    // What the entity is, in grey at the right end of its row, when the name leaves room for it.
    private static void DrawKind(string kind, string name, bool selected, float rightReserve)
    {
        if (kind.Length == 0)
        {
            return;
        }

        Vector2 min = Gui.N(ImGui.GetItemRectMin());
        Vector2 max = Gui.N(ImGui.GetItemRectMax());
        float width = IconUi.TextWidth(kind);
        float x = max.X - width - (rightReserve > 0f ? rightReserve + Gui.Scaled(4f) : Gui.Scaled(6f));
        if (x < min.X + ImGui.GetTreeNodeToLabelSpacing() + IconUi.TextPoints + IconUi.TextWidth(name) + Gui.Scaled(20f))
        {
            return;
        }

        fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(kind))
        {
            ImGui.ImDrawListAddTextVec2(ImGui.GetWindowDrawList(), new ImVec2 { X = x, Y = min.Y + ((max.Y - min.Y - ImGui.GetTextLineHeight()) * 0.5f) }, selected ? IconUi.TextTint : EditorTheme.TextMuted, bytes, null);
        }
    }

    // The eye and padlock at the right end of a row: shown while the row is hovered or held, and always when hidden or locked (faint when inherited from a parent).
    private void DrawMarkButtons(EditorContext ctx, EditorProject project, Entity entity, Selection selection, float rowY, float height, float eyeX, float lockX, float side, float points, bool pointerInRow)
    {
        ViewportMarks marks = project.Marks;
        bool hiddenSelf = marks.IsHiddenSelf(entity);
        bool hiddenByParent = !hiddenSelf && marks.IsHiddenByParent(entity);
        bool lockedSelf = marks.IsLockedSelf(entity);
        bool lockedByParent = !lockedSelf && marks.IsLockedByParent(entity);
        bool showEye = pointerInRow || hiddenSelf || hiddenByParent;
        bool showLock = pointerInRow || lockedSelf || lockedByParent;
        if (!showEye && !showLock)
        {
            return;
        }

        ImDrawList* draw = ImGui.GetWindowDrawList();
        float iconY = rowY + ((height - points) * 0.5f);
        if (showEye)
        {
            ImGui.SetCursorScreenPos(new ImVec2 { X = eyeX, Y = rowY });
            if (Gui.InvisibleButton("##eye", new Vector2(side, height)))
            {
                IReadOnlyList<Entity> targets = selection.Contains(entity) ? selection.Items : [entity];
                marks.SetHidden(targets, !hiddenSelf);
            }

            if (ImGui.IsItemActive())
            {
                _markHeld = entity;
            }

            bool eyeHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
            uint eyeTint = eyeHovered || hiddenSelf ? IconUi.TextTint : hiddenByParent ? ImGui.GetColorU32U32(EditorTheme.TextMuted, 0.45f) : EditorTheme.TextMuted;
            IconId eyeIcon = hiddenSelf || hiddenByParent ? IconId.Hidden : IconId.Visible;
            IconUi.Draw(draw, IconUi.Pick(ctx.Icons, eyeIcon, points), new Vector2(eyeX + ((side - points) * 0.5f), iconY), points, eyeTint);
            if (eyeHovered)
            {
                string tip = hiddenSelf ? "Show in the Viewport" : hiddenByParent ? "Hidden by a parent. Click to hide this entity itself" : "Hide in the Viewport";
                Gui.Tooltip(IconUi.Describe(tip, ctx.Shortcut("entity.hide")));
            }
        }

        if (showLock)
        {
            ImGui.SetCursorScreenPos(new ImVec2 { X = lockX, Y = rowY });
            if (Gui.InvisibleButton("##lock", new Vector2(side, height)))
            {
                IReadOnlyList<Entity> targets = selection.Contains(entity) ? selection.Items : [entity];
                marks.SetLocked(targets, !lockedSelf);
            }

            if (ImGui.IsItemActive())
            {
                _markHeld = entity;
            }

            bool lockHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
            uint lockTint = lockHovered || lockedSelf ? IconUi.TextTint : lockedByParent ? ImGui.GetColorU32U32(EditorTheme.TextMuted, 0.45f) : ImGui.GetColorU32U32(EditorTheme.TextMuted, 0.4f);
            IconUi.Draw(draw, IconUi.Pick(ctx.Icons, IconId.Locked, points), new Vector2(lockX + ((side - points) * 0.5f), iconY), points, lockTint);
            if (lockHovered)
            {
                string tip = lockedSelf ? "Not clickable in the Viewport. Click to unlock" : lockedByParent ? "Not clickable in the Viewport (locked by a parent). Click to lock this entity itself" : "Not clickable in the Viewport";
                Gui.Tooltip(IconUi.Describe(tip, ctx.Shortcut("entity.lock")));
            }
        }
    }

    // Draws the rows that can be seen, and the ones ImGui has to find again whether they can be or not: where a range of the selection starts, the name that is being typed and the row that is dragged.
    private void DrawRows(EditorContext ctx, bool locked, int rangeFrom)
    {
        if (!Gui.MouseDown(ImGuiMouseButton.Left) && !Gui.MouseReleased(ImGuiMouseButton.Left))
        {
            _markHeld = null;
        }

        ImGuiListClipper* clipper = ImGui.ImGuiListClipperImGuiListClipper();
        ImGui.ImGuiListClipperBegin(clipper, _rows.Count, -1f);
        void Include(int index)
        {
            if (index >= 0 && index < _rows.Count)
            {
                ImGui.ImGuiListClipperIncludeItemByIndex(clipper, index);
            }
        }

        Include(rangeFrom);
        if (_renaming is { } renaming)
        {
            Include(_visible.IndexOf(renaming));
        }

        _dragged = ImGui.IsDragDropActive() ? _dragged : null;
        if (_dragged is { } dragged)
        {
            Include(_visible.IndexOf(dragged));
        }

        while (ImGui.ImGuiListClipperStep(clipper))
        {
            for (int i = clipper->DisplayStart; i < clipper->DisplayEnd; i++)
            {
                float indent = _rows[i].Depth * ImGui.GetStyle()->IndentSpacing;
                if (indent > 0)
                {
                    ImGui.Indent(indent);
                }

                DrawRow(ctx, i, locked);
                if (indent > 0)
                {
                    ImGui.Unindent(indent);
                }
            }
        }

        ImGui.ImGuiListClipperEnd(clipper);
        ImGui.ImGuiListClipperDestroy(clipper);
        ImGui.Dummy(new ImVec2());     // a row ends by moving the cursor below its marks, and ImGui wants an item after the last such move
    }

    private void DrawRow(EditorContext ctx, int index, bool locked)
    {
        EditorProject project = ctx.Project;
        World world = project.World;
        (Entity entity, _, bool hasChildren) = _rows[index];
        string name = world.GetName(entity) ?? $"#{entity.Id & 0xFFFFFFFF}";
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.DrawLinesFull | ImGuiTreeNodeFlags.AllowOverlap; // the depth is the row's, not ImGui's: a row can be drawn without its parent
        if (!hasChildren)
        {
            flags |= ImGuiTreeNodeFlags.Leaf;
        }

        Selection selection = project.Selected;
        if (selection.Contains(entity))
        {
            flags |= ImGuiTreeNodeFlags.Selected;
        }

        Gui.PushId((int)(entity.Id & 0x7FFFFFFF));
        if (_renaming == entity)
        {
            if (_focusRename)
            {
                ImGui.SetKeyboardFocusHere(0);
                _focusRename = false;
            }

            if (Gui.InputText("##rename", ref _renameText, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll))
            {
                project.Rename(entity, _renameText);
                _renaming = null;
            }
            else if (ImGui.IsItemDeactivated())
            {
                _renaming = null;
            }
        }
        else
        {
            Entity? stageRoot = project.ActiveStage?.Stage.Root;
            bool isStageRoot = stageRoot == entity;
            bool isInstance = world.IsPrefabInstance(entity);
            bool isMember = world.IsPrefabMember(entity);
            bool tinted = isInstance || isMember;
            bool passed = !tinted && _found?.Contains(entity) == false;     // only here because something under it was found
            (IconId icon, string kind) = IconCatalog.KindOf(world, entity);
            if (tinted)
            {
                ImGui.PushStyleColorVec4(ImGuiCol.Text, isInstance ? PrefabBreadcrumb.PrefabColor : PrefabBreadcrumb.MemberColor);
            }
            else if (passed)
            {
                ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
            }

            ImGui.SetNextItemSelectionUserData(index);     // the index in the list of visible nodes, which is what a request names
            EditorUi.ZebraRow(index, ImGui.GetTextLineHeightWithSpacing());
            EditorTheme.PushRow(selection.Contains(entity));
            if (hasChildren)
            {
                ImGui.SetNextItemOpen(_found is not null || !_closed.Contains(entity), ImGuiCond.Always);
            }

            bool open = IconUi.TreeNode(ctx.Icons, icon, name + "###node", flags);
            EditorTheme.PopRow();
            if (tinted || passed)
            {
                ImGui.PopStyleColor(1);
            }

            Vector2 next = Gui.CursorScreen;
            Vector2 rowMin = Gui.N(ImGui.GetItemRectMin());
            Vector2 rowMax = Gui.N(ImGui.GetItemRectMax());
            float rowHeight = rowMax.Y - rowMin.Y;
            float markPoints = MathF.Min(IconUi.TextPoints * 0.9f, rowHeight);
            float markSide = MathF.Max(markPoints + Gui.Scaled(4f), rowHeight);
            float markGap = Gui.Scaled(1f);
            float markPad = Gui.Scaled(4f);
            float marksWidth = locked ? 0f : (markSide * 2f) + markGap + markPad;
            float lockX = rowMax.X - markPad - markSide;
            float eyeX = lockX - markGap - markSide;
            bool pointerInRow = !locked && !Gui.AnyPopupOpen() && !ImGui.IsDragDropActive() && Gui.IsMouseKnown
                && (ImGui.IsWindowHovered(ImGuiHoveredFlags.None) || _markHeld == entity)
                && Gui.Mouse.X >= rowMin.X && Gui.Mouse.X <= rowMax.X && Gui.Mouse.Y >= rowMin.Y && Gui.Mouse.Y <= rowMax.Y;
            bool overMarks = pointerInRow && Gui.Mouse.X >= eyeX;

            if (!overMarks && ImGui.IsItemHovered(ImGuiHoveredFlags.None) && Gui.MouseDoubleClicked(ImGuiMouseButton.Left) && !ImGui.IsItemToggledOpen())
            {
                selection.Set(entity);
                ctx.FrameSelection();
            }

            DrawKind(kind, name, selection.Contains(entity), marksWidth);

            if (hasChildren)
            {
                _ = open ? _closed.Remove(entity) : _closed.Add(entity);     // opened or closed just now: the rows of the next frame follow
            }

            if (!overMarks && ImGui.IsItemClicked(ImGuiMouseButton.Left) && !ImGui.IsItemToggledOpen())
            {
                _clicked = entity;
            }

            if (!locked && !overMarks && !isStageRoot && Gui.BeginDragSource())
            {
                _dragged = entity;

                // Dragging a selected node carries the whole selection (what has no selected ancestor); an unselected one goes alone.
                IReadOnlyList<Entity> carried = selection.Contains(entity) ? selection.TopLevel() : [entity];
                if (carried.Count == 1)
                {
                    Gui.PayloadId("ENTITY", carried[0].Id);
                    Ui.Text(name);
                }
                else
                {
                    byte[] ids = new byte[carried.Count * 8];
                    for (int i = 0; i < carried.Count; i++)
                    {
                        BitConverter.TryWriteBytes(ids.AsSpan(i * 8), carried[i].Id);
                    }

                    Gui.SetPayload("ENTITIES", ids);
                    Ui.Text(Plural.Of(carried.Count, "entity", "entities"));
                }

                Gui.EndDragSource();
            }

            if (!locked && Gui.BeginDropTarget())
            {
                DropOnRow(ctx, entity, isStageRoot, world.Children(entity), open && hasChildren);
                Gui.EndDropTarget();
            }

            if (!locked && Gui.BeginContextMenu())
            {
                if (!selection.Contains(entity))
                {
                    selection.Set(entity);
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.Frame, "Show in the viewport", ctx.Shortcut("view.frame")))
                {
                    ctx.FrameSelection();
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.Rename, "Rename", ctx.Shortcut("entity.rename")))
                {
                    BeginRename(world, entity);
                }

                Ui.Separator();
                DrawMarksMenu(ctx);
                Ui.Separator();
                bool canPaste = ClipboardScene.LooksLikeScene(ctx.Clipboard.GetText());
                IReadOnlyList<Entity> top = selection.TopLevel();
                bool canMutateSelection = top.Any(e => e != stageRoot);
                if (IconUi.MenuItem(ctx.Icons, IconId.Cut, "Cut", ctx.Shortcut("edit.cut"), canMutateSelection))
                {
                    _afterTree = () => project.Cut(ctx.Clipboard);
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.Copy, "Copy", ctx.Shortcut("edit.copy")))
                {
                    project.Copy(ctx.Clipboard);
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.Paste, "Paste", ctx.Shortcut("edit.paste"), canPaste))
                {
                    _afterTree = () => project.Paste(ctx.Clipboard, world.GetParent(entity));
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.PasteChild, "Paste as child", ctx.Shortcut("edit.paste_child"), canPaste))
                {
                    _afterTree = () => project.Paste(ctx.Clipboard, entity);
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.Duplicate, "Duplicate", ctx.Shortcut("edit.duplicate"), canMutateSelection))
                {
                    _afterTree = () => project.Duplicate(top);
                }

                Ui.Separator();

                if (IconUi.MenuItem(ctx.Icons, IconId.Delete, selection.Count > 1 ? $"Delete {selection.Count} entities" : "Delete", ctx.Shortcut("edit.delete"), canMutateSelection))
                {
                    _afterTree = () => project.Delete(top);
                }

                Ui.Separator();
                if (isInstance)
                {
                    string? prefabPath = world.Prefabs.PathOf(world.Get<PrefabInstance>(entity).Prefab);
                    if (IconUi.MenuItem(ctx.Icons, IconId.OpenExternal, "Open prefab", null, prefabPath is not null))
                    {
                        _afterTree = () => OpenPrefab(ctx, prefabPath!);
                    }

                    if (!isMember)
                    {
                        if (IconUi.MenuItem(ctx.Icons, IconId.Prefab, "Unpack prefab"))
                        {
                            _afterTree = () => Unpack(ctx, entity, completely: false);
                        }

                        bool hasNested = world.Subtree(entity).Any(e => e != entity && world.IsPrefabInstance(e));
                        if (hasNested && IconUi.MenuItem(ctx.Icons, IconId.Prefab, "Unpack completely"))
                        {
                            _afterTree = () => Unpack(ctx, entity, completely: true);
                        }
                    }

                    Ui.Separator();
                }
                else if (isMember)
                {
                    Entity owner = world.InstanceOf(entity);
                    string? prefabPath = !owner.IsNull && world.TryGet(owner, out PrefabInstance ownerInst) ? world.Prefabs.PathOf(ownerInst.Prefab) : null;
                    if (IconUi.MenuItem(ctx.Icons, IconId.OpenExternal, "Open prefab", null, prefabPath is not null))
                    {
                        _afterTree = () => OpenPrefab(ctx, prefabPath!);
                    }

                    if (!owner.IsNull && IconUi.MenuItem(ctx.Icons, IconId.Prefab, "Select prefab root"))
                    {
                        selection.Set(owner);
                    }

                    Ui.Separator();
                }
                else if (!isStageRoot && IconUi.MenuItem(ctx.Icons, IconId.Prefab, "Create prefab..."))
                {
                    ctx.RequestCreatePrefab?.Invoke(entity);
                }

                if (IconUi.BeginMenu(ctx.Icons, IconId.New, "Create child"))
                {
                    _afterTree ??= CreateMenu(ctx.Icons, project, entity);
                    Gui.EndMenu();
                }

                Gui.EndPopup();
            }

            if (!locked)
            {
                DrawMarkButtons(ctx, project, entity, selection, rowMin.Y, rowHeight, eyeX, lockX, markSide, markPoints, pointerInRow);
                ImGui.SetCursorScreenPos(Gui.V(next));
            }
        }

        Gui.PopId();
    }
}
