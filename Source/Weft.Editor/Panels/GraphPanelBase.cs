using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// What the two graph editors (the visual shader and the animation graph) have in common: a window that opens as a tab beside the viewport and is focused, a toolbar of icon buttons, the node canvas, a side panel
/// with a splitter and a status strip. The subclasses say what the graph is (its model and kind of nodes), what goes in its nodes, and what the side panel shows.
/// </summary>
public abstract unsafe class GraphPanelBase(string name, string id, GraphKind kind, string emptyText) : IDisposable
{
    private const float SplitterWidth = 6f;

    private GraphEditorModel? _model;
    private EditorProject? _project;
    private readonly Dictionary<string, GraphCanvas> _canvases = new(StringComparer.Ordinal); // one for each graph that was entered: each keeps its view and its selection
    private int _seenAssets;
    private readonly DocumentWindow _window = new(id);
    private float _sideWidth = 320f;
    private bool _showCode;
    private byte[] _code = [0];
    private string? _codeText;

    /// <summary>Whether the window is open.</summary>
    public bool Open { get; set; }

    /// <summary>A document was just opened in it, and it is to be in front.</summary>
    public bool WantsFocus => _window.WantsFocus;

    /// <summary>Path of the graph file that is open, or null.</summary>
    public string? CurrentPath => _model?.Path;

    /// <summary>The graph being edited, or null.</summary>
    internal GraphEditorModel? Model => _model;

    /// <summary>The canvas, or null while no graph is open.</summary>
    internal GraphCanvas? Canvas => _model is { } model ? CanvasOf(model) : null;

    // The canvas of the graph that is edited.
    private GraphCanvas CanvasOf(GraphEditorModel model)
    {
        string level = string.Join('/', model.Level);
        if (!_canvases.TryGetValue(level, out GraphCanvas? canvas))
        {
            _canvases[level] = canvas = new GraphCanvas(model.IsMachine ? GraphKind.Machine : Kind, CreateHooks());
        }

        return canvas;
    }

    private void DisposeCanvases()
    {
        foreach (GraphCanvas canvas in _canvases.Values)
        {
            canvas.Dispose();
        }

        _canvases.Clear();
    }

    private void PlaceAll()
    {
        foreach (GraphCanvas canvas in _canvases.Values)
        {
            canvas.PlaceAll();
        }
    }

    /// <summary>The context of the frame being drawn (for the hooks the canvas calls).</summary>
    internal EditorContext? Ctx { get; private set; }

    /// <summary>The kind of nodes this editor has.</summary>
    internal GraphKind Kind { get; } = kind;

    /// <summary>The window's title without the file: what the tab says while no graph is open.</summary>
    protected string Name { get; } = name;

    /// <summary>Frees what the canvas holds.</summary>
    public void Dispose()
    {
        Close();
        GC.SuppressFinalize(this);
    }

    /// <summary>Closes the graph and frees what the canvas holds: for when the project goes away.</summary>
    public virtual void Close()
    {
        DisposeCanvases();
        SetModel(null, null);
        Open = false;
    }

    /// <summary>Whether the graph at <paramref name="path"/> is the one that is open here (the window may be closed: the graph and its changes are kept).</summary>
    public bool Shows(string path) => _model is { LoadProblem: null } model && _project!.Graphs.Contains(model) && VfsPath.TryParse(path, out string canonical, out _) && model.Path == canonical;

    // The graph that is open is one of the project's documents (EditorProject.Graphs).
    private void SetModel(EditorProject? project, GraphEditorModel? model)
    {
        if (_model is not null)
        {
            _project?.CloseGraph(_model);
        }

        _project = project;
        _model = model;
        if (model is not null)
        {
            project?.AddGraph(model);
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/>: the window opens as a tab beside the viewport and takes the focus. The graph that is open already is only shown again, with its changes; the changes of another one are lost, so ask first
    /// (<see cref="LeaveGate"/>).
    /// </summary>
    public void OpenGraph(EditorProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(path);
        _window.Focus();
        Open = true;
        if (ReferenceEquals(project, _project) && Shows(path))
        {
            return;
        }

        DisposeCanvases();
        SetModel(project, CreateModel(project, path));
        _showCode = false;
        _codeText = null;
        _window.Dock();
        OnOpened(project);
    }

    /// <summary>Makes the editing model of the graph at <paramref name="path"/>.</summary>
    internal abstract GraphEditorModel CreateModel(EditorProject project, string path);

    /// <summary>What the nodes of the canvas draw besides their pins.</summary>
    internal abstract GraphCanvasHooks CreateHooks();

    /// <summary>Called when a graph has been opened (the subclass drops what it kept of the one before).</summary>
    protected virtual void OnOpened(EditorProject project)
    {
    }

    /// <summary>Whether the window has a side panel.</summary>
    protected virtual bool HasSidePanel => true;

    /// <summary>Draws the side panel (the preview and the properties).</summary>
    private protected abstract void DrawSidePanel(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas);

    /// <summary>Draws buttons after the common ones of the toolbar.</summary>
    protected virtual void DrawToolbarExtras(EditorContext ctx, GraphEditorModel model)
    {
    }

    /// <summary>Draws what is not inside the canvas but belongs to the window (popups the nodes open).</summary>
    protected virtual void DrawOverlays(EditorContext ctx, GraphEditorModel model)
    {
    }

    /// <summary>Draws the window when <see cref="Open"/> is true.</summary>
    public void Draw(EditorContext ctx)
    {
        if (_model is { } closed && !_project!.Graphs.Contains(closed))
        {
            Close();    // its file was deleted
        }

        if (!Open)
        {
            return;
        }

        Ctx = ctx;
        GraphEditorModel? model = _model;
        if (model is not null && _seenAssets != ctx.Project.AssetsVersion)
        {
            _seenAssets = ctx.Project.AssetsVersion;
            if (model.FollowDisk())
            {
                PlaceAll();
            }
        }

        string file = model is null ? "" : $" - {VfsPath.FileName(model.Path)}{(model.Dirty ? " *" : "")}";
        bool open = Open;
        bool visible = _window.Begin(ctx, $"{Name}{file}", ref open);
        Open = open;
        if (!visible)
        {
            Ui.End();
            return;
        }

        if (model is null)
        {
            Ui.Text(emptyText);
            Ui.End();
            return;
        }

        if (model.LoadProblem is { } loadProblem)
        {
            ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.Bad);
            Ui.Text(loadProblem);
            ImGui.PopStyleColor(1);
            if (Gui.Button("Reload"))
            {
                model.Reload();
                PlaceAll();
            }

            Ui.End();
            return;
        }

        GraphCanvas canvas = CanvasOf(model);
        DrawToolbar(ctx, model, canvas);
        Ui.Separator();
        DrawLevels(model);
        canvas = CanvasOf(model);
        DrawBody(ctx, model, canvas);
        DrawStatus(ctx, model);
        HandleShortcuts(ctx, model, canvas);
        if (!ImGui.IsAnyItemActive())
        {
            model.EndGesture();   // no number is being dragged and no text typed: what is edited next is a new undo step
        }

        Ui.End();
        DrawCodeWindow(ctx, model);
        if (_opened is { } opened)
        {
            _opened = null;
            ctx.OpenAnimationGraph?.Invoke(opened);
        }
    }

    private string? _opened;

    /// <summary>Opens the animation graph at <paramref name="path"/> once this window has been drawn: it may take the place of the graph that is open here.</summary>
    private protected void OpenAfter(string path) => _opened = path;

    // Where the graph that is edited is in the file: each of the graphs it is inside is a button that goes back to it.
    private static void DrawLevels(GraphEditorModel model)
    {
        if (model.Level.Count == 0)
        {
            return;
        }

        IReadOnlyList<(IReadOnlyList<string> Level, string Name)> levels = model.Levels();
        for (int i = 0; i < levels.Count; i++)
        {
            string name = i == 0 ? VfsPath.FileName(model.Path) : levels[i].Name;
            Gui.PushId(i);
            if (i == levels.Count - 1)
            {
                bool lvlBold = EditorFonts.PushBold();
                Ui.Text(name);
                EditorFonts.Pop(lvlBold);
            }
            else if (Gui.SmallButton(name))
            {
                _ = model.GoTo(levels[i].Level);
            }

            Gui.PopId();
            if (i < levels.Count - 1)
            {
                Gui.SameLine();
                Ui.Text(">");
                Gui.SameLine();
            }
        }
    }

    private void Undo(GraphEditorModel model)
    {
        if (model.Undo())
        {
            PlaceAll();
        }
    }

    private void Redo(GraphEditorModel model)
    {
        if (model.Redo())
        {
            PlaceAll();
        }
    }

    private void DrawToolbar(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas)
    {
        EditorIcons? icons = ctx.Icons;
        bool some = canvas.SelectedNodes.Count > 0;
        if (Tool(IconId.Save, "save", model.ReadOnly ? "Save (this graph is read-only)" : "Save", "graph.save", !model.ReadOnly && model.Dirty))
        {
            _ = ctx.Project.SaveGraph(model);
        }

        if (Tool(IconId.Undo, "undo", "Undo", "graph.undo", model.CanUndo))
        {
            Undo(model);
        }

        if (Tool(IconId.Redo, "redo", "Redo", "graph.redo", model.CanRedo))
        {
            Redo(model);
        }

        EditorUi.ToolbarSeparator();
        ImGui.BeginDisabled(model.ReadOnly);
        if (EditorUi.ToolButton(icons, IconId.New, $"{id}_add", "Add a node", "Space", text: "Add"))
        {
            canvas.OpenAddMenu();
        }

        ImGui.EndDisabled();
        Gui.SameLine(0f);
        if (Tool(IconId.Duplicate, "dup", "Duplicate the selected nodes", "graph.duplicate", !model.ReadOnly && some))
        {
            canvas.Duplicate(model, canvas.SelectedNodes);
        }

        if (Tool(IconId.Layers, "frame", "Put the selected nodes in a frame", null, !model.ReadOnly && some))
        {
            canvas.FrameSelection(model);
        }

        EditorUi.ToolbarSeparator();
        if (Tool(IconId.Frame, "show", "Show the selected nodes, or the whole graph", "view.frame", true))
        {
            canvas.ShowSelection();
        }

        bool minimap = ctx.Preferences.GraphMinimap;
        if (EditorUi.ToolButton(icons, IconId.Layout, $"{id}_minimap", "The small map of the whole graph, at the bottom left", active: minimap, text: "Map"))
        {
            ctx.Preferences.GraphMinimap = !minimap;     // kept in the editor's preferences: one switch for every graph editor
        }

        bool Tool(IconId icon, string name, string says, string? action, bool enabled)
        {
            ImGui.BeginDisabled(!enabled);
            bool pressed = EditorUi.ToolButton(icons, icon, $"{id}_{name}", says, action is null ? null : ctx.Shortcut(action));
            ImGui.EndDisabled();
            Gui.SameLine(0f);
            return pressed;
        }

        DrawToolbarExtras(ctx, model);
        if (model.ChangedOnDisk)
        {
            DrawChangedOnDisk(ctx, model);
        }

        if (model.ReadOnly)
        {
            Ui.SameLine();
            IconUi.Inline(icons, IconId.Locked);
            Ui.Text("Read-only: this graph comes from a package or a mod");
        }
    }

    // Something else changed the file while the graph has unsaved changes: which of the two is kept is for the person to say.
    private void DrawChangedOnDisk(EditorContext ctx, GraphEditorModel model)
    {
        ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.Bad);
        Ui.Text("The file changed on disk.");
        ImGui.PopStyleColor(1);
        Ui.SameLine();
        if (Gui.Button("Reload"))
        {
            model.Reload();
            PlaceAll();
        }

        Gui.Tooltip("Reads the file again. The changes made here are lost.");
        Ui.SameLine();
        if (Gui.Button("Overwrite"))
        {
            _ = ctx.Project.SaveGraph(model, overwrite: true);
        }

        Gui.Tooltip("Writes the graph as it is here over what the file says now.");
    }

    // The canvas on the left, a splitter, the side panel on the right.
    private void DrawBody(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas)
    {
        Vector2 avail = Gui.Available;
        float status = ImGui.GetFrameHeight() + (ImGui.GetStyle()->ItemSpacing.Y * 2f);
        float height = Math.Max(40f, avail.Y - status);
        float splitter = Gui.Scaled(SplitterWidth);
        float side = HasSidePanel ? Math.Clamp(Gui.Scaled(_sideWidth), Gui.Scaled(200f), Math.Max(Gui.Scaled(200f), avail.X - Gui.Scaled(260f))) : 0f;
        float canvasWidth = avail.X - (HasSidePanel ? side + splitter : 0f);

        ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2());
        ImGui.PushStyleVarFloat(ImGuiStyleVar.ChildBorderSize, 0f);
        bool canvasVisible = Gui.BeginChild("canvas", new Vector2(canvasWidth, height), ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(2);
        if (canvasVisible)
        {
            canvas.Draw(ctx, model);
            DrawOverlays(ctx, model);
        }

        ImGui.EndChild();

        if (!HasSidePanel)
        {
            return;
        }

        Gui.SameLine(0f);
        Gui.InvisibleButton("##splitter", new Vector2(splitter, height));
        bool dragging = ImGui.IsItemActive();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None) || dragging)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
        }

        if (dragging)
        {
            _sideWidth = Math.Clamp(_sideWidth - (ImGui.GetIONil()->MouseDelta.X / Gui.Scaled(1f)), 200f, 900f);
        }

        Vector2 splitMin = Gui.N(ImGui.GetItemRectMin());
        Vector2 splitMax = Gui.N(ImGui.GetItemRectMax());
        ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), Gui.V(new Vector2(splitMin.X + (splitter * 0.5f) - 1f, splitMin.Y)), Gui.V(new Vector2(splitMin.X + (splitter * 0.5f) + 1f, splitMax.Y)),
            dragging || ImGui.IsItemHovered(ImGuiHoveredFlags.None) ? GraphStyle.Selection : GraphStyle.GridMajor, 0f, ImDrawFlags.None);

        Gui.SameLine(0f);
        if (Gui.BeginChild("side", new Vector2(side, height), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
        {
            DrawSidePanel(ctx, model, canvas);
        }

        ImGui.EndChild();
    }

    // What the graph compiles to, in one line under the canvas: a check or a cross, the first thing that is wrong (a click goes to it) and a list of the others, and how big the graph is.
    private void DrawStatus(EditorContext ctx, GraphEditorModel model)
    {
        IReadOnlyList<GraphProblem> problems = model.Problems;
        bool good = problems.Count == 0;
        uint color = good ? GraphStyle.Good : GraphStyle.Bad;
        if (good)
        {
            string okLabel = model.Document.Format == Weft.Content.Assets.AssetFormats.VisualShader ? "Compiles" : "Valid";
            EditorUi.State(ctx.Icons, IconId.Check, okLabel, color);
        }
        else
        {
            EditorUi.State(ctx.Icons, IconId.Error, problems.Count == 1 ? "1 error" : $"{problems.Count} errors", color);
            Gui.SameLine(Gui.Scaled(8f));
            DrawProblem(model, problems[0], Math.Min(Gui.Scaled(520f), Gui.Available.X * 0.55f));
            if (problems.Count > 1)
            {
                Gui.SameLine();
                if (Gui.SmallButton($"{problems.Count - 1} more...###more_problems"))
                {
                    Gui.OpenMenu("problems");
                }
            }
        }

        if (Gui.BeginPopup("problems"))
        {
            for (int i = 0; i < problems.Count; i++)
            {
                Gui.PushId(i);
                DrawProblem(model, problems[i], 0f);
                Gui.PopId();
            }

            Gui.EndPopup();
        }

        Gui.SameLine(Gui.Scaled(16f));
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        Ui.Text(SizeOf(model));
        if (model.SaveProblem is { } saveProblem)
        {
            Gui.SameLine(Gui.Scaled(16f));
            ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.Bad);
            Ui.Text(saveProblem);
            ImGui.PopStyleColor(1);
        }

        ImGui.PopStyleColor(1);
    }

    // One thing that is wrong: a click goes to it, through the levels.
    private void DrawProblem(GraphEditorModel model, GraphProblem problem, float width)
    {
        bool picked;
        ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.Bad);
        fixed (byte* label = Weft.Interop.Utf8.ToZeroTerminated($"{problem.Text}###problem"))
        {
            picked = ImGui.SelectableBool(label, false, ImGuiSelectableFlags.None, Gui.V(new Vector2(width, 0f)));
        }

        ImGui.PopStyleColor(1);
        Gui.Tooltip(problem.HasPlace ? $"{problem.Text}\nClick to go there." : problem.Text);
        if (!picked || !problem.HasPlace || !model.GoTo(problem))
        {
            return;
        }

        GraphCanvas canvas = CanvasOf(model);
        if (problem.Node is { } node)
        {
            canvas.Select(node);
            canvas.Reveal(node);
        }
        else
        {
            canvas.SelectTransition(problem.Transition);
            canvas.Reveal(model.Document.Transitions[problem.Transition].From);
        }
    }

    /// <summary>How much there is in the graph that is edited, in words.</summary>
    private protected static string SizeOf(GraphEditorModel model) =>
        model.IsMachine
            ? $"{Plural.Of(model.Document.Nodes.Count(static n => n.Type == Weft.Content.Animation.AnimationGraphRegistry.State), "state")}, {Plural.Of(model.Document.Transitions.Count, "transition")}"
            : $"{Plural.Of(model.Document.Nodes.Count, "node")}, {Plural.Of(model.Document.Links.Count, "link")}";

    // The shortcuts go through the editor's keymap (rebindable in Preferences). This window takes the keyboard while it is focused: the editor's own undo and save, which share these chords, do not fire then (KeyContext.Graph).
    private void HandleShortcuts(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas)
    {
        bool focused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        if (focused)
        {
            ctx.GraphFocused = true;
        }

        if (!focused || ImGui.IsAnyItemActive() || Gui.AnyPopupOpen())
        {
            return;
        }

        if (ctx.Pressed("graph.save", KeyContext.Graph))
        {
            _ = ctx.Project.SaveGraph(model);
        }
        else if (ctx.Pressed("graph.redo", KeyContext.Graph))
        {
            Redo(model);
        }
        else if (ctx.Pressed("graph.undo", KeyContext.Graph))
        {
            Undo(model);
        }
        else if (ctx.Pressed("graph.duplicate", KeyContext.Graph))
        {
            canvas.Duplicate(model, canvas.SelectedNodes);
        }
        else if (ctx.Pressed("graph.delete", KeyContext.Graph))
        {
            canvas.DeleteSelection(model);
        }
        else if (ctx.Pressed("view.frame", KeyContext.Viewport))    // the same key as in the viewport and the curve editor
        {
            canvas.ShowSelection();
        }
    }

    /// <summary>Shows the generated code in a window of its own (<see cref="ShowCode"/>).</summary>
    protected void ShowCode() => _showCode = true;

    // The Slang a visual shader compiles to, as it is now: read only, scrollable, selectable, with a button that copies it.
    private void DrawCodeWindow(EditorContext ctx, GraphEditorModel model)
    {
        if (!_showCode)
        {
            return;
        }

        EditorUi.PlaceDialog(760f, 560f);
        bool open = true;
        if (Ui.Begin($"Generated code - {VfsPath.FileName(model.Path)}###{id}_code", ref open))
        {
            string? code = model.GeneratedCode;
            if (code is null)
            {
                Ui.Text("The graph does not compile: there is no code to show (the status strip says why).");
            }
            else
            {
                if (!ReferenceEquals(code, _codeText))
                {
                    _codeText = code;
                    _code = [.. Encoding.UTF8.GetBytes(code), 0];
                }

                if (Gui.Button("Copy"))
                {
                    ctx.Clipboard.SetText(code);
                }

                Gui.SameLine();
                Ui.Text("Slang, as the importer compiles it from the saved graph. Read-only.");
                fixed (byte* label = Weft.Interop.Utf8.ToZeroTerminated("##generated_code"))
                fixed (byte* buffer = _code)
                {
                    ImGui.InputTextMultiline(label, buffer, (nuint)_code.Length, Gui.V(Gui.Available), ImGuiInputTextFlags.ReadOnly, null, null);
                }
            }
        }

        EditorUi.EscapeCloses(ref open);
        Ui.End();
        _showCode = open;
    }
}
