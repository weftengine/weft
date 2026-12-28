using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Editor.Preview;
using Weft.Editor.Skeletons;
using Weft.Editor.Thumbnails;
using Weft.Host.Editing;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// The editor of skeletons (<c>.wskl</c>): the joints and the sockets as a tree, a model that has the skeleton with its joints drawn over it, and beside it what is edited (<see cref="SkeletonInspectorView"/>). The model stands as its
/// skeleton rests, or plays a clip, to see a socket and a mask in motion.
/// </summary>
public sealed unsafe class SkeletonPanel
{
    private const string Id = "Skeleton";
    private const float PickPoints = 9f;
    private const float Nearer = 1.25f; // a body leaves most of the sphere around it empty

    private readonly DocumentWindow _window = new(Id);
    private readonly SkeletonInspectorView _view = new();
    private readonly ImGuiInspectorUi _ui = new();
    private readonly OrbitCamera _camera = new();
    private SkeletonEditorModel? _model;
    private EditorProject? _project;
    private string _filter = "";
    private string? _clip; // the reference of the clip the body plays, null for the pose it rests in
    private bool _names;
    private Vector2? _pressedAt; // where the left button went down in the picture, on nothing
    private bool _reveal; // the tree scrolls to what was picked in the picture

    /// <summary>Whether the window is open.</summary>
    public bool Open { get; set; }

    /// <summary>A document was just opened in it, and it is to be in front.</summary>
    public bool WantsFocus => _window.WantsFocus;

    /// <summary>The skeleton that is edited, or null.</summary>
    internal SkeletonEditorModel? Model => _model;

    /// <summary>Opens the skeleton at <paramref name="path"/> as a tab beside the viewport.</summary>
    public void OpenSkeleton(EditorProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(path);
        Open = true;
        _window.Focus();
        if (ReferenceEquals(project, _project) && _model?.Path == VfsPath.Normalize(path))
        {
            return;
        }

        _project = project;
        _model = new SkeletonEditorModel(project, path);
        _clip = null;
        _filter = "";
        _camera.Reset();
        _window.Dock();
    }

    /// <summary>Closes it: for when the project goes away.</summary>
    public void Close()
    {
        Open = false;
        _model = null;
        _project = null;
    }

    /// <summary>Draws the window when <see cref="Open"/> is true.</summary>
    public void Draw(EditorContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!Open)
        {
            return;
        }

        _model?.Update();
        FollowMove(ctx.Project);
        bool open = Open;
        bool visible = _window.Begin(ctx, _model is null ? "Skeleton" : $"Skeleton - {VfsPath.FileName(_model.Path)}", ref open);
        Open = open;
        if (visible)
        {
            _ui.Icons = ctx.Icons;
            _ui.Thumbnails = ctx.Thumbnails;
            if (_model is null)
            {
                Ui.Text("Open a skeleton (.wskl) in the Asset Browser to edit it. New skeleton from this model, in the menu of a model, makes one.");
            }
            else if (_model.Skeleton is null || ctx.SkeletonPreview is not { } preview)
            {
                _ui.ErrorText(_model.LoadProblem ?? "There is no preview.");
            }
            else
            {
                DrawBody(ctx, _model, preview);
            }
        }

        Ui.End();
    }

    // The file was moved or renamed: the window goes on with it.
    private void FollowMove(EditorProject project)
    {
        if (_model is { LoadProblem: not null } lost && _uid is { IsNone: false } uid && project.Session.World.Assets?.PathOf(uid) is { } moved && moved != lost.Path)
        {
            _model = new SkeletonEditorModel(project, moved);
        }

        _uid = _model?.Skeleton?.Uid ?? _uid;
    }

    private Weft.Core.Assets.AssetUid? _uid;

    private void DrawBody(EditorContext ctx, SkeletonEditorModel model, ClipPreview preview)
    {
        preview.Show(model.Path);
        preview.Edited = model.Skeleton;
        if (_clip is { } clip && AssetPart.TrySplit(clip, out string file, out string name))
        {
            preview.ClipsFrom = file;
            preview.AtRest = false;
            int wanted = preview.Clips.ToList().FindIndex(c => c.Name == name);
            if (wanted >= 0 && wanted != preview.Selected)
            {
                preview.Play(wanted);
            }
        }
        else
        {
            preview.ClipsFrom = null;
            preview.AtRest = true;
        }

        // The picture gets what the two sides leave, and they take less of a narrow window.
        float width = Gui.Available.X;
        float height = Gui.Available.Y;
        float list = Math.Clamp(width * 0.25f, Gui.Scaled(130f), Gui.Scaled(260f));
        float side = Math.Clamp(width * 0.35f, Gui.Scaled(200f), Gui.Scaled(320f));
        if (Gui.BeginChild("joints", new Vector2(list, height), ImGuiChildFlags.ResizeX | ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.HorizontalScrollbar))
        {
            DrawTree(ctx, model);
        }

        Gui.EndChild();
        Gui.SameLine();
        if (Gui.BeginChild("view", new Vector2(MathF.Max(Gui.Scaled(120f), Gui.Available.X - side - Gui.ItemSpacing), height), ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            DrawPicture(ctx, model, preview);
        }

        Gui.EndChild();
        Gui.SameLine();
        if (Gui.BeginChild("edit", new Vector2(0f, height), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
        {
            ImGui.PushTextWrapPos(0f);
            _view.Draw(_ui, model, preview.BodySkeleton.IsEmpty ? [] : preview.BodySockets, preview.Body is { } body ? VfsPath.FileName(body) : null);
            if (_view.Shake)
            {
                preview.Shake();
            }

            DrawModel(ctx, model, preview);
            ImGui.PopTextWrapPos();
        }

        Gui.EndChild();
    }

    // ---- The tree ------------------------------------------------------------------------------------------------------------------------

    private void DrawTree(EditorContext ctx, SkeletonEditorModel model)
    {
        SkeletonAsset skeleton = model.Skeleton!;
        _ = EditorUi.SearchField(ctx.Icons, "##filter", ref _filter, Gui.Available.X, "Find a joint or a socket");
        ReadNames(skeleton);
        if (_filter.Trim() is { Length: > 0 } wanted)
        {
            // What is looked for, one under the other: where it hangs is in the picture.
            for (int i = 0; i < skeleton.Joints.Count; i++)
            {
                if (skeleton.Joints[i].Name.Contains(wanted, StringComparison.OrdinalIgnoreCase) || skeleton.Joints[i].Role is { } role && SkeletonInspectorView.NameOf(role).Contains(wanted, StringComparison.OrdinalIgnoreCase))
                {
                    _ = JointRow(ctx, model, i, ImGuiTreeNodeFlags.Leaf);
                    ImGui.TreePop();
                }
            }

            foreach (ImportSocket socket in skeleton.Sockets.Where(s => s.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
            {
                SocketRow(ctx, model, socket);
            }

            return;
        }

        ILookup<int, int> below = Enumerable.Range(0, skeleton.Joints.Count).ToLookup(i => skeleton.Joints[i].Parent);
        ILookup<string, ImportSocket> sockets = skeleton.Sockets.ToLookup(s => s.Node);
        foreach (ImportSocket socket in sockets[""])
        {
            SocketRow(ctx, model, socket);
        }

        foreach (int root in below[-1])
        {
            Branch(ctx, model, root, below, sockets);
        }

        _reveal = false;
    }

    private void Branch(EditorContext ctx, SkeletonEditorModel model, int joint, ILookup<int, int> below, ILookup<string, ImportSocket> sockets)
    {
        SkeletonAsset skeleton = model.Skeleton!;
        string name = skeleton.Joints[joint].Name;
        bool leaf = !below[joint].Any() && !sockets[name].Any();
        if (_reveal && model.Joint > joint && skeleton.Below(joint).Contains(model.Joint))
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        }

        if (!JointRow(ctx, model, joint, leaf ? ImGuiTreeNodeFlags.Leaf : ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.DefaultOpen))
        {
            return;
        }

        foreach (ImportSocket socket in sockets[name])
        {
            SocketRow(ctx, model, socket);
        }

        foreach (int child in below[joint])
        {
            Branch(ctx, model, child, below, sockets);
        }

        ImGui.TreePop();
    }

    private bool JointRow(EditorContext ctx, SkeletonEditorModel model, int joint, ImGuiTreeNodeFlags flags)
    {
        ReferenceJoint one = model.Skeleton!.Joints[joint];
        Gui.PushId(joint);
        if (model.Weights is { } weights)
        {
            bool isIn = weights[joint] > 0f;
            ImGui.BeginDisabled(model.ReadOnly);
            if (Gui.Checkbox("##in", ref isIn))
            {
                _ = model.SetWeight(joint, isIn ? 1f : 0f, _view.WithBelow);
            }

            ImGui.EndDisabled();
            Gui.Tooltip($"{one.Name}: {weights[joint]:0.##} of it is in the mask");
            Gui.SameLine();
        }

        bool selected = model.Socket is null && model.Joint == joint;
        bool open = Gui.TreeNode("##joint", flags | ImGuiTreeNodeFlags.SpanAvailWidth | (selected ? ImGuiTreeNodeFlags.Selected : ImGuiTreeNodeFlags.None));
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && !ImGui.IsItemToggledOpen())
        {
            model.SelectJoint(joint);
        }

        if (selected && _reveal)
        {
            ImGui.SetScrollHereY(0.5f);
        }

        Gui.SameLine();
        string shown = _shortNames ? ShortName(one.Name) : one.Name;
        Ui.Text(shown); // beside the row and not its label: a name with ## in it is none
        if (shown.Length < one.Name.Length)
        {
            Gui.Tooltip(one.Name);
        }

        if (one.Role is { } role && SkeletonInspectorView.NameOf(role) is var part && !part.Replace(" ", "", StringComparison.Ordinal).Equals(shown, StringComparison.OrdinalIgnoreCase))
        {
            Aside(part);
        }

        foreach (SkeletonConstraint constraint in model.Skeleton.Constraints)
        {
            if (constraint.Joint == one.Name)
            {
                Aside($"goes by {constraint.Source}");
            }
        }

        if (model.Skeleton.Springs.Any(spring => spring.Joint == one.Name))
        {
            Aside("swings");
        }

        Gui.PopId();
        return open;
    }

    /// <summary>The name of a joint without the namespace that an animation program puts before every one: <c>Spine</c> of <c>mixamorig:Spine</c>.</summary>
    internal static string ShortName(string name)
    {
        int colon = name.LastIndexOf(':');
        return colon >= 0 && colon < name.Length - 1 ? name[(colon + 1)..] : name;
    }

    // Whether the list can do with the short names: no two joints have the same one.
    private void ReadNames(SkeletonAsset skeleton)
    {
        if (!ReferenceEquals(_namesOf, skeleton))
        {
            _namesOf = skeleton;
            _shortNames = skeleton.Joints.Select(j => ShortName(j.Name)).Distinct(StringComparer.Ordinal).Count() == skeleton.Joints.Count;
        }
    }

    private SkeletonAsset? _namesOf;
    private bool _shortNames;

    private static void Aside(string text)
    {
        Gui.SameLine();
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        Ui.Text(text);
        ImGui.PopStyleColor(1);
    }

    private static void SocketRow(EditorContext ctx, SkeletonEditorModel model, ImportSocket socket)
    {
        Gui.PushId("socket " + socket.Name);
        Vector2 at = Gui.CursorScreen;
        if (Gui.Selectable("##socket", model.Socket?.Name == socket.Name))
        {
            model.SelectSocket(socket.Name);
        }

        ImGui.SetCursorScreenPos(Gui.V(at));
        IconUi.Inline(ctx.Icons, IconId.Transform);
        Ui.Text(socket.Name);

        Gui.PopId();
    }

    // ---- The picture ---------------------------------------------------------------------------------------------------------------------

    private void DrawPicture(EditorContext ctx, SkeletonEditorModel model, ClipPreview preview)
    {
        SkeletonAsset skeleton = model.Skeleton!;
        Vector2 at = Gui.CursorScreen;
        Vector2 size = Vector2.Max(Gui.Available, new Vector2(16f));
        _ = Gui.InvisibleButton("##picture", size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonMiddle | ImGuiButtonFlags.MouseButtonRight);
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        bool active = ImGui.IsItemActive();

        // The picture is square, and covers the longer side: the camera stands back for the shorter one to hold everything.
        float side = MathF.Max(size.X, size.Y);
        Vector2 corner = at + ((size - new Vector2(side)) * 0.5f);
        JointPlace[] places = SkeletonEditorModel.PlacesOf(skeleton, preview.Skin, preview.Joints);
        (Vector3 min, Vector3 max) = preview.Box ?? BoxOf(places);
        ThumbnailView camera = _camera.View(min, max, side / MathF.Max(MathF.Min(size.X, size.Y), 1f) / Nearer);
        preview.Camera = camera;
        bool drawn = preview.Picture != 0 && !preview.Joints.IsEmpty;
        ThumbnailView view = drawn ? preview.View : camera; // the joints are drawn where the picture has them

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.PushClipRect(Gui.V(at), Gui.V(at + size), true);
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + size), ThumbnailGpu.Background, 4f, ImDrawFlags.None);
        if (drawn)
        {
            ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = preview.Picture }, Gui.V(corner), Gui.V(corner + new Vector2(side)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        }

        SkeletonOverlay.Point[] points = SkeletonOverlay.PointsOf(skeleton, places, view, corner, side);
        int near = hovered && (!active || ImGui.IsItemActivated()) ? SkeletonOverlay.Nearest(points, Gui.Mouse, Gui.Scaled(PickPoints)) : -1;
        int marked = model.Socket is { } socket ? skeleton.Joints.Count + skeleton.Sockets.ToList().FindIndex(s => s.Name == socket.Name) : model.Joint;
        SkeletonOverlay.Draw(draw, skeleton, points, model.Weights, marked, near, _names, view, corner, side, at.X + size.X);
        ImGui.PopClipRect();
        Input(model, points, view, view.Center - camera.Center, side, hovered, active, near, min, max);
        if (preview.Problem is { } problem)
        {
            ImGui.SetCursorScreenPos(Gui.V(at + Gui.Scaled(8f, 8f)));
            _ui.ErrorText(problem);
        }
    }

    private void Input(SkeletonEditorModel model, SkeletonOverlay.Point[] points, in ThumbnailView view, Vector3 travelled, float side, bool hovered, bool active, int near, Vector3 min, Vector3 max)
    {
        int joints = model.Skeleton!.Joints.Count;
        if (near >= 0)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (Gui.MouseClicked(ImGuiMouseButton.Left))
            {
                if (near >= joints)
                {
                    model.SelectSocket(model.Skeleton.Sockets[near - joints].Name);
                }
                else
                {
                    model.SelectJoint(near);
                }

                _reveal = true;
            }
        }

        // A click on nothing, and not the start of a turn, selects nothing.
        if (hovered && Gui.MouseClicked(ImGuiMouseButton.Left))
        {
            _pressedAt = near < 0 ? Gui.Mouse : null;
        }
        else if (Gui.MouseReleased(ImGuiMouseButton.Left) && _pressedAt is { } pressed)
        {
            _pressedAt = null;
            if (Vector2.Distance(Gui.Mouse, pressed) < 4f)
            {
                model.SelectJoint(-1);
            }
        }

        var delta = Gui.N(ImGui.GetIONil()->MouseDelta);
        if (active && delta != Vector2.Zero)
        {
            if (Gui.MouseDown(ImGuiMouseButton.Left))
            {
                _camera.Orbit(delta.X * -0.01f, delta.Y * 0.01f);
            }
            else
            {
                _camera.Pan(view, delta / side);
            }
        }

        if (!hovered)
        {
            return;
        }

        float wheel = ImGui.GetIONil()->MouseWheel;
        if (wheel != 0f)
        {
            _camera.ZoomBy(MathF.Pow(1.15f, wheel));
        }

        if (Gui.KeyPressed(ImGuiKey.ImGuiKeyF) && !ImGui.GetIONil()->WantTextInput)
        {
            int marked = model.Socket is { } socket ? joints + model.Skeleton.Sockets.ToList().FindIndex(s => s.Name == socket.Name) : model.Joint;
            if (marked >= 0)
            {
                _camera.LookAt(points[marked].Place.Position - travelled, // the camera goes along with a body that walks
                     Vector3.Distance(min, max) * 0.08f, min, max);
            }
            else
            {
                _camera.Reset();
            }
        }
    }

    private static (Vector3 Min, Vector3 Max) BoxOf(JointPlace[] places) =>
        (places.Aggregate(new Vector3(float.MaxValue), (min, place) => Vector3.Min(min, place.Position)), places.Aggregate(new Vector3(float.MinValue), (max, place) => Vector3.Max(max, place.Position)));

    // ---- The model it is seen on ---------------------------------------------------------------------------------------------------------

    private void DrawModel(EditorContext ctx, SkeletonEditorModel model, ClipPreview preview)
    {
        AssetCatalog catalog = ctx.Project.Catalog;
        _ui.Heading("Seen on");
        ClipPreviewView.DrawBody(ctx, _ui, preview, "Model");
        var clip = new AssetFieldView(_clip is null ? AssetFieldView.NoneText : AssetCatalog.NameOf(_clip), _clip, Broken: false, Mixed: false, CanShow: false, Placeholder: "The pose it rests in");
        AssetFieldResult result = _ui.AssetReference("Clip", in clip, catalog.PickerFor(AssetCatalog.ClipType));
        if (result.Action == AssetFieldAction.Clear)
        {
            _clip = null;
        }
        else if (result.Action is AssetFieldAction.Pick or AssetFieldAction.Drop && result.Path is { } picked)
        {
            _clip = AssetPart.TrySplit(picked, out _, out _) ? picked : catalog.ClipsOf(picked) is [string first, ..] ? AssetPart.Join(picked, first) : _clip;
            preview.Playing = true;
        }

        if (_clip is not null)
        {
            ClipPreviewView.DrawTransport(ctx, preview);
        }

        _ = _ui.Toggle("Names", ref _names, mixed: false);
        _ui.Tooltip("Writes the name of every joint in the picture.");
        _ui.BeginDisabled(model.ReadOnly || preview.Skin is null);
        if (_ui.Button("Take its joints", IconId.Refresh))
        {
            _ = model.TakeJoints(preview.Skin!);
        }

        _ui.EndDisabled();
        _ui.Tooltip("For a model that has changed: the skeleton gets the joints of the model it is seen on and the pose they rest in. What the joints are in a person, the sockets, the masks, the constraints and what swings stay.");
        string[] users = [.. catalog.KnownUsersOf(model.Path, model.Skeleton!.Uid)];
        _ui.Text(users.Length == 0 ? "No model names this skeleton in its import settings yet." : $"Used by {string.Join(", ", users.Select(VfsPath.FileName))}.");
    }
}
