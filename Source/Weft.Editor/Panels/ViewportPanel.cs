using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.DevTools;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Graphics;
using Weft.Host.Editing;
using Weft.Native.CImGui;
using Weft.Native.ImGuizmo;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Content.Assets;
using Weft.Content.Terrain;

namespace Weft.Editor.Panels;

/// <summary>
/// The world as the viewport image: the scene through the editor's camera (perspective or orthographic), icons over what has nothing to see, a gizmo on the selection, a view cube, picking by click, putting the
/// selection on a surface (Ctrl+Shift and drag), and drag and drop of models. While playing it shows the game, and the game gets the pointer and the keyboard when the viewport has them. The decisions are in
/// plain classes (<see cref="EditorCamera"/>, <see cref="Picking"/>, <see cref="SurfaceDrag"/>, <see cref="SceneIcons"/>, <see cref="GizmoView"/>); this one reads the mouse and draws.
/// </summary>
public sealed unsafe class ViewportPanel
{
    private static readonly (string Action, AxisView View)[] s_axisViews =
    [
        ("view.front", AxisView.Front), ("view.back", AxisView.Back), ("view.right", AxisView.Right), ("view.left", AxisView.Left), ("view.top", AxisView.Top), ("view.bottom", AxisView.Bottom),
    ];

    private readonly Camera _view = new();   // what this frame's image is drawn with, for everything that is laid over it
    private GizmoDrag? _drag;               // the gizmo drag's life, over the project's history
    private SurfaceDrag? _surface;          // the same for a drag over surfaces
    private EditHistory? _history;          // the history those two belong to: another project has its own
    private GizmoView? _gizmoView;          // kept for the whole of a drag
    private Matrix4x4? _cubeView;           // the view cube's own state while it is dragged or turning
    private List<SceneIcon> _icons = [];
    private bool _overlayBusy;              // the gizmo or the view cube had the pointer in the last frame
    private readonly GamePointer _gamePointer = new();
    private Vector2 _pressAt;
    private Vector2? _rightPressAt;
    private Vector2? _boxFrom;      // where a selection box was started, while the left button is held
    private Vector2? _surfaceFrom;  // where a Ctrl+Shift drag of the selection was started

    /// <summary>True when the panel asked for an image this frame, so the app records the scene into it.</summary>
    public bool Wanted { get; private set; }

    /// <summary>The viewport's rectangle on the screen, in points.</summary>
    public (Vector2 Min, Vector2 Size) Rect { get; private set; }

    /// <summary>The whole panel (toolbar and image) on the screen, in points, as it was drawn last; null when it was not drawn (hidden behind another tab). Where a file dropped from the system is routed.</summary>
    public (Vector2 Min, Vector2 Size)? WindowRect { get; private set; }

    /// <summary>
    /// The point in the world that the window point <paramref name="point"/> (clamped to the image) looks at: where the ray through it meets the ground, else five metres along the ray. Null when the
    /// panel has no image this frame. Used for a model dropped from the system, which is placed where it was let go.
    /// </summary>
    public Double3? PlacementAt(EditorContext ctx, Vector2 point)
    {
        if (!Wanted || ctx.Viewport is not { } renderer || Rect.Size.X < 1 || Rect.Size.Y < 1)
        {
            return null;
        }

        return Place(ctx, renderer, Vector2.Clamp(point, Rect.Min, Rect.Min + Rect.Size) - Rect.Min, Rect.Size);
    }

    private static Double3 Place(EditorContext ctx, ViewportRenderer renderer, Vector2 local, Vector2 size) =>
        Picking.Placement(Picking.RayThrough(renderer.Camera, local, size), ctx.Camera);

    /// <summary>Draws the panel.</summary>
    /// <param name="ctx">The editor.</param>
    /// <param name="frame">The frame being recorded, or null while there is nothing to draw on (a minimized window).</param>
    /// <param name="density">The pixels of the display to the point.</param>
    /// <param name="deltaSeconds">The time since the last frame.</param>
    /// <param name="alone">It takes the whole room between the bars, over the other panels, which are not drawn; its place among them is kept.</param>
    public void Draw(EditorContext ctx, Frame? frame, float density, float deltaSeconds, bool alone = false)
    {
        Wanted = false;
        WindowRect = null;
        ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2());
        ImGuiWindowFlags flags = Gui.PanelFlags | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        if (alone)
        {
            ImGuiViewport* main = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(main->WorkPos, ImGuiCond.Always, default);
            ImGui.SetNextWindowSize(main->WorkSize, ImGuiCond.Always);
            flags |= ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings;
        }

        bool visible = Ui.Begin(alone ? "Viewport##alone" : "Viewport", flags);
        ImGui.PopStyleVar(1);
        if (!alone)
        {
            ctx.CentralDockId = ImGui.GetWindowDockID();
        }

        if (!visible)
        {
            ctx.ViewportHovered = false;
            ctx.ViewportFocused = false;
            Ui.End();
            return;
        }

        WindowRect = (Gui.N(ImGui.GetWindowPos()), Gui.N(ImGui.GetWindowSize()));
        PrefabBreadcrumb.Draw(ctx, "viewport_crumb");
        DrawBar(ctx, alone);

        Vector2 size = Gui.Available;
        Vector2 min = Gui.CursorScreen;
        Rect = (min, size);
        ViewportRenderer? renderer = ctx.Viewport;
        if (renderer is null || frame is null || size.X < 16 || size.Y < 16)
        {
            Gui.InvisibleButton("##viewport", new Vector2(Math.Max(size.X, 1), Math.Max(size.Y, 1)));
            ctx.ViewportHovered = false;
            Ui.End();
            return;
        }

        if (renderer.Frozen && !renderer.HasDrawnFrame)
        {
            // The game was stopped in the debugger before the viewport drew anything: there is no image to show.
            Gui.InvisibleButton("##viewport", new Vector2(Math.Max(size.X, 1), Math.Max(size.Y, 1)));
            ctx.ViewportHovered = false;
            Ui.End();
            return;
        }

        ctx.FollowStage(size.X / size.Y);
        uint index = renderer.Acquire(frame, (uint)(size.X * density), (uint)(size.Y * density));
        Wanted = true;
        ImGui.Image(new ImTextureRef { TexID = index }, Gui.V(size), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 });
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        DrawEmptyHint(ctx.Project, min, size);
        DrawPlayBorder(ctx.Project, min, size);
        ctx.ViewportHovered = hovered;
        ctx.ViewportFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        HandleDrop(ctx, renderer, min, size);

        EditorProject project = ctx.Project;
        bool gameView = project.IsPlaying && renderer.UsedGameCamera;
        bool held = project.Debugging.Holding; // the game is stopped in the debugger: nothing here may reach it or change it
        if (project.IsPlaying && !held)
        {
            _gamePointer.Forward(project.Session.Ui, (Gui.Mouse - min) * density, hovered, ImGui.GetIONil()->MouseWheel);
        }

        if (!ReferenceEquals(_history, project.History))
        {
            _history = project.History;
            _drag = new GizmoDrag(project.History);
            _surface = new SurfaceDrag(project.History);
            _surfaceFrom = _boxFrom = null;
        }

        if (held)
        {
            EndSurfaceDrag();
        }
        else if (!gameView)
        {
            MoveCamera(ctx, hovered && !_overlayBusy, size, deltaSeconds);
            ctx.Camera.ApplyTo(_view);

            _icons = !project.IsPlaying && ctx.Gizmo.ShowHelpers ? SceneIcons.Layout(project.World, _view, size, IconRadius, project.Marks.VisibleFilter) : [];
            DrawIcons(ctx, min, size, hovered);

            // With the terrain tool on, the left button belongs to the brush: no gizmo, no picking.
            bool sculpt = !project.IsPlaying && project.TerrainTool.Active && project.TerrainTool.Available;
            bool gizmoBusy = !sculpt && DrawGizmo(ctx, min, size);
            bool cubeBusy = DrawViewCube(ctx, min, size);
            DrawViewName(ctx, min);
            _overlayBusy = gizmoBusy || cubeBusy;
            if (sculpt)
            {
                Sculpt(ctx, hovered && !_overlayBusy, size, min, deltaSeconds);
            }
            else
            {
                if (project.TerrainTool.Stroking)
                {
                    project.TerrainTool.EndStroke();
                }

                Interact(ctx, hovered, _overlayBusy, size, min);
            }

            HandleContextMenu(ctx, hovered && !_overlayBusy, project);
        }
        else
        {
            EndSurfaceDrag();
        }

        Ui.End();
    }

    // The bar over the picture: how it is looked at, what is drawn over it, and at the right how fast the camera flies.
    private void DrawBar(EditorContext ctx, bool alone)
    {
        GizmoSettings g = ctx.Gizmo;
        ImGuiStyle* style = ImGui.GetStyle();
        Vector2 at = Gui.CursorScreen;
        float width = Gui.Available.X;
        float height = ImGui.GetFrameHeight() + Gui.Scaled(4f);
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(width, height)), ImGui.GetColorU32Vec4(EditorTheme.ToolbarBg), 0f, ImDrawFlags.None);
        ImGui.ImDrawListAddLine(draw, new ImVec2 { X = at.X, Y = at.Y + height - 1f }, new ImVec2 { X = at.X + width, Y = at.Y + height - 1f }, ImGui.GetColorU32Col(ImGuiCol.Border, 1f), 1f, ImDrawFlags.None);
        ImGui.SetCursorScreenPos(new ImVec2 { X = at.X + Gui.Scaled(4f), Y = at.Y + Gui.Scaled(2f) });

        // The window has no padding, for the picture: the menus of the bar have the usual one.
        string camera = ctx.Camera.Axis is { } axis ? axis.ToString() : ctx.Camera.Orthographic ? "Orthographic" : "Perspective";
        if (EditorUi.ToolButton(ctx.Icons, IconId.Camera, "vp_camera", "The projection, and views along an axis", text: camera, menu: true))
        {
            Gui.OpenMenu("vp_camera_menu");
        }

        if (Gui.BeginPopup("vp_camera_menu"))
        {
            DrawCameraMenu(ctx);
            Gui.EndPopup();
        }

        Gui.SameLine(0f);
        DebugViewInfo view = DebugViews.Of(ctx.Project.Session.DebugView.View);
        if (EditorUi.ToolButton(ctx.Icons, IconId.Sun, "vp_view", "What the picture shows: the scene as it is, or one part of how it is made", active: view.View != DebugView.None, text: view.Name, menu: true))
        {
            Gui.OpenMenu("vp_view_menu");
        }

        if (Gui.BeginPopup("vp_view_menu"))
        {
            DrawViewMenu(ctx);
            Gui.EndPopup();
        }

        Gui.SameLine(0f);
        if (EditorUi.ToolButton(ctx.Icons, g.ShowHelpers ? IconId.Visible : IconId.Hidden, "vp_show", "What is drawn over the scene", text: "Show", menu: true))
        {
            Gui.OpenMenu("vp_show_menu");
        }

        if (Gui.BeginPopup("vp_show_menu"))
        {
            DrawShowMenu(g, ctx.Project.Session.DebugView);
            Gui.EndPopup();
        }

        if (ctx.Project.IsPlaying)
        {
            EditorUi.ToolbarSeparator();
            if (EditorUi.ToolButton(ctx.Icons, g.PreferGameCamera ? IconId.MainCamera : IconId.Camera, "vp_game_camera", g.PreferGameCamera ? "The camera of the game. Click to fly with the editor's" : "The camera of the editor. Click to see through the game's", text: g.PreferGameCamera ? "Game camera" : "Editor camera"))
            {
                g.PreferGameCamera = !g.PreferGameCamera;
            }
        }

        float field = Gui.Scaled(64f);
        float button = EditorUi.ToolButtonWidth(ctx.Icons, IconId.Maximize, null);
        float block = IconUi.TextPoints + Gui.Scaled(4f) + field + Gui.Scaled(4f) + button + Gui.Scaled(4f);
        Gui.SameLine(0f);
        float x = at.X + width - block;
        if (x > Gui.CursorScreen.X + Gui.Scaled(8f))
        {
            ImGui.SetCursorScreenPos(new ImVec2 { X = x, Y = at.Y + Gui.Scaled(2f) });
            float points = IconUi.TextPoints;
            Vector2 icon = Gui.CursorScreen;
            ImGui.Dummy(new ImVec2 { X = points, Y = ImGui.GetFrameHeight() });
            IconUi.Draw(draw, IconUi.Pick(ctx.Icons, IconId.Speed, points), icon + new Vector2(0f, style->FramePadding.Y), points, IconUi.TextTint);
            Gui.Tooltip("How fast the camera flies");
            Gui.SameLine(Gui.Scaled(4f));
            float fly = (float)ctx.Preferences.CameraSpeed;
            ImGui.SetNextItemWidth(field);
            if (Gui.DragFloat("##speed", ref fly, 0.1f, GizmoSettings.MinCameraSpeed, GizmoSettings.MaxCameraSpeed, "%.4g m/s") && float.IsFinite(fly))
            {
                ctx.Preferences.CameraSpeed = Math.Round(Math.Clamp(fly, GizmoSettings.MinCameraSpeed, GizmoSettings.MaxCameraSpeed), 3);
            }

            Gui.Tooltip("How fast the camera flies while the right button is held. Shift flies three times as fast");
            Gui.SameLine(Gui.Scaled(4f));
            if (EditorUi.ToolButton(ctx.Icons, IconId.Maximize, "vp_alone", alone ? "Show the other panels again" : "The viewport alone", ctx.Shortcut("view.maximize"), active: alone))
            {
                ToggleAlone?.Invoke();
            }
        }

        ImGui.SetCursorScreenPos(new ImVec2 { X = at.X, Y = at.Y + height });
    }

    /// <summary>What the button at the right end of the bar does: the viewport takes the room of all the panels, or gives it back.</summary>
    public Action? ToggleAlone { get; init; }

    // The views with a key of their own.
    private static readonly (string Action, DebugView View)[] s_viewKeys =
    [
        ("view.final", DebugView.None),
        ("view.unlit", DebugView.Unlit),
        ("view.lighting", DebugView.Lighting),
        ("view.wireframe", DebugView.Wireframe),
        ("view.shaded_wireframe", DebugView.ShadedWireframe),
    ];

    private static void DrawViewMenu(EditorContext ctx)
    {
        DebugViewOptions options = ctx.Project.Session.DebugView;
        string group = "";
        foreach (DebugViewInfo info in DebugViews.All)
        {
            if (info.Group != group)
            {
                group = info.Group;
                Gui.SeparatorText(group);
            }

            string? action = Array.Find(s_viewKeys, key => key.View == info.View).Action;
            if (Gui.MenuItem(info.Name, action is null ? null : ctx.Shortcut(action), options.View == info.View))
            {
                ctx.Gizmo.ChangeView(options, o => o.View = info.View);
            }

            Gui.Tooltip(info.Description);
        }
    }

    private static void DrawCameraMenu(EditorContext ctx)
    {
        if (Gui.MenuItem("Perspective", ctx.Shortcut("view.ortho"), !ctx.Camera.Orthographic))
        {
            ctx.Camera.Orthographic = false;
        }

        if (Gui.MenuItem("Orthographic", ctx.Shortcut("view.ortho"), ctx.Camera.Orthographic))
        {
            ctx.Camera.Orthographic = true;
        }

        Ui.Separator();
        foreach ((string action, AxisView preset) in s_axisViews)
        {
            if (Gui.MenuItem(preset.ToString(), ctx.Shortcut(action), ctx.Camera.Axis == preset))
            {
                ctx.Camera.Look(preset);
            }
        }

        Ui.Separator();
        if (IconUi.MenuItem(ctx.Icons, IconId.Frame, "Show the selection", ctx.Shortcut("view.frame"), ctx.Project.Selection is not null))
        {
            ctx.FrameSelection();
        }

        if (IconUi.MenuItem(ctx.Icons, IconId.Refresh, "Back to where it started"))
        {
            ctx.Camera.Reset();
        }
    }

    /// <summary>What is drawn over the scene: the grid, the icons and outlines, the shapes of colliders, the meshes of the navigation, and the effects that play while the scene is edited.</summary>
    private static void DrawShowMenu(GizmoSettings g, DebugViewOptions view)
    {
        if (Gui.MenuItem("Grid", null, g.ShowGrid))
        {
            g.ShowGrid = !g.ShowGrid;
        }

        if (Gui.MenuItem("Icons and outlines", null, g.ShowHelpers))
        {
            g.ShowHelpers = !g.ShowHelpers;
        }

        if (Gui.MenuItem("Bounds of meshes", null, view.ShowBounds))
        {
            bool shown = !view.ShowBounds;
            g.ChangeView(view, o => o.ShowBounds = shown);
        }

        Gui.Tooltip("The box around every mesh, which decides whether it is drawn");
        if (Gui.MenuItem("Freeze the culling", null, view.FreezeCulling))
        {
            bool frozen = !view.FreezeCulling;
            g.ChangeView(view, o => o.FreezeCulling = frozen);
        }

        Gui.Tooltip("What is left out of the picture, and the levels of detail, stay as they are for this place: fly away to look at them");
        Choice("Colliders", (int)g.Colliders, mode => g.Colliders = (ColliderGizmoMode)mode);
        Choice("Navigation meshes", (int)g.Navigation, mode => g.Navigation = (NavigationGizmoMode)mode);
        Choice("Particle effects", (int)g.Effects, mode => g.Effects = (EffectPreviewMode)mode);

        // The three have the same choices, in the same order.
        static void Choice(string name, int mode, Action<int> set)
        {
            if (!Gui.BeginMenu(name))
            {
                return;
            }

            for (int i = 0; i < s_modes.Length; i++)
            {
                if (Gui.MenuItem(s_modes[i], null, mode == i))
                {
                    set(i);
                }
            }

            Gui.EndMenu();
        }
    }

    private static readonly string[] s_modes = ["None", "Of what is selected", "All"];

    private static void DrawPlayBorder(EditorProject project, Vector2 min, Vector2 size)
    {
        if (!project.IsPlaying)
        {
            return;
        }

        ImDrawList* draw = ImGui.GetWindowDrawList();
        uint borderCol = ImGui.GetColorU32Vec4(project.IsPaused ? EditorTheme.PausedAmber : EditorTheme.PlayingGreen);
        ImGui.ImDrawListAddRect(draw, Gui.V(min + Vector2.One), Gui.V(min + size - Vector2.One), borderCol, 0f, 2f, ImDrawFlags.None);
    }

    private static void HandleDrop(EditorContext ctx, ViewportRenderer renderer, Vector2 min, Vector2 size)
    {
        ctx.DropHighlight = null;
        ctx.DropJoint = null;
        if (ctx.Project.IsPlaying || !Gui.BeginDropTarget())
        {
            return;
        }

        if (Gui.PeekPayload("ASSET", out bool dropped) is { } bytes && System.Text.Encoding.UTF8.GetString(bytes) is { } material && MaterialDrop.IsMaterial(material))
        {
            DropMaterial(ctx, renderer, min, size, material, dropped);
        }
        else if (HierarchyPanel.PeekEntities(out bool released) is { } carried)
        {
            DropEntities(ctx, renderer, min, size, carried, released);
        }
        else if (Gui.AcceptText("ASSET") is { } path)
        {
            if (AssetFormats.Find(path) is { AssetType: "model" })
            {
                ctx.Project.CreateModel(path, Place(ctx, renderer, Gui.Mouse - min, size));
            }
            else if (AssetPart.TrySplit(path, out _, out _) || AssetFormats.AnimationGraph.Matches(path))
            {
                EditorProject project = ctx.Project;
                if (Picking.PickPart(project.World, Picking.RayThrough(renderer.Camera, Gui.Mouse - min, size), project.Session.Models.PartsOf, include: project.Marks.PickableFilter) is { } part
                    && !new Inspector.InspectorEditor(project).SetAnimation([part.Entity], path, out string? refusal) && refusal is not null)
                {
                    ctx.Message = refusal;
                }
            }
            else if (AssetFormats.Effect.Matches(path))
            {
                ctx.Project.CreateEffectEmitter(path, default, Place(ctx, renderer, Gui.Mouse - min, size));
            }
            else if (AssetFormats.Html.Matches(path))
            {
                ctx.Project.CreateUiPanel(path, default, Place(ctx, renderer, Gui.Mouse - min, size));
            }
            else if (AssetFormats.Prefab.Matches(path))
            {
                if (!ctx.Project.TryInstantiatePrefab(path, default, Place(ctx, renderer, Gui.Mouse - min, size), out _, out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            }
        }

        Gui.EndDropTarget();
    }

    /// <summary>
    /// A material dragged over the viewport: says in a tooltip which mesh of which entity it would go on (or why it cannot), outlines that mesh, and puts it there when it is let go. Shift makes it the
    /// material of every slot of the model.
    /// </summary>
    private static void DropMaterial(EditorContext ctx, ViewportRenderer renderer, Vector2 min, Vector2 size, string path, bool dropped)
    {
        EditorProject project = ctx.Project;
        ModelLibrary models = project.Session.Models;
        PickRay ray = Picking.RayThrough(renderer.Camera, Gui.Mouse - min, size);
        MaterialDropPlan plan = MaterialDrop.Plan(project, Picking.PickPart(project.World, ray, models.PartsOf, include: project.Marks.PickableFilter), Gui.Shift);
        if (plan.Part is { } part && !plan.Refused && project.World.TryGet(plan.Entity, out WorldTransform placed))
        {
            ctx.DropHighlight = (placed.ToTrs(), part);
        }

        if (dropped)
        {
            if (!MaterialDrop.Apply(project, plan, path, out string? error) && error is not null)
            {
                ctx.Message = error;
            }

            return;
        }

        DrawDropHint(min, size, plan.Hint, plan.Detail, plan.Refused);
    }

    /// <summary>Entities dragged from the Hierarchy over the viewport: shows the skeleton of the character under the pointer with the joint they would hang from, and hangs them from it when they are let go.</summary>
    private static void DropEntities(EditorContext ctx, ViewportRenderer renderer, Vector2 min, Vector2 size, List<Entity> carried, bool dropped)
    {
        JointDropPlan plan = JointDrop.Plan(ctx.Project, carried, Picking.RayThrough(renderer.Camera, Gui.Mouse - min, size));
        if (!plan.Refused)
        {
            ctx.DropJoint = (plan.Character, plan.Joint);
        }

        if (!dropped)
        {
            DrawDropHint(min, size, plan.Hint, null, plan.Refused);
        }
        else if (!plan.Refused && !ctx.Project.Attach(carried, plan.Character, plan.Joint, out string? refusal) && refusal is not null)
        {
            ctx.Message = refusal;
        }
    }

    /// <summary>
    /// What the drop would do, in a box under the pointer (below the name of the file that the drag itself shows, which ImGui draws beside the pointer), clamped into the viewport: the hint, and under it
    /// in grey how to do the other thing. A refused drop is red.
    /// </summary>
    private static void DrawDropHint(Vector2 min, Vector2 size, string hint, string? detail, bool refused)
    {
        float pad = Gui.Scaled(6f);
        float line = ImGui.GetTextLineHeight();
        float width = Icons.IconUi.TextWidth(hint);
        if (detail is not null)
        {
            width = MathF.Max(width, Icons.IconUi.TextWidth(detail));
        }

        var box = new Vector2(width + (2f * pad), ((detail is null ? 1 : 2) * line) + (2f * pad));
        Vector2 at = Gui.Mouse + new Vector2(Gui.Scaled(16f), Gui.Scaled(40f));
        at = Vector2.Max(min, Vector2.Min(at, min + size - box));
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListPushClipRect(draw, Gui.V(min), Gui.V(min + size), true);
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + box), 0xE6201C18, Gui.Scaled(4f), ImDrawFlags.None);
        ImGui.ImDrawListAddRect(draw, Gui.V(at), Gui.V(at + box), refused ? 0xFF5050E0 : 0xFFFFC85A, Gui.Scaled(4f), 1f, ImDrawFlags.None);
        DrawLine(draw, at + new Vector2(pad), refused ? 0xFF8C8CFF : 0xFFF0F0F0, hint);
        if (detail is not null)
        {
            DrawLine(draw, at + new Vector2(pad, pad + line), 0xFFA8A29A, detail);
        }

        ImGui.ImDrawListPopClipRect(draw);
    }

    private static void DrawLine(ImDrawList* draw, Vector2 at, uint color, string text)
    {
        fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), color, bytes, null);
        }
    }

    private static float IconSize => Gui.Scaled(18f);

    private static float IconRadius => (IconSize * 0.5f) + Gui.Scaled(4f);

    /// <summary>The pictures over lights, cameras and sound, each on a dark disc, ringed when selected (brighter for the active one) or under the pointer.</summary>
    private void DrawIcons(EditorContext ctx, Vector2 min, Vector2 size, bool hovered)
    {
        if (_icons.Count == 0)
        {
            return;
        }

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListPushClipRect(draw, Gui.V(min), Gui.V(min + size), true);
        Selection selection = ctx.Project.Selected;
        Entity? under = hovered && !_overlayBusy ? SceneIcons.HitTest(_icons, Gui.Mouse - min, IconRadius, ctx.Project.Marks.PickableFilter) : null;
        float points = IconSize;
        float radius = IconRadius;
        foreach (SceneIcon icon in _icons)
        {
            Vector2 center = min + icon.Position;
            ImGui.ImDrawListAddCircleFilled(draw, Gui.V(center), radius, 0xB0202020, 0);
            if (selection.Contains(icon.Entity))
            {
                // ImGui colours are 0xAABBGGRR: the orange of the selection's bounds.
                ImGui.ImDrawListAddCircle(draw, Gui.V(center), radius, selection.Active == icon.Entity ? 0xFF46C8FF : 0xFF1E78C8, 0, 2f, ImDrawFlags.None);
            }
            else if (under == icon.Entity)
            {
                ImGui.ImDrawListAddCircle(draw, Gui.V(center), radius, 0xC0FFFFFF, 0, 1f, ImDrawFlags.None);
            }

            IconPicture picture = IconUi.Pick(ctx.Icons, icon.Icon, points);
            if (picture.IsAvailable)
            {
                IconUi.Draw(draw, picture, center - new Vector2(points * 0.5f), points, IconColor(icon.Tint));
            }
            else
            {
                ImGui.ImDrawListAddCircleFilled(draw, Gui.V(center), points * 0.25f, IconColor(icon.Tint), 0);
            }
        }

        ImGui.ImDrawListPopClipRect(draw);
    }

    /// <summary>The tint of an icon: white, or for a light a pale version of its colour (as bright as it can be, so a dim colour still shows).</summary>
    private static uint IconColor(Vector3? light)
    {
        if (light is not { } color)
        {
            return 0xFFF0F0F0;
        }

        float most = MathF.Max(MathF.Max(color.X, color.Y), MathF.Max(color.Z, 1e-3f));
        static uint Channel(float linear) => (uint)((0.35f + (0.65f * MathF.Pow(Math.Clamp(linear, 0f, 1f), 1f / 2.2f))) * 255f);
        return 0xFF000000 | (Channel(color.Z / most) << 16) | (Channel(color.Y / most) << 8) | Channel(color.X / most);
    }

    // The library's own colours are dark and pure: these are the ones of the grid's axes, with the handle under the pointer in yellow.
    private static void StyleGizmo()
    {
        ReadOnlySpan<uint> axes = [EditorHelpers.AxisX, EditorHelpers.AxisY, EditorHelpers.AxisZ];
        for (int i = 0; i < axes.Length; i++)
        {
            Gizmo.SetColor((int)AgzColor.AxisX + i, axes[i]);
            Gizmo.SetColor((int)AgzColor.PlaneX + i, (axes[i] & 0x00FFFFFF) | 0x80000000);
        }

        Gizmo.SetColor((int)AgzColor.Selection, 0xE63DC5FF);
        Gizmo.SetColor((int)AgzColor.Inactive, 0x99A0A0A0);
        Gizmo.SetLines(Gui.Scaled(3f), Gui.Scaled(3f), Gui.Scaled(3f), Gui.Scaled(7f));
    }

    private bool DrawGizmo(EditorContext ctx, Vector2 min, Vector2 size)
    {
        EditorProject project = ctx.Project;
        World world = project.World;
        float aspect = size.X / size.Y;

        Gizmo.SetDrawlist(ImGui.GetWindowDrawList());
        Gizmo.SetRect(min.X, min.Y, size.X, size.Y);
        StyleGizmo();

        bool busy = false;
        GizmoSettings g = ctx.Gizmo;
        bool scaling = g.Operation == (int)AgzOperation.Scale;
        GizmoDrag drag = _drag!;

        // The drag's life (captured idle every frame, started when ImGuizmo reports use, dropped and sealed when cut short) is GizmoDrag's; see there.
        TransformGesture? gesture = drag.Prepare(world, project.Selected.Version, !project.IsPlaying, Gui.MouseDown(ImGuiMouseButton.Left), () =>
        {
            ModelLibrary models = project.Session.Models;
            return TransformGesture.Begin(world, project.Selected.TopLevel(), project.Selected.Active, g.Pivot, !g.World || scaling, id => EntityBounds(world, models, id));
        });

        if (gesture is not null)
        {
            // The matrices stay as they were when the drag began: ImGuizmo remembers where it grabbed in their coordinates.
            if (drag.Active is null)
            {
                _gizmoView = GizmoView.For(_view, ctx.Camera.Orthographic, drag.Pivot.Position, aspect);
            }

            if (_gizmoView is { } placed)
            {
                // With Ctrl+Shift held the left button drags the selection over surfaces: the gizmo is shown greyed and takes nothing.
                bool surface = drag.Active is null && (_surfaceFrom is not null || (Gui.Ctrl && Gui.Shift));
                Gizmo.SetOrthographic(placed.Orthographic);
                Gizmo.Enable(!surface);
                Matrix4x4 view = placed.View;
                Matrix4x4 projection = placed.Projection;
                Matrix4x4 sent = drag.Pivot.ToMatrix(placed.Origin);
                Matrix4x4 model = sent;
                float* snap = stackalloc float[3];
                snap[0] = snap[1] = snap[2] = g.Step;
                bool changed = Gizmo.Manipulate((float*)&view, (float*)&projection, g.Operation, g.World ? (int)AgzMode.World : (int)AgzMode.Local, (float*)&model, null, g.Snap ? snap : null, null, null);
                bool using3d = Gizmo.IsUsing();
                drag.Observe(using3d);

                if (changed && drag.Active is { } active)
                {
                    // ImGuizmo works in floats relative to the view's origin. Of what it gives back only the part this operation changes is used (a move: the difference of the translations, added to the double position), so
                    // rounding noise never moves or turns the group.
                    GroupOperation operation = g.Operation == (int)AgzOperation.Rotate ? GroupOperation.Rotate : scaling ? GroupOperation.Scale : GroupOperation.Move;
                    Trs pivot = GroupTransform.PivotAfter(drag.Pivot, operation, sent, model);
                    drag.MoveTo(pivot);
                    string verb = operation == GroupOperation.Rotate ? "Rotate" : scaling ? "Scale" : "Move";
                    string what = active.Members.Count == 1 ? world.GetName(active.Members[0]) ?? "entity" : $"{active.Members.Count} entities";
                    SetTransformsCommand? command = SetTransformsCommand.Create(project.WorldRef, active.Evaluate(pivot).Select(e => (e.Entity, e.Local)), $"{verb} {what}");
                    if (command is not null)
                    {
                        project.History.Execute(command);
                    }
                }

                busy = !surface && (using3d || Gizmo.IsOver());
                Gizmo.Enable(true);
            }
        }

        return busy;
    }

    /// <summary>The view cube: clicking a face, an edge or a corner turns the camera to look from there, and dragging it turns the camera. True while it has the pointer.</summary>
    private bool DrawViewCube(EditorContext ctx, Vector2 min, Vector2 size)
    {
        // ImGuizmo takes the cube's handedness, and whether the pointer is over the viewport, from the last Manipulate, which may not have run (nothing selected) or may have had a parallel projection: one with no
        // operation, which draws and changes nothing, gives it a right-handed perspective one.
        Matrix4x4 camera = _view.View;
        Matrix4x4 projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, size.X / size.Y, 0.1f, 100f);
        Matrix4x4 ahead = Matrix4x4.CreateTranslation(_view.Forward * 5f);
        Gizmo.SetOrthographic(false);
        Gizmo.Manipulate((float*)&camera, (float*)&projection, 0, (int)AgzMode.World, (float*)&ahead, null, null, null, null);

        // While it is dragged or turning the cube keeps its own matrix: the camera snaps to what the cube asks (see EditorCamera.LookAlong), which must not feed back into the cube's turn.
        Matrix4x4 view = _cubeView ?? camera;
        Matrix4x4 before = view;
        for (int i = 0; i < 3; i++)
        {
            Gizmo.SetColor((int)AgzColor.AxisX + i, 0xFF000000 | (0x50u << (8 * i)));     // the library makes the faces lighter than the colour it is given
        }

        Gizmo.ViewManipulate((float*)&view, 8f, min.X + size.X - 96, min.Y + 6, 90, 90, 0x00000000);
        bool sound = MathF.Abs(view.GetDeterminant() - 1f) < 0.01f;    // dragged from straight above or below, its first matrix can be flat
        if (view != before && sound)
        {
            ctx.Camera.LookAlong(-new Vector3(view.M13, view.M23, view.M33));
        }

        bool turning = Gizmo.IsUsingViewManipulate();
        _cubeView = turning && sound ? view : null;
        return turning || Gizmo.IsViewManipulateHovered();
    }

    /// <summary>In the corner of an orthographic view or one along an axis: what it is.</summary>
    /// <summary>What the viewport says when no scene file is open and the scene has nothing in it (a game with no entry scene, or a new scene): where to get one.</summary>
    internal static string? EmptyHint(EditorProject project) =>
        project.IsPlaying || project.InPrefabMode || project.ScenePath is not null || project.SceneWorld.Roots().Count > 0
            ? null
            : "No scene is open.\nOpen one with File > Open scene, or double-click a scene in the Assets panel.";

    private static void DrawEmptyHint(EditorProject project, Vector2 min, Vector2 size)
    {
        if (EmptyHint(project) is not { } hint)
        {
            return;
        }

        string[] lines = hint.Split('\n');
        float lineHeight = ImGui.GetTextLineHeightWithSpacing();
        float y = min.Y + ((size.Y - (lineHeight * lines.Length)) * 0.5f);

        // On a plate, so that the grid behind does not cut the words.
        float widest = lines.Max(IconUi.TextWidth);
        float pad = Gui.Scaled(12f);
        Vector2 plateMin = new(min.X + ((size.X - widest) * 0.5f) - pad, y - pad);
        Vector2 plateMax = new(min.X + ((size.X + widest) * 0.5f) + pad, y + (lineHeight * lines.Length) + pad - (lineHeight - ImGui.GetTextLineHeight()));
        ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), Gui.V(plateMin), Gui.V(plateMax), 0xB0201A18, Gui.Scaled(6f), ImDrawFlags.None);
        foreach (string line in lines)
        {
            float width = IconUi.TextWidth(line);
            Vector2 at = new(min.X + ((size.X - width) * 0.5f), y);
            fixed (byte* text = Weft.Interop.Utf8.ToZeroTerminated(line))
            {
                ImGui.ImDrawListAddTextVec2(ImGui.GetWindowDrawList(), Gui.V(at + Vector2.One), 0xC0000000, text, null);
                ImGui.ImDrawListAddTextVec2(ImGui.GetWindowDrawList(), Gui.V(at), 0xFFF0F0F0, text, null);
            }

            y += lineHeight;
        }
    }

    private static void DrawViewName(EditorContext ctx, Vector2 min)
    {
        AxisView? axis = ctx.Camera.Axis;
        if (!ctx.Camera.Orthographic && axis is null)
        {
            return;
        }

        string name = (axis?.ToString() ?? "User") + (ctx.Camera.Orthographic ? " orthographic" : " perspective");
        ImDrawList* draw = ImGui.GetWindowDrawList();
        float padX = Gui.Scaled(8f);
        float padY = Gui.Scaled(4f);
        float w = IconUi.TextWidth(name);
        float h = ImGui.GetTextLineHeight();
        Vector2 boxMin = min + new Vector2(Gui.Scaled(10f), Gui.Scaled(10f));
        Vector2 boxMax = new(boxMin.X + w + (padX * 2f), boxMin.Y + h + (padY * 2f));
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(boxMin), Gui.V(boxMax), 0xCC16181D, Gui.Scaled(5f), ImDrawFlags.None);
        ImGui.ImDrawListAddRect(draw, Gui.V(boxMin), Gui.V(boxMax), 0x55FFFFFF, Gui.Scaled(5f), 1f, ImDrawFlags.None);
        fixed (byte* text = Weft.Interop.Utf8.ToZeroTerminated(name))
        {
            ImGui.ImDrawListAddTextVec2(draw, new ImVec2 { X = boxMin.X + padX, Y = boxMin.Y + padY }, 0xFFF2F4F8, text, null);
        }
    }

    /// <summary>The bounds of an entity's model in its own space, or null for an entity with no model (or one that does not load).</summary>
    private static (Vector3 Min, Vector3 Max)? EntityBounds(World world, ModelLibrary models, Entity entity) =>
        world.TryGet(entity, out ModelRenderer renderer) ? models.BoundsOf(renderer.Model) : null;

    /// <summary>
    /// A selection box dragged from empty space: drawn while the left button is down (Escape or another button cancels it), and on release it selects what <see cref="Picking.InRect"/> finds (Ctrl toggles
    /// those, Shift adds them, otherwise they replace the selection). A press that did not move is a click, which <see cref="Interact"/> handles.
    /// </summary>
    private void DrawSelectionBox(EditorContext ctx, Vector2 size, Vector2 min)
    {
        if (_boxFrom is not { } from)
        {
            return;
        }

        bool cancelled = Gui.MouseDown(ImGuiMouseButton.Right) || Gui.MouseDown(ImGuiMouseButton.Middle) || ctx.Pressed("selection.clear", KeyContext.Viewport);
        bool released = Gui.MouseReleased(ImGuiMouseButton.Left);
        if (cancelled || (!released && !Gui.MouseDown(ImGuiMouseButton.Left)))
        {
            _boxFrom = null;
            return;
        }

        Vector2 to = Vector2.Clamp(Gui.Mouse, min, min + size);
        if (Vector2.Distance(to, from) < 4f)
        {
            if (released)
            {
                _boxFrom = null;
            }

            return;
        }

        Vector2 low = Vector2.Min(from, to);
        Vector2 high = Vector2.Max(from, to);
        if (!released)
        {
            ImDrawList* draw = ImGui.GetWindowDrawList();
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(low), Gui.V(high), 0x3028AAFF, 0f, ImDrawFlags.None);      // ImGui colours are 0xAABBGGRR: orange
            ImGui.ImDrawListAddRect(draw, Gui.V(low), Gui.V(high), 0xFF28AAFF, 0f, 1f, ImDrawFlags.None);
            return;
        }

        _boxFrom = null;
        ModelLibrary models = ctx.Project.Session.Models;
        List<Entity> inside = Picking.InRect(ctx.Project.World, _view, size, low - min, high - min, id => models.BoundsOf(id), ctx.Project.IsPlaying ? null : ctx.Project.Marks.PickableFilter);
        Selection selection = ctx.Project.Selected;
        if (Gui.Ctrl)
        {
            foreach (Entity entity in inside)
            {
                selection.Toggle(entity);
            }
        }
        else if (Gui.Shift)
        {
            foreach (Entity entity in inside)
            {
                selection.Add(entity);
            }
        }
        else
        {
            selection.Set(inside);
        }
    }

    /// <summary>What moves the camera: the mouse (look and fly, pan, zoom) and the keys for the views and for framing the selection. It runs before the frame's overlays, so that they match its image.</summary>
    private void MoveCamera(EditorContext ctx, bool hovered, Vector2 size, float dt)
    {
        EditorCamera camera = ctx.Camera;
        ImGuiIO* io = ImGui.GetIONil();
        Vector2 delta = Gui.N(io->MouseDelta);
        bool rmb = Gui.MouseDown(ImGuiMouseButton.Right);
        if (hovered)
        {
            if (rmb)
            {
                camera.Orbit(-delta.X * 0.005f, -delta.Y * 0.005f);
                float speed = (float)ctx.Preferences.CameraSpeed * (Gui.Shift ? 3f : 1f);
                Vector3 move = default;
                if (ctx.IsHeld("view.fly_forward", KeyContext.ViewportFly)) { move.Z += speed; }
                if (ctx.IsHeld("view.fly_back", KeyContext.ViewportFly)) { move.Z -= speed; }
                if (ctx.IsHeld("view.fly_right", KeyContext.ViewportFly)) { move.X += speed; }
                if (ctx.IsHeld("view.fly_left", KeyContext.ViewportFly)) { move.X -= speed; }
                if (ctx.IsHeld("view.fly_up", KeyContext.ViewportFly)) { move.Y += speed; }
                if (ctx.IsHeld("view.fly_down", KeyContext.ViewportFly)) { move.Y -= speed; }
                camera.Fly(move, dt);
            }
            else if (Gui.MouseDown(ImGuiMouseButton.Middle))
            {
                float scale = 2f * MathF.Tan(camera.FovDegrees * MathF.PI / 360f) / size.Y;
                camera.Pan(delta.X * scale, delta.Y * scale);
            }

            if (io->MouseWheel != 0)
            {
                TerrainTool tool = ctx.Project.TerrainTool;
                if (Gui.Ctrl && !ctx.Project.IsPlaying && tool.Active && tool.Available)
                {
                    tool.Brush.Radius = Math.Clamp(tool.Brush.Radius * MathF.Pow(1.1f, io->MouseWheel), 0.25f, 500f);   // Ctrl and the wheel size the brush
                }
                else
                {
                    camera.Zoom(io->MouseWheel);
                }
            }
        }

        // A gizmo drag keeps the view it began with.
        if (_drag?.Active is not null)
        {
            return;
        }

        KeyContext keys = ctx.ViewportFocused && !rmb ? KeyContext.Viewport : KeyContext.Global;
        if (ctx.Pressed("view.ortho", keys))
        {
            camera.Orthographic = !camera.Orthographic;
        }

        foreach ((string action, AxisView view) in s_axisViews)
        {
            if (ctx.Pressed(action, keys))
            {
                camera.Look(view);
            }
        }

        foreach ((string action, DebugView view) in s_viewKeys)
        {
            if (ctx.Pressed(action, keys))
            {
                ctx.Gizmo.ChangeView(ctx.Project.Session.DebugView, o => o.View = view);
            }
        }

        if (!ctx.Project.IsPlaying && ctx.Pressed("view.frame", keys))
        {
            ctx.FrameSelection(size.X / MathF.Max(size.Y, 1f));
        }
    }

    /// <summary>What is under a point of the image: the icon on top there, else what the ray through it hits.</summary>
    private Entity? Under(EditorContext ctx, Vector2 local, Vector2 size)
    {
        Func<Entity, bool>? pickable = ctx.Project.IsPlaying ? null : ctx.Project.Marks.PickableFilter;
        if (SceneIcons.HitTest(_icons, local, IconRadius, pickable) is { } icon)
        {
            return icon;
        }

        ModelLibrary models = ctx.Project.Session.Models;
        return Picking.Pick(ctx.Project.World, Picking.RayThrough(_view, local, size), id => models.BoundsOf(id), include: pickable);
    }

    /// <summary>Clicks, selection boxes, drags over surfaces and the tool keys.</summary>
    private void Interact(EditorContext ctx, bool hovered, bool gizmoBusy, Vector2 size, Vector2 min)
    {
        bool rmb = Gui.MouseDown(ImGuiMouseButton.Right);
        if (hovered && Gui.MouseClicked(ImGuiMouseButton.Left))
        {
            _pressAt = Gui.Mouse;
        }

        if (hovered && !gizmoBusy)
        {
            // A click that did not drag picks what is under the pointer: Ctrl toggles it, Shift adds it, and a click on nothing clears the selection (unless one of them is held).
            // A click that the playing game's interface took selects nothing.
            bool gameTook = ctx.Project.IsPlaying && (ctx.Project.Session.Ui.WantsMouse || ctx.Project.Session.Ui.WantsPanelPointer);
            if (Gui.MouseReleased(ImGuiMouseButton.Left) && Vector2.Distance(Gui.Mouse, _pressAt) < 4f && !gameTook)
            {
                Selection selection = ctx.Project.Selected;
                if (Under(ctx, Gui.Mouse - min, size) is { } picked)
                {
                    if (Gui.Ctrl)
                    {
                        selection.Toggle(picked);
                    }
                    else if (Gui.Shift)
                    {
                        selection.Add(picked);
                    }
                    else
                    {
                        selection.Set(picked);
                    }
                }
                else if (!Gui.Ctrl && !Gui.Shift)
                {
                    selection.Clear();
                }
            }

            // A left press with Ctrl+Shift drags the selection over surfaces when there is something to move; otherwise a press on empty space (no entity, no icon, not the gizmo) starts a selection box.
            if (Gui.MouseClicked(ImGuiMouseButton.Left) && !rmb)
            {
                if (Gui.Ctrl && Gui.Shift && !ctx.Project.IsPlaying && ctx.Project.Selected.TopLevel().Any(ctx.Project.World.Has<Transform>))
                {
                    _surfaceFrom = Gui.Mouse;
                    _boxFrom = null;
                }
                else
                {
                    _boxFrom = Under(ctx, Gui.Mouse - min, size) is null ? Gui.Mouse : null;
                }
            }
        }

        DragOverSurfaces(ctx, size, min);
        bool boxing = _boxFrom is not null;
        DrawSelectionBox(ctx, size, min);

        // Escape cancels a box being dragged; otherwise it clears the selection. The keymap says which keys; the viewport has to be focused and not flying.
        KeyContext keys = ctx.ViewportFocused && !rmb ? KeyContext.Viewport : KeyContext.Global;
        if (!boxing && ctx.Pressed("selection.clear", keys))
        {
            ctx.Project.Selected.Clear();
        }

        if (!ctx.Project.IsPlaying)
        {
            if (ctx.Pressed("gizmo.move", keys)) { ctx.Gizmo.Operation = (int)AgzOperation.Translate; }
            if (ctx.Pressed("gizmo.rotate", keys)) { ctx.Gizmo.Operation = (int)AgzOperation.Rotate; }
            if (ctx.Pressed("gizmo.scale", keys)) { ctx.Gizmo.Operation = (int)AgzOperation.Scale; }
        }
    }

    /// <summary>
    /// The terrain tool's share of a frame: the brush's ring on the ground under the pointer (following the slope), a stroke that begins with a left press on the terrain, goes on while the button is held (a dab each frame, and
    /// along the pointer's path) and is one step of the history when the button is let go. The right button flies the camera as always and ends a stroke. Escape switches the tool off.
    /// </summary>
    private void Sculpt(EditorContext ctx, bool hovered, Vector2 size, Vector2 min, float dt)
    {
        TerrainTool tool = ctx.Project.TerrainTool;
        bool rmb = Gui.MouseDown(ImGuiMouseButton.Right);
        KeyContext keys = ctx.ViewportFocused && !rmb ? KeyContext.Viewport : KeyContext.Global;
        if (ctx.Pressed("selection.clear", keys))
        {
            tool.Active = false;
            tool.Cancel();
            return;
        }

        PickRay ray = Picking.RayThrough(_view, Vector2.Clamp(Gui.Mouse, min, min + size) - min, size);
        TerrainPick? pick = (hovered || tool.Stroking) && !rmb ? tool.Pick(ray) : null;
        float scale = Math.Clamp(dt * 60f, 0.1f, 4f);
        if (tool.Stroking)
        {
            if (rmb || !Gui.MouseDown(ImGuiMouseButton.Left))
            {
                tool.EndStroke();
            }
            else if (pick is { } held)
            {
                tool.Dab(held.Local, scale);
            }
        }
        else if (pick is { } start && hovered && Gui.MouseClicked(ImGuiMouseButton.Left) && tool.BeginStroke(start.Entity))
        {
            tool.Dab(start.Local, 1f);
        }

        if (pick is { } at && tool.TryGround(at.Entity, out TerrainData ground, out _, out _))
        {
            DrawBrush(tool.Brush, ground, at, min, size);
        }
    }

    // The brush on the ground: its rim and, when it fades, where it is at full strength, each point at the height of the ground under it so that the ring lies on the slope.
    private void DrawBrush(TerrainBrush brush, TerrainData ground, TerrainPick at, Vector2 min, Vector2 size)
    {
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListPushClipRect(draw, Gui.V(min), Gui.V(min + size), true);
        Ring(draw, ground, at, brush.Radius, min, size, 0xFFFFFFFF, 2f);
        if (brush.Falloff > 0.02f)
        {
            Ring(draw, ground, at, brush.Radius * (1f - brush.Falloff), min, size, 0x90FFD070, 1f);
        }

        ImGui.ImDrawListPopClipRect(draw);
    }

    private void Ring(ImDrawList* draw, TerrainData ground, TerrainPick at, float radius, Vector2 min, Vector2 size, uint color, float width)
    {
        if (radius < 0.01f)
        {
            return;
        }

        const int points = 64;
        Vector2? previous = null;
        for (int i = 0; i <= points; i++)
        {
            float angle = i * MathF.Tau / points;
            float x = Math.Clamp(at.Local.X + (MathF.Cos(angle) * radius), 0f, ground.Size);
            float z = Math.Clamp(at.Local.Z + (MathF.Sin(angle) * radius), 0f, ground.Size);
            var world = new Double3(at.Origin.X + x, at.Origin.Y + ground.HeightAt(x, z) + 0.05, at.Origin.Z + z);
            Vector2? screen = SceneIcons.Project(_view, world, size) is { } projected ? min + projected.Position : null;
            if (screen is { } here && previous is { } before)
            {
                ImGui.ImDrawListAddLine(draw, Gui.V(before), Gui.V(here), color, width, ImDrawFlags.None);
            }

            previous = screen;
        }
    }

    /// <summary>The Ctrl+Shift drag: it begins when the pointer has moved a few pixels (a press that does not is a click) and ends when the button is let go (see <see cref="SurfaceDrag"/>).</summary>
    private void DragOverSurfaces(EditorContext ctx, Vector2 size, Vector2 min)
    {
        if (_surfaceFrom is not { } from)
        {
            return;
        }

        bool down = Gui.MouseDown(ImGuiMouseButton.Left);
        if (!down && !Gui.MouseReleased(ImGuiMouseButton.Left))
        {
            EndSurfaceDrag();
            return;
        }

        EditorProject project = ctx.Project;
        ModelLibrary models = project.Session.Models;
        SurfaceDrag drag = _surface!;
        if (!drag.Active && Vector2.Distance(Gui.Mouse, from) >= 4f
            && !drag.Begin(project.World, project.Selected.TopLevel(), project.Selected.Active, ctx.Gizmo.Pivot, project.Selected.Version, id => models.BoundsOf(id)))
        {
            EndSurfaceDrag();
            return;
        }

        PickRay ray = Picking.RayThrough(_view, Vector2.Clamp(Gui.Mouse, min, min + size) - min, size);
        bool cut = drag.Active && !drag.Move(project.WorldRef, project.Selected.Version, !project.IsPlaying, ray, id => models.BoundsOf(id), project.IsPlaying ? null : project.Marks.PickableFilter);
        if (cut || !down)
        {
            EndSurfaceDrag();
        }
    }

    private void EndSurfaceDrag()
    {
        _surface?.End();
        _surfaceFrom = null;
    }

    private void HandleContextMenu(EditorContext ctx, bool hovered, EditorProject project)
    {
        if (project.IsPlaying)
        {
            _rightPressAt = null;
            return;
        }

        if (hovered && Gui.MouseClicked(ImGuiMouseButton.Right))
        {
            _rightPressAt = Gui.Mouse;
        }

        if (_rightPressAt is { } press && Gui.MouseReleased(ImGuiMouseButton.Right))
        {
            _rightPressAt = null;
            if (hovered && Vector2.Distance(Gui.Mouse, press) < 4f && !Gui.AnyPopupOpen())
            {
                Gui.OpenPopup("##viewport_ctx");
            }
        }

        if (!Gui.BeginPopup("##viewport_ctx"))
        {
            return;
        }

        bool hasSelection = project.Selection is not null;
        if (hasSelection)
        {
            if (IconUi.MenuItem(ctx.Icons, IconId.Frame, "Show the selection", ctx.Shortcut("view.frame")))
            {
                ctx.FrameSelection();
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Duplicate, "Duplicate", ctx.Shortcut("edit.duplicate")))
            {
                project.Duplicate(project.Selected.TopLevel());
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Copy, "Copy", ctx.Shortcut("edit.copy")))
            {
                project.Copy(ctx.Clipboard);
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Cut, "Cut", ctx.Shortcut("edit.cut")))
            {
                project.Cut(ctx.Clipboard);
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Delete, "Delete", ctx.Shortcut("edit.delete")))
            {
                project.Delete(project.Selected.TopLevel());
            }

            if (project.Selected.Count == 1 && project.Selection is { } single && !project.World.IsPrefabInstance(single) && !project.World.IsPrefabMember(single))
            {
                if (IconUi.MenuItem(ctx.Icons, IconId.Prefab, "Create prefab..."))
                {
                    ctx.RequestCreatePrefab?.Invoke(single);
                }
            }

            Ui.Separator();
        }

        bool canPaste = ClipboardScene.LooksLikeScene(ctx.Clipboard.GetText());
        if (IconUi.MenuItem(ctx.Icons, IconId.Paste, "Paste", ctx.Shortcut("edit.paste"), canPaste))
        {
            project.Paste(ctx.Clipboard);
        }

        if (IconUi.BeginMenu(ctx.Icons, IconId.New, "Create"))
        {
            HierarchyPanel.CreateMenu(ctx.Icons, project, default)?.Invoke();
            Gui.EndMenu();
        }

        Ui.Separator();
        if (IconUi.BeginMenu(ctx.Icons, IconId.Camera, "Camera"))
        {
            DrawCameraMenu(ctx);
            Gui.EndMenu();
        }

        Gui.EndPopup();
    }
}
