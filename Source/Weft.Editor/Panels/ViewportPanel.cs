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

    public void Draw(EditorContext ctx, Frame? frame, float density, float deltaSeconds)
    {
        Wanted = false;
        WindowRect = null;
        ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2());
        bool visible = Ui.Begin("Viewport", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(1);
        ctx.CentralDockId = ImGui.GetWindowDockID();
        if (!visible)
        {
            ctx.ViewportHovered = false;
            ctx.ViewportFocused = false;
            Ui.End();
            return;
        }

        WindowRect = (Gui.N(ImGui.GetWindowPos()), Gui.N(ImGui.GetWindowSize()));
        PrefabBreadcrumb.Draw(ctx, "viewport_crumb");
        DrawOptions(ctx);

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

        uint index = renderer.Acquire(frame, (uint)(size.X * density), (uint)(size.Y * density));
        Wanted = true;
        ImGui.Image(new ImTextureRef { TexID = index }, Gui.V(size), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 });
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        DrawEmptyHint(ctx.Project, min, size);
        ctx.ViewportHovered = hovered;
        ctx.ViewportFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        HandleDrop(ctx, renderer, min, size);

        EditorProject project = ctx.Project;
        bool gameView = project.IsPlaying && renderer.UsedGameCamera;
        bool held = project.Debugging.Holding; // the game is stopped in the debugger: nothing here may reach it or change it
        if (project.IsPlaying && !held)
        {
            _gamePointer.Forward(project.Session.Ui, (Gui.Mouse - min) * density, hovered, ctx.Host.IO->MouseWheel);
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

            _icons = !project.IsPlaying && ctx.Gizmo.ShowHelpers ? SceneIcons.Layout(project.World, _view, size, IconRadius) : [];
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
        }
        else
        {
            EndSurfaceDrag();
        }

        Ui.End();
    }

    private static void DrawOptions(EditorContext ctx)
    {
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImVec2 barMin = ImGui.GetCursorScreenPos();
        float barWidth = Gui.Available.X;
        ImGuiStyle* style = ImGui.GetStyle();
        float barHeight = ImGui.GetFrameHeight() + (style->FramePadding.Y * 2f);

        // The bar's background is drawn last, behind the tools (channel 0), because how many lines the tools take is known only when they have been laid out: what does not fit goes on a second line, and the bar grows to hold it.
        ImGui.ImDrawListChannelsSplit(draw, 2);
        ImGui.ImDrawListChannelsSetCurrent(draw, 1);
        ImGui.SetCursorScreenPos(new ImVec2 { X = barMin.X + style->FramePadding.X, Y = barMin.Y + style->FramePadding.Y });

        GizmoSettings g = ctx.Gizmo;
        float frame = ImGui.GetFrameHeight();
        float spacing = ImGui.GetStyle()->ItemInnerSpacing.X;
        float field = Gui.Scaled(76f);
        float button = frame + 6f;
        float gap = ImGui.GetStyle()->ItemSpacing.X;
        float separator = 1f + (2f * gap);                                   // a Separate() takes this much room
        float Combo(string longest) => IconUi.TextWidth(longest) + (ImGui.GetStyle()->FramePadding.X * 2f) + ImGui.GetFrameHeight();

        // What does not fit on the line goes on the next, which starts where the first did.
        bool wrapped = false;
        void Next(float width)
        {
            Gui.SameLine();
            wrapped = Gui.Available.X < width;
            if (wrapped)
            {
                ImGui.NewLine();
                ImGui.SetCursorScreenPos(new ImVec2 { X = barMin.X + style->FramePadding.X, Y = ImGui.GetCursorScreenPos().Y });
            }
        }

        // A thin line between the groups of tools (none at the start of a line).
        void Separate()
        {
            if (wrapped)
            {
                wrapped = false;
                return;
            }

            Gui.SameLine();
            Vector2 at = Gui.CursorScreen;
            ImGui.Dummy(new ImVec2 { X = 1f, Y = frame });
            ImGui.ImDrawListAddLine(draw, new ImVec2 { X = at.X, Y = at.Y + 2f }, new ImVec2 { X = at.X, Y = at.Y + frame - 2f }, ImGui.GetColorU32Col(ImGuiCol.Border, 1f), 1f, ImDrawFlags.None);
            Gui.SameLine();
        }

        bool Mode(IconId icon, string name, string action, AgzOperation op)
        {
            bool pressed = ToggleButton(ctx, icon, action, name, ctx.Shortcut(action), g.Operation == (int)op); // the shortcut follows a rebinding
            if (pressed)
            {
                g.Operation = (int)op;
            }

            Gui.SameLine();
            return pressed;
        }

        // The transform tools.
        Mode(IconId.Move, "Move", "gizmo.move", AgzOperation.Translate);
        Mode(IconId.Rotate, "Rotate", "gizmo.rotate", AgzOperation.Rotate);
        Mode(IconId.Scale, "Scale", "gizmo.scale", AgzOperation.Scale);

        // The terrain tool, for a selected terrain: sculpting and painting with a brush in the viewport (the brush is set in the inspector).
        TerrainTool terrainTool = ctx.Project.TerrainTool;
        if (!ctx.Project.IsPlaying && terrainTool.Available)
        {
            Next(separator + button);
            Separate();
            if (ToggleButton(ctx, IconId.Body, "terrain.tool", terrainTool.Active ? "Terrain tool on: drag over the terrain to sculpt or paint with the brush (click to switch it off)" : "Terrain tool: sculpt and paint the selected terrain with a brush", null, terrainTool.Active))
            {
                terrainTool.Active = !terrainTool.Active;
                if (!terrainTool.Active)
                {
                    terrainTool.Cancel();
                }
            }
        }

        // The space of the gizmo and its pivot.
        Next(separator + button + gap + Combo("Pivot: Individual"));
        Separate();
        if (ToggleButton(ctx, IconId.World, "gizmo.world", g.World ? "World axes (click for the object's own)" : "Local axes (click for the world's)", null, g.World))
        {
            g.World = !g.World;
        }

        Gui.SameLine();
        int pivot = (int)g.Pivot;
        ImGui.SetNextItemWidth(IconUi.TextWidth("Pivot: Individual") + (ImGui.GetStyle()->FramePadding.X * 2f) + ImGui.GetFrameHeight()); // the longest choice and the arrow
        if (Ui.Combo("##pivot", ref pivot, "Pivot: Center", "Pivot: Active", "Pivot: Individual"))
        {
            g.Pivot = (PivotMode)pivot;
        }

        Gui.Tooltip("What the gizmo turns and scales around when several entities are selected.");

        // Snapping and its step.
        Next(separator + button + spacing + field);
        Separate();
        if (ToggleButton(ctx, IconId.Snap, "gizmo.snap", g.Snap ? "Snap on (click to turn it off)" : "Snap off (click to snap to the step)", null, g.Snap))
        {
            g.Snap = !g.Snap;
        }

        Gui.SameLine(spacing);
        float step = g.Step;
        (float least, float most) = GizmoSettings.StepRange(g.Operation);
        (float pace, string format, string what) = (AgzOperation)g.Operation switch
        {
            AgzOperation.Rotate => (0.5f, "%.4g deg", "Degrees a rotation snaps to"),
            AgzOperation.Scale => (0.005f, "x %.4g", "The factor a scale snaps to"),
            _ => (0.01f, "%.4g m", "Metres a move snaps to"),
        };
        ImGui.SetNextItemWidth(field);
        if (Gui.DragFloat("##step", ref step, pace, least, most, format))
        {
            g.Step = step;
        }

        Gui.Tooltip(what + " (drag, or Ctrl+click to type). Each tool has its own.");

        // The view.
        Next(separator + button);
        Separate();
        if (ToggleButton(ctx, IconId.Visible, "view.helpers", g.ShowHelpers ? "Helpers shown: icons of lights and cameras, outlines (click to hide)" : "Helpers hidden (click to show icons of lights and cameras, outlines)", null, g.ShowHelpers))
        {
            g.ShowHelpers = !g.ShowHelpers;
        }

        Next(Combo("Colliders: Selected"));
        int colliders = (int)g.Colliders;
        ImGui.SetNextItemWidth(Combo("Colliders: Selected"));
        if (Ui.Combo("##colliders", ref colliders, "Colliders: Off", "Colliders: Selected", "Colliders: All"))
        {
            g.Colliders = (ColliderGizmoMode)colliders;
        }

        Gui.Tooltip("Which colliders the viewport outlines: none, those of the selected entities (bright green; triggers yellow), or every collider of the scene (the others dim).");

        Next(Combo("Show"));
        DrawShowMenu(g);

        Next(button);
        bool ortho = ctx.Camera.Orthographic;
        if (ToggleButton(ctx, IconId.Ortho, "view.ortho", ortho ? "Orthographic view (click for perspective)" : "Perspective view (click for orthographic)", ctx.Shortcut("view.ortho"), ortho))
        {
            ctx.Camera.Orthographic = !ortho;
        }

        if (ctx.Project.IsPlaying)
        {
            Next(button);
            bool game = g.PreferGameCamera;
            if (ToggleButton(ctx, IconId.MainCamera, "view.game_camera", game ? "Looking through the game's camera (click for the editor's)" : "Looking through the editor's camera (click for the game's)", null, game))
            {
                g.PreferGameCamera = !game;
            }
        }

        // How fast the camera flies.
        Next(separator + frame + spacing + field);
        Separate();
        ImGui.AlignTextToFramePadding();
        IconUi.Inline(ctx.Icons, IconId.Speed, field: true);
        float fly = (float)ctx.Preferences.CameraSpeed;
        ImGui.SetNextItemWidth(field);
        if (Gui.DragFloat("##speed", ref fly, 0.1f, GizmoSettings.MinCameraSpeed, GizmoSettings.MaxCameraSpeed, "%.1f m/s") && float.IsFinite(fly))
        {
            ctx.Preferences.CameraSpeed = Math.Round(Math.Clamp(fly, GizmoSettings.MinCameraSpeed, GizmoSettings.MaxCameraSpeed), 3);
        }

        Gui.Tooltip("Camera speed: how fast it flies (hold the right mouse button; Shift is three times as fast).");

        // The background, now that the last line is known.
        float bottom = Math.Max(barMin.Y + barHeight, ImGui.GetItemRectMax().Y + style->FramePadding.Y);
        ImVec2 barMax = new() { X = barMin.X + barWidth, Y = bottom };
        ImGui.ImDrawListChannelsSetCurrent(draw, 0);
        ImGui.ImDrawListAddRectFilled(draw, barMin, barMax, ImGui.GetColorU32Col(ImGuiCol.MenuBarBg, 1f), 0f, ImDrawFlags.None);
        ImGui.ImDrawListAddLine(draw, new ImVec2 { X = barMin.X, Y = barMax.Y }, barMax, ImGui.GetColorU32Col(ImGuiCol.Border, 1f), 1f, ImDrawFlags.None);
        ImGui.ImDrawListChannelsMerge(draw);
    }

    /// <summary>
    /// The <i>Show</i> list of the toolbar: what the viewport draws besides the scene that has three choices, each as a group of Off, Selected and All: the navigation meshes, and the particle effects that play while editing.
    /// One list instead of one for each, so that the toolbar stays short (the Navigation menu and the Effects menu change the same settings).
    /// </summary>
    private static void DrawShowMenu(GizmoSettings g)
    {
        ImGui.SetNextItemWidth(IconUi.TextWidth("Show") + (ImGui.GetStyle()->FramePadding.X * 2f) + ImGui.GetFrameHeight());
        fixed (byte* label = Weft.Interop.Utf8.ToZeroTerminated("##show"))
        fixed (byte* shown = Weft.Interop.Utf8.ToZeroTerminated("Show"))
        {
            if (ImGui.BeginCombo(label, shown, ImGuiComboFlags.HeightLargest))
            {
                Gui.SeparatorText("Navigation meshes");
                foreach ((NavigationGizmoMode mode, string text) in new[] { (NavigationGizmoMode.Off, "Off"), (NavigationGizmoMode.Selected, "Selected"), (NavigationGizmoMode.All, "All") })
                {
                    if (Gui.MenuItem(text + "##navigation", null, g.Navigation == mode, true))
                    {
                        g.Navigation = mode;
                    }
                }

                Gui.SeparatorText("Particle effects (preview)");
                foreach ((EffectPreviewMode mode, string text) in new[] { (EffectPreviewMode.Off, "Off"), (EffectPreviewMode.Selected, "Selected"), (EffectPreviewMode.All, "All") })
                {
                    if (Gui.MenuItem(text + "##effects", null, g.Effects == mode, true))
                    {
                        g.Effects = mode;
                    }
                }

                ImGui.EndCombo();
            }
        }

        Gui.Tooltip($"What the viewport shows besides the scene. Navigation meshes: {g.Navigation} (none, those of the selected volumes, or every volume's, with the boxes of every volume, area and obstacle). Particle effects: {g.Effects} (what plays while the scene is edited: nothing, the selected emitters, or every emitter).");
    }

    /// <summary>An icon button that stays lit in the accent colour while it is on, with a tooltip that names it and its shortcut. True when it was pressed.</summary>
    private static bool ToggleButton(EditorContext ctx, IconId icon, string id, string name, string? shortcut, bool on)
    {
        if (on)
        {
            EditorTheme.PushAccentButton();
        }

        bool pressed = IconUi.IconButton(ctx.Icons, icon, id, name, shortcut);
        if (on)
        {
            EditorTheme.PopAccentButton();
        }

        return pressed;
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
                if (Picking.PickPart(project.World, Picking.RayThrough(renderer.Camera, Gui.Mouse - min, size), project.Session.Models.PartsOf) is { } part
                    && !new Inspector.InspectorEditor(project).SetAnimation([part.Entity], path, out string? refusal) && refusal is not null)
                {
                    ctx.Message = refusal;
                }
            }
            else if (AssetFormats.Effect.Matches(path))
            {
                ctx.Project.CreateEffectEmitter(path, default, Place(ctx, renderer, Gui.Mouse - min, size));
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
        MaterialDropPlan plan = MaterialDrop.Plan(project, Picking.PickPart(project.World, ray, models.PartsOf), Gui.Shift);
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
        Entity? under = hovered && !_overlayBusy ? SceneIcons.HitTest(_icons, Gui.Mouse - min, IconRadius) : null;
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

    private bool DrawGizmo(EditorContext ctx, Vector2 min, Vector2 size)
    {
        EditorProject project = ctx.Project;
        World world = project.World;
        float aspect = size.X / size.Y;

        Gizmo.SetDrawlist(ImGui.GetWindowDrawList());
        Gizmo.SetRect(min.X, min.Y, size.X, size.Y);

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
        fixed (byte* text = Weft.Interop.Utf8.ToZeroTerminated(name))
        {
            Vector2 at = min + new Vector2(8f, 6f);
            ImGui.ImDrawListAddTextVec2(ImGui.GetWindowDrawList(), Gui.V(at + Vector2.One), 0xC0000000, text, null);
            ImGui.ImDrawListAddTextVec2(ImGui.GetWindowDrawList(), Gui.V(at), 0xFFF0F0F0, text, null);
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
        List<Entity> inside = Picking.InRect(ctx.Project.World, _view, size, low - min, high - min, id => models.BoundsOf(id));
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
        ImGuiIO* io = ctx.Host.IO;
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

        if (!ctx.Project.IsPlaying && ctx.Pressed("view.frame", keys))
        {
            ModelLibrary models = ctx.Project.Session.Models;
            if (Picking.Sphere(ctx.Project.World, ctx.Project.Selected.TopLevel(), id => models.BoundsOf(id)) is { } around)
            {
                camera.Frame(around.Center, around.Radius, size.X / MathF.Max(size.Y, 1f));
            }
        }
    }

    /// <summary>What is under a point of the image: the icon on top there, else what the ray through it hits.</summary>
    private Entity? Under(EditorContext ctx, Vector2 local, Vector2 size)
    {
        if (SceneIcons.HitTest(_icons, local, IconRadius) is { } icon)
        {
            return icon;
        }

        ModelLibrary models = ctx.Project.Session.Models;
        return Picking.Pick(ctx.Project.World, Picking.RayThrough(_view, local, size), id => models.BoundsOf(id));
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
            if (Gui.MouseReleased(ImGuiMouseButton.Left) && Vector2.Distance(Gui.Mouse, _pressAt) < 4f)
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
        bool cut = drag.Active && !drag.Move(project.WorldRef, project.Selected.Version, !project.IsPlaying, ray, id => models.BoundsOf(id));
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
}
