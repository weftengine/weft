using System;
using System.Numerics;
using Weft.Content.FileSystem;
using Weft.Core.Assets;
using Weft.DevTools;
using Weft.Editor.Curves;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Editor.Inspector;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>The editor of curves (<c>.wcur</c>): the curve with its keys over a grid (<see cref="CurveCanvas"/>), and beside it the numbers of what is selected (<see cref="CurveInspectorView"/>).</summary>
public sealed unsafe class CurvePanel
{
    private const string Id = "Curve";

    private readonly DocumentWindow _window = new(Id);
    private readonly ImGuiInspectorUi _ui = new();
    private readonly CurveCanvas _canvas = new();
    private CurveEditorModel? _model;
    private EditorProject? _project;
    private AssetUid _uid;

    /// <summary>Whether the window is open.</summary>
    public bool Open { get; set; }

    /// <summary>A document was just opened in it, and it is to be in front.</summary>
    public bool WantsFocus => _window.WantsFocus;

    /// <summary>The curve that is edited, or null.</summary>
    internal CurveEditorModel? Model => _model;

    /// <summary>The picture of the curve.</summary>
    internal CurveCanvas Canvas => _canvas;

    /// <summary>Opens the curve at <paramref name="path"/> as a tab beside the viewport.</summary>
    public void OpenCurve(EditorProject project, string path)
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
        _model = new CurveEditorModel(project, path);
        _canvas.Reset();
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
        bool visible = _window.Begin(ctx, _model is null ? "Curve" : $"Curve - {VfsPath.FileName(_model.Path)}", ref open);
        Open = open;
        if (visible)
        {
            _ui.Icons = ctx.Icons;
            _ui.Thumbnails = ctx.Thumbnails;
            if (_model is null)
            {
                Ui.Text("Open a curve (.wcur) in the Asset Browser to edit it.");
            }
            else if (_model.Curve is null)
            {
                _ui.ErrorText(_model.LoadProblem ?? "The curve could not be read.");
            }
            else
            {
                Shortcuts(ctx, _model);
                DrawToolbar(ctx, _model);
                DrawBody(ctx, _model);
            }
        }

        Ui.End();
    }

    // The file was moved or renamed: the window goes on with it.
    private void FollowMove(EditorProject project)
    {
        if (_model is { LoadProblem: not null } lost && !_uid.IsNone && project.Session.World.Assets?.PathOf(_uid) is { } moved && moved != lost.Path)
        {
            _model = new CurveEditorModel(project, moved);
        }

        _uid = _model is { Curve: not null } ? _model.Uid : _uid;
    }

    private void Shortcuts(EditorContext ctx, CurveEditorModel model)
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) || ImGui.IsAnyItemActive() || Gui.AnyPopupOpen())
        {
            return;
        }

        if (ctx.Pressed("graph.delete", KeyContext.Graph))
        {
            _ = model.RemoveSelected();
        }
        else if (ctx.Pressed("view.frame", KeyContext.Viewport))
        {
            _canvas.FrameSelection(model);
        }
        else if (Gui.Ctrl && Gui.KeyPressed(ImGuiKey.ImGuiKeyA))
        {
            model.SelectAll();
        }
    }

    private void DrawToolbar(EditorContext ctx, CurveEditorModel model)
    {
        if (EditorUi.ToolButton(ctx.Icons, IconId.Frame, "frame", "Show the selected keys, or the whole curve", ctx.Shortcut("view.frame")))
        {
            _canvas.FrameSelection(model);
        }

        Gui.SameLine();
        ImGui.BeginDisabled(model.ReadOnly);
        if (EditorUi.ToolButton(ctx.Icons, IconId.Curve, "shape", "Begin again from a shape, with the times and the values of this curve", text: "Shape", menu: true))
        {
            Gui.OpenMenu("shapes");
        }

        ImGui.EndDisabled();
        DrawShapes(model);
        Gui.SameLine();
        ImGui.AlignTextToFramePadding();
        EditorUi.Muted(model.ReadOnly ? "It is in a package that cannot be written to" : "Double click: add a key    Ctrl: to the grid    Shift: along one axis");
    }

    private static void DrawShapes(CurveEditorModel model)
    {
        if (!Gui.BeginPopup("shapes"))
        {
            return;
        }

        Vector2 picture = Gui.Scaled(56f, 36f);
        ImDrawList* draw = ImGui.GetWindowDrawList();
        foreach (CurveShape shape in CurveShape.All)
        {
            Vector2 at = Gui.CursorScreen;
            Gui.PushId(shape.Name);
            float width = picture.X + Gui.Scaled(20f) + IconUi.TextWidth(shape.Name);
            if (Gui.Selectable("##shape", new Vector2(width, picture.Y)))
            {
                _ = model.SetShape(shape);
            }

            Gui.PopId();
            CurveCanvas.DrawSmall(draw, shape.Curve, at + Gui.Scaled(2f, 2f), picture - Gui.Scaled(4f, 4f));
            CurveCanvas.Write(draw, at + new Vector2(picture.X + Gui.Scaled(8f), (picture.Y - ImGui.GetTextLineHeight()) * 0.5f), shape.Name, EditorTheme.Text.ToAbgr());
        }

        Gui.EndPopup();
    }

    private void DrawBody(EditorContext ctx, CurveEditorModel model)
    {
        float height = Gui.Available.Y;
        float side = Math.Clamp(Gui.Available.X * 0.35f, Gui.Scaled(200f), Gui.Scaled(300f));
        if (Gui.BeginChild("plot", new Vector2(MathF.Max(Gui.Scaled(120f), Gui.Available.X - side - Gui.ItemSpacing), height), ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            _canvas.Draw(ctx.Icons, model);
        }

        Gui.EndChild();
        Gui.SameLine();
        if (Gui.BeginChild("edit", new Vector2(0f, height), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
        {
            ImGui.PushTextWrapPos(0f);
            CurveInspectorView.Draw(_ui, model);
            ImGui.PopTextWrapPos();
        }

        Gui.EndChild();
    }
}
