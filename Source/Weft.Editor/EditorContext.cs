using System;
using System.Collections.Generic;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Input;
using Weft.Graphics;
using Weft.Rendering;

namespace Weft.Editor;

/// <summary>What the panels share: the project, the camera, the log, the profiler and the viewport renderer of the current session.</summary>
public sealed class EditorContext(EditorProject project, EditorCamera camera, EditorLog log)
{
    /// <summary>The open project. Opening another project (<see cref="Editing.ProjectHost"/>) replaces it; the rest of the context (the log, the keymap, the gizmo settings) stays.</summary>
    public EditorProject Project { get; set; } = project;

    public EditorCamera Camera { get; } = camera;

    public EditorLog Log { get; } = log;

    /// <summary>The system clipboard that Copy, Cut and Paste of entities use.</summary>
    public IClipboard Clipboard { get; init; } = new SdlClipboard();

    /// <summary>The key bindings of every shortcut and the labels the menus show.</summary>
    public Keymap Keymap { get; init; } = new();

    /// <summary>What the editor remembers between runs (camera speed, snap steps, recent projects, key bindings); in memory only when the context is made without the editor's folder.</summary>
    public EditorPreferences Preferences { get; init; } = EditorPreferences.InMemory();

    /// <summary>The keyboard the shortcuts read: ImGui's, or a fake in tests.</summary>
    public IKeyState Keys { get; init; } = new ImGuiKeyState();

    /// <summary>True on the frame the action's chord went down while <paramref name="focused"/> has the keyboard (see <see cref="Input.Keymap.Pressed"/>).</summary>
    public bool Pressed(string id, KeyContext focused = KeyContext.Global) => Keymap.Pressed(id, focused, Keys);

    /// <summary>True while the action's key is held (see <see cref="Input.Keymap.IsHeld"/>).</summary>
    public bool IsHeld(string id, KeyContext focused) => Keymap.IsHeld(id, focused, Keys);

    /// <summary>The shortcut text a menu item shows for the action, or null when it is unbound.</summary>
    public string? Shortcut(string id) => Keymap.ShortcutText(id);

    public DevOverlay Profiler { get; } = new() { Visible = false };

    /// <summary>Filled by the app each frame: GPU name, timings and the render graph.</summary>
    public DevOverlayData ProfilerData { get; set; } = new();

    /// <summary>The renderer of the current session; null with no GPU (tests) or while the session is being replaced.</summary>
    public ViewportRenderer? Viewport { get; set; }

    /// <summary>The thumbnails of the open project's assets, for the asset browser; null in tests that make a context without the app. Made with the project and disposed before it closes.</summary>
    public Thumbnails.ThumbnailService? Thumbnails { get; set; }

    /// <summary>The preview of the asset selected in the asset browser (an image's texture with its channels and mip levels, a sound's file): shown in the inspector above the import settings. Made with the project and disposed before it closes; null in tests that make a context without the app.</summary>
    public Preview.AssetPreview? Preview { get; set; }

    /// <summary>The clips of the model file selected in the asset browser, playing on a model; null in tests that make a context without the app. Made with the project and disposed before it closes.</summary>
    public Preview.ClipPreview? ClipPreview { get; set; }

    /// <summary>The model that the Skeleton Editor shows its skeleton on, drawn large; null in tests that make a context without the app. Made with the project and disposed before it closes.</summary>
    public Preview.ClipPreview? SkeletonPreview { get; set; }

    /// <summary>The model that the Animation Graph Editor tries its graph on; null in tests that make a context without the app. Made with the project and disposed before it closes.</summary>
    public Preview.ClipPreview? GraphPreview { get; set; }

    /// <summary>The material that the Inspector shows, drawn on a shape; null in tests that make a context without the app. Made with the project and disposed before it closes.</summary>
    public Preview.MaterialPreview? MaterialPreview { get; set; }

    /// <summary>The models of the preview, drawn larger than the asset browser's thumbnails (<see cref="Thumbnails.ThumbnailGpuSource.PreviewSize"/>) by a service of their own; null in tests that make a context without the app.</summary>
    public Thumbnails.ThumbnailService? PreviewModels { get; set; }

    /// <summary>The ImGui id of the dock node the viewport is in (what the graph windows open as a tab of), set by the viewport panel each frame; 0 while it floats.</summary>
    public uint CentralDockId { get; set; }

    /// <summary>Draws the menu of the tab (or title bar) that was just begun, for the panel being drawn: where it can be moved to. Set by the app; null in tests that make a context without it.</summary>
    public Action? TabMenu { get; set; }

    /// <summary>Counts the arrangements of the panels that were chosen: the window of a document that was docked goes beside the viewport again when it changes.</summary>
    public int LayoutVersion { get; set; }

    /// <summary>The renderers of previews and the formats the GPU samples, for the preview of a visual shader's material; null in tests that make a context without the app.</summary>
    public Thumbnails.ThumbnailGpuSource? ThumbnailGpu { get; set; }

    /// <summary>Frees a GPU object once no frame in flight reads it (the frame being drawn does it); null in tests that make a context without the app (the object is then freed at once).</summary>
    public Action<IDisposable>? Defer { get; set; }

    /// <summary>The editor's icons (file types and interface), shared by every project and disposed with the editor, before the device; null in tests that make a context without the app (the panels then draw their text alone).</summary>
    public Icons.EditorIcons? Icons { get; set; }

    /// <summary>What the editor does with files dropped from the system: its progress is shown in the console, and it can be cancelled there. Null in tests that make a context without the app.</summary>
    public Assets.DropFlow? Drops { get; set; }

    /// <summary>The render graph plan of the last viewport frame.</summary>
    public Weft.Rendering.Graph.GraphPlan? Plan => Viewport?.Renderer.LastPlan;

    /// <summary>Set by the viewport panel: it is hovered or focused, so the game (while playing) gets the keyboard and the pointer.</summary>
    public bool ViewportHovered { get; set; }

    /// <summary>The mesh a material being dragged over the viewport would go on (where its model is placed, and the mesh), outlined in the viewport; null when there is none. Set by the viewport panel each frame.</summary>
    public (Weft.Core.Numerics.Trs Placement, Weft.Rendering.ModelPart Part)? DropHighlight { get; set; }

    /// <summary>The character that something is dragged over and the joint it would hang from (see <see cref="Editing.JointDrop"/>), shown while the drag lasts; null for none.</summary>
    public (Weft.Reflection.Entity Character, int Joint)? DropJoint { get; set; }

    /// <summary>Points the camera at what is selected, near enough that it fills the view. Nothing selected, or nothing with a place: the camera stays.</summary>
    /// <param name="aspect">The width of the view over its height.</param>
    public void FrameSelection(float aspect = 1f) => Frame(Project.Selected.TopLevel(), aspect);

    private void Frame(IEnumerable<Weft.Reflection.Entity> entities, float aspect)
    {
        const float smallest = 0.1f; // a coin still fills the view
        if (Editing.Picking.Sphere(Project.World, entities, Project.Session.Models.BoundsOf, smallest) is { } around)
        {
            Camera.Frame(around.Center, around.Radius > smallest ? around.Radius : 1f, aspect); // what has no size (a light, an empty entity) is seen from a few steps away
        }
    }

    // The prefabs that are open, outermost first, each with the view that was left to look at it.
    private readonly List<(Editing.PrefabStageEntry Stage, CameraView Left)> _stageViews = [];

    /// <summary>
    /// Moves the camera along with prefab mode: a prefab that was opened is framed (it is at the origin of a world of its own, wherever the scene was being looked at), and closing it brings back the view that was left. The
    /// viewport calls it every frame.
    /// </summary>
    /// <param name="aspect">The width of the view over its height.</param>
    public void FollowStage(float aspect = 1f)
    {
        IReadOnlyList<Editing.PrefabStageEntry> stages = Project.PrefabStages;
        int same = 0;
        while (same < stages.Count && same < _stageViews.Count && ReferenceEquals(stages[same], _stageViews[same].Stage))
        {
            same++;
        }

        if (same < _stageViews.Count)
        {
            Camera.View = _stageViews[same].Left;
            _stageViews.RemoveRange(same, _stageViews.Count - same);
        }

        for (; same < stages.Count; same++)
        {
            _stageViews.Add((stages[same], Camera.View));
            if (same == stages.Count - 1)
            {
                Project.World.Progress(0f); // it was opened in this frame: nothing has its place yet
                Frame([stages[same].Stage.Root], aspect);
            }
        }
    }

    /// <summary>Forgets the views that prefab mode would come back to: another project was opened.</summary>
    public void ForgetStages() => _stageViews.Clear();

    public bool ViewportFocused { get; set; }

    /// <summary>Set by the visual shader window each frame: it has the keyboard focus, so the shortcuts it shares with the editor (undo, save) are its own (<see cref="KeyContext.Graph"/>).</summary>
    public bool GraphFocused { get; set; }

    /// <summary>
    /// The context the editor's global shortcuts are matched in: <see cref="KeyContext.Graph"/> while a graph window has the focus (it takes the chords it uses), <see cref="KeyContext.Game"/> while the game plays and the viewport
    /// gives it the keyboard, otherwise <see cref="KeyContext.Global"/>.
    /// </summary>
    public KeyContext GlobalShortcutContext => GraphFocused ? KeyContext.Graph : Project.IsPlaying && ViewportFocused ? KeyContext.Game : KeyContext.Global;

    /// <summary>The selection tool of the gizmo.</summary>
    public GizmoSettings Gizmo { get; init; } = new();

    /// <summary>Asks the app to show a message the player must read (a failed Play).</summary>
    public string? Message { get; set; }

    /// <summary>Asks the app to close prefab stages down to the given count (0 exits prefab mode back to the scene), prompting to save if any closing stage is dirty.</summary>
    public Action<int>? RequestExitPrefabStages { get; set; }

    /// <summary>Asks the app to save the active prefab stage, prompting to overwrite if the file changed on disk.</summary>
    public Action? RequestSaveActiveStage { get; set; }

    /// <summary>Asks the app to prompt for a path and save the given entity as a prefab.</summary>
    public Action<Weft.Reflection.Entity>? RequestCreatePrefab { get; set; }

    /// <summary>Opens a <c>.vshd</c> visual shader in the Visual Shader Editor.</summary>
    public Action<string>? OpenMaterialGraph { get; set; }

    /// <summary>Opens a <c>.wagh</c> animation graph in the Animation Graph Editor.</summary>
    public Action<string>? OpenAnimationGraph { get; set; }

    /// <summary>Opens a <c>.wskl</c> skeleton in the Skeleton Editor.</summary>
    public Action<string>? OpenSkeleton { get; set; }

    /// <summary>Opens a <c>.wcur</c> curve in the Curve Editor.</summary>
    public Action<string>? OpenCurve { get; set; }

    /// <summary>Opens the file at a real path (not a virtual one) in the operating system's default application: what a double click on a script or a text source in the asset browser does. The editor sets it; tests set their own.</summary>
    public Action<string>? OpenExternally { get; set; }

    /// <summary>Opens a scene (a virtual path) in place of the one being edited, after the question about unsaved changes.</summary>
    public Action<string>? OpenScene { get; set; }

    /// <summary>The hooks above as the asset browser takes them (<see cref="Assets.AssetBrowserModel.Open"/>).</summary>
    public Assets.OpenHandlers OpenHandlers => new(OpenMaterialGraph, OpenAnimationGraph, OpenExternally, OpenScene, OpenSkeleton, OpenCurve);
}

/// <summary>Which gizmo the viewport draws and how it snaps.</summary>
public sealed class GizmoSettings
{
    public int Operation { get; set; } = (int)Weft.Native.ImGuizmo.AgzOperation.Translate;

    public bool World { get; set; } = true;

    /// <summary>Where a group of selected entities turns and scales around (see <see cref="PivotMode"/>); one entity always uses its own origin.</summary>
    public PivotMode Pivot { get; set; } = PivotMode.Center;

    public bool Snap { get; set; }

    public float MoveStep { get; set; } = 0.5f;

    public float RotateStep { get; set; } = 15f;

    public float ScaleStep { get; set; } = 0.1f;

    /// <summary>The range of the camera's fly speed, in metres per second.</summary>
    public const float MinCameraSpeed = 0.5f;

    /// <summary>The fastest the camera flies, in metres per second.</summary>
    public const float MaxCameraSpeed = 200f;

    /// <summary>The smallest and the largest snap step of a tool (<see cref="Weft.Native.ImGuizmo.AgzOperation"/>): metres to move, degrees to rotate, a factor to scale.</summary>
    public static (float Min, float Max) StepRange(int operation) => (Weft.Native.ImGuizmo.AgzOperation)operation switch
    {
        Weft.Native.ImGuizmo.AgzOperation.Rotate => (0.01f, 180f),
        Weft.Native.ImGuizmo.AgzOperation.Scale => (0.001f, 100f),
        _ => (0.001f, 1000f),
    };

    /// <summary>The snap step of the current tool. A value outside <see cref="StepRange"/> is brought into it, and one that is not a number changes nothing.</summary>
    public float Step
    {
        get => (Weft.Native.ImGuizmo.AgzOperation)Operation switch
        {
            Weft.Native.ImGuizmo.AgzOperation.Rotate => RotateStep,
            Weft.Native.ImGuizmo.AgzOperation.Scale => ScaleStep,
            _ => MoveStep,
        };
        set
        {
            if (float.IsNaN(value))
            {
                return;
            }

            (float min, float max) = StepRange(Operation);
            float step = Math.Clamp(value, min, max);
            switch ((Weft.Native.ImGuizmo.AgzOperation)Operation)
            {
                case Weft.Native.ImGuizmo.AgzOperation.Rotate:
                    RotateStep = step;
                    break;
                case Weft.Native.ImGuizmo.AgzOperation.Scale:
                    ScaleStep = step;
                    break;
                default:
                    MoveStep = step;
                    break;
            }
        }
    }

    /// <summary>The viewport shows the grid on the ground.</summary>
    public bool ShowGrid { get; set; } = true;

    /// <summary>The viewport shows the marks of lights and cameras, and the outlines of what is selected.</summary>
    public bool ShowHelpers { get; set; } = true;

    /// <summary>Which colliders the viewport outlines (see <see cref="Editing.ColliderGizmoMode"/>).</summary>
    public Editing.ColliderGizmoMode Colliders { get; set; } = Editing.ColliderGizmoMode.Selected;

    /// <summary>Which navigation meshes the viewport draws (see <see cref="Editing.NavigationGizmoMode"/>).</summary>
    public Editing.NavigationGizmoMode Navigation { get; set; } = Editing.NavigationGizmoMode.Selected;

    /// <summary>Which particle effects play in the viewport while the scene is edited (see <see cref="Editing.EffectPreviewMode"/>).</summary>
    public Editing.EffectPreviewMode Effects { get; set; } = Editing.EffectPreviewMode.Selected;

    public bool PreferGameCamera { get; set; } = true;

    /// <summary>What was last chosen in the viewport's menus of how the picture is made (see <see cref="ChangeView"/>). Not kept in the preferences.</summary>
    private readonly Weft.Rendering.DebugViewOptions _view = new();

    /// <summary>Changes what <paramref name="session"/> shows of how the picture is made, for the sessions after it too: the choice stays when the game is played and stopped. What a script chooses goes with its session.</summary>
    public void ChangeView(Weft.Rendering.DebugViewOptions session, Action<Weft.Rendering.DebugViewOptions> change)
    {
        change(session);
        change(_view);
    }

    /// <summary>Gives a new <paramref name="session"/> what was chosen before, unless its scripts have chosen already.</summary>
    public void KeepView(Weft.Rendering.DebugViewOptions session)
    {
        if (session.IsDefault)
        {
            session.CopyFrom(_view);
        }
    }
}
