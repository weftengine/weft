using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Exporting;
using Weft.Editor.Graphs;
using Weft.Editor.Panels;
using Weft.Native.CImGui;
using Weft.Native.ImNodes;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.UI;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Panels drawn headless and used with a mouse and a keyboard the test moves: what depends on the state ImGui keeps from one frame to the next.</summary>
[Collection("editor")]
public sealed unsafe class PanelInteractionTests : IDisposable
{
    private readonly ImGuiHost _host;
    private readonly ProjectRig _rig = new();
    private readonly EditorContext _context;
    private readonly EditorLog _log = new() { EchoToConsole = false };

    public PanelInteractionTests()
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        _host = new ImGuiHost();
        _context = new EditorContext(_rig.Project, new EditorCamera(), _log, _host) { Clipboard = new MemoryClipboard() };
    }

    public void Dispose()
    {
        _rig.Dispose();
        _host.Dispose();
    }

    private void Frame(Action draw)
    {
        _host.BeginFrame(800, 600, 1f, 1f / 60f);
        ImGui.SetNextWindowPos(new ImVec2(), ImGuiCond.Always, new ImVec2());
        ImGui.SetNextWindowSize(new ImVec2 { X = 500, Y = 400 }, ImGuiCond.Always);
        draw();
        _host.EndFrame();
    }

    [Fact]
    public void ADialogStaysInTheMiddleWhenItGrows()
    {
        ImVec2 position = default;
        ImVec2 size = default;
        for (int frame = 0; frame < 8; frame++)
        {
            _host.BeginFrame(800, 600, 1f, 1f / 60f);
            if (frame == 0)
            {
                Gui.OpenPopup("Dialog");
            }

            if (Gui.Modal("Dialog"))
            {
                for (int line = 0; line < (frame < 4 ? 1 : 10); line++)
                {
                    Ui.Text("a line of a dialog that is as wide as its longest line");
                }

                position = ImGui.GetWindowPos();
                size = ImGui.GetWindowSize();
                Gui.EndPopup();
            }

            _host.EndFrame();
        }

        Assert.True(size.Y > 100, $"the dialog has its lines: {size.Y}");
        Assert.Equal(400f, position.X + (size.X / 2f), 1.5f);
        Assert.Equal(300f, position.Y + (size.Y / 2f), 1.5f);
    }

    private void Click(Action draw, float x, float y)
    {
        ImGui.ImGuiIOAddMousePosEvent(_host.IO, x, y);
        Frame(draw);
        Button(true, draw);
        Button(false, draw);
    }

    private void Button(bool down, Action draw)
    {
        ImGui.ImGuiIOAddMouseButtonEvent(_host.IO, 0, down);
        Frame(draw);
        Frame(draw);
    }

    private void Type(string text, Action draw)
    {
        fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(text))
        {
            ImGui.ImGuiIOAddInputCharactersUTF8(_host.IO, bytes);
        }

        Frame(draw);
        Frame(draw);
    }

    private void Press(ImGuiKey key, Action draw)
    {
        ImGui.ImGuiIOAddKeyEvent(_host.IO, key, true);
        Frame(draw);
        ImGui.ImGuiIOAddKeyEvent(_host.IO, key, false);
        Frame(draw);
    }

    [Fact]
    public void InTheListOfAnAssetFieldEnterTakesTheFirstThatIsFoundAndEscapeLeavesIt()
    {
        foreach (string name in (string[])["bark", "bricks", "moss"])
        {
            _rig.Write($"game/textures/{name}.png", "");
        }

        _rig.Project.NotifyAssetsChanged();
        Weft.Editor.Assets.AssetPicker picker = _rig.Project.Catalog.PickerFor("texture");
        string? picked = null;
        bool open = true;
        void Draw()
        {
            Assert.True(Ui.Begin("Fields"));
            if (open)
            {
                open = false;
                picker.Open();
                Gui.OpenPopup("pick");
            }

            picked = Weft.Editor.Inspector.AssetPictures.DrawPicker(picker, null, null) ?? picked;
            Ui.End();
        }

        Assert.True(System.Threading.SpinWait.SpinUntil(() => picker.Results.Count == 3 && !picker.Loading, 10_000));
        for (int i = 0; i < 3; i++)
        {
            Frame(Draw);
        }

        Type("br", Draw);
        Press(ImGuiKey.ImGuiKeyEnter, Draw);
        Assert.Equal("res://textures/bricks.png", picked);
        Assert.False(Gui.AnyPopupOpen());

        picked = null;
        open = true;
        Frame(Draw);
        Frame(Draw);
        Press(ImGuiKey.ImGuiKeyEnter, Draw);
        Assert.Null(picked);                    // nothing was searched for: there is no first match
        Assert.True(Gui.AnyPopupOpen());
        Press(ImGuiKey.ImGuiKeyEscape, Draw);
        Assert.False(Gui.AnyPopupOpen());
        Assert.Null(picked);
    }

    [Fact]
    public void EscapeClosesADialogAndTheListThatIsOpenOverItFirst()
    {
        bool open = true, opened = false, inside = false;
        int escaped = 0;
        void Draw()
        {
            if (open)
            {
                open = false;
                Gui.OpenPopup("Dialog");
            }

            inside = false;
            if (Gui.Modal("Dialog", () => escaped++))
            {
                inside = true;
                if (!opened)
                {
                    opened = true;
                    Gui.OpenMenu("menu");
                }

                if (Gui.BeginPopup("menu"))
                {
                    Ui.Text("in the menu");
                    Gui.EndPopup();
                }

                Gui.EndPopup();
            }
        }

        for (int i = 0; i < 4; i++)
        {
            Frame(Draw);
        }

        Assert.True(inside);
        Press(ImGuiKey.ImGuiKeyEscape, Draw);
        Assert.True(inside, "the first Escape is the menu's");
        Assert.Equal(0, escaped);
        Press(ImGuiKey.ImGuiKeyEscape, Draw);
        Assert.False(inside);
        Assert.Equal(1, escaped);
        Assert.False(Gui.AnyPopupOpen());
    }

    [Fact]
    public void ALongTextIsEditedWholeInATextField()
    {
        string path = "/home/someone/" + string.Concat(Enumerable.Repeat("a folder with a long name/", 20)) + "é.png";
        string value = path;
        void Draw()
        {
            _ = Ui.Begin("Window");
            _ = Gui.InputText("Path", ref value, ImGuiInputTextFlags.EnterReturnsTrue);
            Ui.End();
        }

        Frame(Draw);
        Click(Draw, 40, 30);
        Assert.Equal(path, value);          // being edited is enough for the value to be taken from the field
        Press(ImGuiKey.ImGuiKeyEnd, Draw);
        Type("x", Draw);
        Assert.Equal(path + "x", value);
    }

    [Theory]
    [InlineData("5", 1.0, 5.0)]
    [InlineData("0.75", 0.75, 0.75)]
    [InlineData("nan", 0.5, 0.5)]
    [InlineData("inf", 1.0, 0.5)]
    public void ANumberTypedIntoAFieldIsKeptInItsRange(string typed, double from0To1, double noRange)
    {
        double[] slider = [0.5];
        double[] vector = [0.5, 0.5, 0.5];
        float single = 0.5f;
        void Draw()
        {
            _ = Ui.Begin("Window");
            _ = Gui.DragDoubles("slider", slider, 0.1, 0, 1);
            _ = Gui.DragDoubles("vector", vector, 0.1, double.NaN, double.NaN);
            _ = Gui.DragFloat("single", ref single, 0.1f, 0, 1);
            Ui.End();
        }

        // Ctrl and a click; Cmd on a Mac, where ImGui exchanges the two.
        ImGuiKey command = _host.IO->ConfigMacOSXBehaviors ? ImGuiKey.ImGuiModSuper : ImGuiKey.ImGuiModCtrl;
        Frame(Draw);
        for (int i = 0; i < 3; i++)
        {
            float y = 30 + (i * 23);
            ImGui.ImGuiIOAddKeyEvent(_host.IO, command, true);
            Click(Draw, 30, y);
            ImGui.ImGuiIOAddKeyEvent(_host.IO, command, false);
            Frame(Draw);
            Assert.True(_host.IO->WantTextInput);
            Type(typed, Draw);
            Press(ImGuiKey.ImGuiKeyEnter, Draw);
        }

        Assert.Equal([from0To1], slider);
        Assert.Equal([noRange, 0.5, 0.5], vector);
        Assert.Equal((float)from0To1, single);
    }

    [Fact]
    public void AKeyOfACurveIsAddedDraggedAndDeletedInItsPicture()
    {
        _rig.Write("game/hop.wcur", "<Curve version=\"1\"><Key time=\"0\" value=\"0\" interpolation=\"cubic\"/><Key time=\"1\" value=\"1\"/></Curve>");
        var panel = new CurvePanel();
        panel.OpenCurve(_rig.Project, "res://hop.wcur");
        void Draw() => panel.Draw(_context);
        Vector2 At(double time, double value) => panel.Canvas.Frame!.Value.ToScreen(time, value);
        void To(Vector2 place)
        {
            ImGui.ImGuiIOAddMousePosEvent(_host.IO, place.X, place.Y);
            Frame(Draw);
        }

        void Drag(Vector2 from, Vector2 to)
        {
            To(from);
            Button(true, Draw);
            To((from + to) / 2);
            To(to);
            Button(false, Draw);
        }

        Frame(Draw);
        Frame(Draw);
        Vector2 empty = At(0.25, 0.75);
        Click(Draw, empty.X, empty.Y);
        Assert.Equal(2, panel.Model!.Curve!.Keys.Count); // one click adds nothing
        Click(Draw, empty.X, empty.Y);
        Assert.Equal(3, panel.Model.Curve.Keys.Count);
        Assert.Equal(1, panel.Model.OnlySelected);
        Assert.Equal(0.75f, panel.Model.Curve.Keys[1].Value, 0.02f);

        Drag(At(panel.Model.Curve.Keys[1].Time, panel.Model.Curve.Keys[1].Value), At(0.5, 0.5));
        Assert.Equal(0.5f, panel.Model.Curve.Keys[1].Time, 0.02f);
        Assert.Equal(0.5f, panel.Model.Curve.Keys[1].Value, 0.02f);
        Assert.True(_rig.Project.Undo()); // the whole drag is one step
        Frame(Draw);
        Assert.Equal(0.75f, panel.Model.Curve.Keys[1].Value, 0.02f);

        Drag(At(-0.05, 1.05), At(0.5, 0.5)); // a box around it
        Assert.Equal([1], panel.Model.Selected);
        Press(ImGuiKey.ImGuiKeyDelete, Draw);
        Assert.Equal(2, panel.Model.Curve.Keys.Count);
        Assert.Contains("Click a key", TextOf(Draw), StringComparison.Ordinal);

        panel.Close();
        Frame(Draw);
        Assert.False(panel.Open);
    }

    // The text a frame draws, with that of its fields between braces.
    private string TextOf(Action draw)
    {
        Frame(() =>
        {
            ImGui.LogToClipboard(-1);
            draw();                          // the end of its window ends the log
        });
        return System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)ImGui.GetClipboardText()) ?? "";
    }

    [Fact]
    public void TheExportWindowShowsTheFoldersThatWereChosenWithBrowse()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();
        var dialogs = new ScriptedFileDialogs();
        var window = new ExportWindow(model, dialogs, new MemoryClipboard());
        window.Show();
        void Draw() => window.Draw();
        Frame(Draw);
        Assert.Contains(rig.Out, TextOf(Draw), StringComparison.Ordinal);

        Assert.True(model.BrowseOutput(dialogs));
        dialogs.Choose("/chosen/output");
        Assert.True(model.BrowseRuntime(dialogs));
        dialogs.Choose("/chosen/runtime");
        string text = TextOf(Draw);
        Assert.Contains("{ /chosen/output }", text, StringComparison.Ordinal);
        Assert.Contains("{ /chosen/runtime }", text, StringComparison.Ordinal);
        window.Close();
    }

    [Fact]
    public void APackKeyThatWasTypedIsNotLeftInTheFieldThatEditedIt()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model(new ExportKey(TestKey.Environment(TestKey.Hex)));     // with a key, its part of the window is open
        var window = new ExportWindow(model, new ScriptedFileDialogs(), new MemoryClipboard());
        window.Show();
        void Draw() => window.Draw();
        Frame(Draw);

        // Up the window until the key's field takes the keyboard: it is the one that shows a password. The bar above it, which would close its part of the window, is not reached.
        ImGuiContext* context = ImGui.GetCurrentContext();
        ref ImGuiInputTextState state = ref context->InputTextState;
        for (float y = 600; y > 60 && !(context->ActiveId != 0 && context->ActiveId == state.Id && (state.Flags & ImGuiInputTextFlags.Password) != 0); y -= 8)
        {
            Click(Draw, 400, y);
        }

        Type("0123456789abcdef", Draw);
        Assert.Equal("0123456789abcdef", System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)state.TextA.Data));

        window.Close();
        Frame(Draw);
        Assert.Equal(0u, context->ActiveId);
        Assert.All(new Span<byte>(state.TextA.Data, state.TextA.Capacity).ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void TheInspectorShowsTheNameTheEntityHasNotTheOneThatWasTypedAndLeft()
    {
        EditorProject project = _rig.Project;
        Entity entity = project.CreateEmpty();
        Assert.True(project.Rename(entity, "Crate"));
        project.Selected.Set(entity);
        var panel = new InspectorPanel();
        void Draw() => panel.Draw(_context);
        Frame(Draw);
        Frame(Draw);
        float y = 0;
        for (float at = 24; at < 80 && y == 0; at += 6)       // the row of the name, below the title of the window
        {
            Click(Draw, 200, at);
            y = _host.IO->WantTextInput ? at : 0;
        }

        Assert.NotEqual(0, y);
        Type("Barrel", Draw);
        Press(ImGuiKey.ImGuiKeyEscape, Draw);
        Click(Draw, 490, 390);                                 // left without Enter
        Assert.Equal("Crate", _rig.World.GetName(entity));

        Assert.True(project.Rename(entity, "Box"));            // renamed in the hierarchy
        Frame(Draw);
        Click(Draw, 200, y);
        Press(ImGuiKey.ImGuiKeyEnter, Draw);
        Assert.Equal("Box", _rig.World.GetName(entity));
    }

    [Fact]
    public void AComponentIsAddedByTypingItsNameAndEnter()
    {
        EditorProject project = _rig.Project;
        _ = _rig.Write("game/packages/scene/spinner.luau", "return {}");
        Entity entity = project.CreateEmpty();
        project.Selected.Set(entity);
        var panel = new InspectorPanel();
        void Draw() => panel.Draw(_context);
        void OpenList()
        {
            for (float y = 40; y < 110 && !Gui.AnyPopupOpen(); y += 6)      // the row of the button Add, at the right
            {
                Click(Draw, 475, y);
            }

            Assert.True(Gui.AnyPopupOpen());
            Frame(Draw);
        }

        OpenList();
        Type("post", Draw);
        Press(ImGuiKey.ImGuiKeyEnter, Draw);
        Assert.False(Gui.AnyPopupOpen());
        Assert.Contains(_rig.World.ComponentsOf(entity), c => c.Info.Name == nameof(Weft.Rendering.PostProcess));

        OpenList();                                                          // the search is empty again, and finds scripts too
        Type("spinner", Draw);
        Press(ImGuiKey.ImGuiKeyEnter, Draw);
        Assert.Contains(_rig.World.ComponentsOf(entity), c => c.Info.IsBehaviour);
    }

    [Fact]
    public void TheSettingsAreFoundByTheirNamesOnEveryPage()
    {
        _ = _rig.Write("game/game.wgam", "<Game name=\"Garden\" organization=\"Studio\" version=\"1.0.0\"/>");
        var window = new SettingsWindow(EditorPreferences.Open(System.IO.Path.Combine(_rig.Root, "editor")), new Input.Keymap(), new GizmoSettings(), new Input.ImGuiKeyState(_host));
        window.Show();
        bool project = false;
        void Draw() => window.Draw(project ? _context : null);
        Frame(Draw);
        string text = TextOf(Draw);
        Assert.Contains("Theme", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Fly speed", text, StringComparison.Ordinal);          // on another page
        Assert.DoesNotContain("Import", text, StringComparison.Ordinal);             // there is no project

        project = true;
        Frame(Draw);
        Assert.Contains("Import", TextOf(Draw), StringComparison.Ordinal);
        for (float y = 40; y < 120 && !_host.IO->WantTextInput; y += 6)                // the search, over the tree
        {
            Click(Draw, 140, y);
        }

        Type("window he", Draw);
        text = TextOf(Draw);
        Assert.Contains("Start and window / Window", text, StringComparison.Ordinal);
        Assert.Contains("Height", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Theme", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Organization", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEscapeThatClosesAPopupIsNotAlsoAShortcut()
    {
        var keys = new Input.ImGuiKeyState(_host);
        bool open = true;
        var shortcut = new List<bool>();
        void Draw()
        {
            Gui.NotePopups();
            if (keys.IsPressed(ImGuiKey.ImGuiKeyEscape))
            {
                shortcut.Add(!keys.KeyboardCaptured);
            }

            _ = Ui.Begin("Window");
            if (open)
            {
                Gui.OpenPopup("list");
                open = false;
            }

            if (Gui.BeginPopup("list"))
            {
                Ui.Text("a line");
                Gui.EndPopup();
            }

            Ui.End();
        }

        Frame(Draw);
        Frame(Draw);
        Press(ImGuiKey.ImGuiKeyEscape, Draw);
        Assert.False(Gui.AnyPopupOpen());
        Press(ImGuiKey.ImGuiKeyEscape, Draw);
        Assert.Equal([false, true], shortcut);
    }

    [Fact]
    public void TheConsoleFollowsTheNewestLineUntilItIsScrolledUp()
    {
        var panel = new ConsolePanel();
        float scroll = 0;
        float end = 0;
        void Draw()
        {
            panel.Draw(_context);
            _ = Ui.Begin("Console");                           // again, to read where its list is
            _ = Gui.BeginChild("##log");
            scroll = ImGui.GetScrollY();
            end = ImGui.GetScrollMaxY();
            Gui.EndChild();
            Ui.End();
        }

        void Lines(int count)
        {
            for (int i = 0; i < count; i++)
            {
                _log.Write(new LogEntry(DateTime.Now, LogLevel.Information, "Test", "line " + i));
            }

            Frame(Draw);
            Frame(Draw);
            Frame(Draw);
        }

        Lines(100);
        Assert.True(end > 100, "there is something to scroll");
        Assert.Equal(end, scroll, 1f);
        Lines(20);
        Assert.Equal(end, scroll, 1f);

        ImGui.ImGuiIOAddMousePosEvent(_host.IO, 200, 200);
        ImGui.ImGuiIOAddMouseWheelEvent(_host.IO, 0, 10);
        for (int i = 0; i < 30; i++)
        {
            Frame(Draw);
        }

        float read = scroll;
        Assert.True(read < end - 100, $"scrolled up: {read} of {end}");
        Lines(20);
        Assert.Equal(read, scroll, 1f);                        // it stays where the reader is
    }

    [Fact]
    public void AButtonOfTheGamesInterfaceIsLetGoOutsideTheViewport()
    {
        Assert.True(_rig.Project.Play(), _rig.Project.PlayError);
        UiSystem ui = _rig.Project.Session.Ui;
        UiElement document = ui.LoadDocumentText("<rml><body><div id=\"knob\" style=\"width: 100px; height: 100px; drag: drag\"></div></body></rml>")!;
        document.Show();
        var events = new List<string>();
        foreach (string type in new[] { "dragstart", "drag", "dragend" })
        {
            _ = document.ById("knob")!.Listen(type, new Recorder(events, type));
        }

        var pointer = new GamePointer();
        bool hovered = true;
        void Draw()
        {
            pointer.Forward(ui, Gui.Mouse, hovered, 0f);
            ui.Update(1f / 60f);
        }

        ImGui.ImGuiIOAddMousePosEvent(_host.IO, 50, 50);
        Frame(Draw);
        Button(true, Draw);
        ImGui.ImGuiIOAddMousePosEvent(_host.IO, 80, 50);
        Frame(Draw);
        Assert.Contains("dragstart", events);
        hovered = false;                                       // past the edge of the viewport: the knob follows
        int before = events.Count;
        ImGui.ImGuiIOAddMousePosEvent(_host.IO, 700, 50);
        Frame(Draw);
        Assert.True(events.Count > before);
        Assert.DoesNotContain("dragend", events);
        Button(false, Draw);
        Assert.Equal("dragend", events[^1]);

        hovered = true;
        before = events.Count;
        ImGui.ImGuiIOAddMousePosEvent(_host.IO, 60, 50);
        Frame(Draw);
        Frame(Draw);
        Assert.Equal(before, events.Count);
        _rig.Project.Stop();
    }

    private sealed class Recorder(List<string> events, string type) : ScriptFunction
    {
        public override int Call(ReadOnlySpan<Value> arguments, Span<Value> results)
        {
            events.Add(type);
            return 0;
        }
    }

    [Fact]
    public void AfterTheLinksAndNodesOfAGraphChangedNothingElseIsSelected()
    {
        _rig.Write("game/shaders/water.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        var model = new GraphEditorModel(_rig.Project.Session.Files!, "res://shaders/water.vshd");
        Content.Graphs.GraphNode first = model.AddNode("math.add", 0f, 0f);
        Content.Graphs.GraphNode second = model.AddNode("math.add", 0f, 200f);
        foreach ((string node, string pin) in new[] { (first.Id, "a"), (first.Id, "b"), (second.Id, "a"), (second.Id, "b") })
        {
            Assert.True(model.TryAddLink("color", "rgb", node, pin, out string? error), error);
        }

        using var canvas = new GraphCanvas(GraphKind.Material, new GraphCanvasHooks());
        void Draw()
        {
            _ = Ui.Begin("Graph");
            canvas.Draw(_context, model);
            Ui.End();
        }

        Frame(Draw);
        Frame(Draw);
        int links = model.Document.Links.Count;
        AnodesEditor* before = canvas.Enter();
        Nodes.SelectLink(links - 3);                           // the first link into the first node, whose number the first one into the second node gets when it goes
        Nodes.EditorSet(before);
        Frame(Draw);
        _ = model.Remove([first.Id], []);                      // the menu's Delete on another node
        Frame(Draw);
        int left = model.Document.Links.Count;
        Assert.True(left < links);
        canvas.DeleteSelection(model);
        Assert.Equal(left, model.Document.Links.Count);        // no link was selected any more

        canvas.Select(second.Id);
        Frame(Draw);
        Assert.Equal([second.Id], canvas.SelectedNodes);
        _ = model.Remove([second.Id], []);
        Frame(Draw);
        Frame(Draw);
        _ = model.AddNode("math.add", 50f, 50f);
        Frame(Draw);
        Frame(Draw);
        Assert.Empty(canvas.SelectedNodes);
    }

    [Fact]
    public void ShowingTheSelectionOfAGraphPutsItInTheMiddleAndNothingSelectedShowsTheWholeOfIt()
    {
        _rig.Write("game/shaders/water.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        var model = new GraphEditorModel(_rig.Project.Session.Files!, "res://shaders/water.vshd");
        using var canvas = new GraphCanvas(GraphKind.Material, new GraphCanvasHooks());
        void Draw()
        {
            ImGui.SetNextWindowSize(new ImVec2 { X = 900f, Y = 600f }, ImGuiCond.Always);
            _ = Ui.Begin("Graph");
            canvas.Draw(_context, model);
            Ui.End();
        }

        Vector2 Pan()
        {
            float x = 0f;
            float y = 0f;
            AnodesEditor* before = canvas.Enter();
            Nodes.GetPanning(&x, &y);
            Nodes.EditorSet(before);
            return new Vector2(x, y);
        }

        for (int i = 0; i < 4; i++)
        {
            Frame(Draw);
        }

        Vector2 whole = Pan();
        Content.Graphs.GraphNode far = model.AddNode("math.add", 5000f, 4000f);
        canvas.Select(far.Id);
        Frame(Draw);
        Frame(Draw);
        Assert.Equal(whole, Pan());                         // a node that is added does not move the view
        canvas.ShowSelection();
        Frame(Draw);
        Frame(Draw);
        Vector2 seen = new Vector2(far.X, far.Y) + Pan();
        Assert.InRange(seen.X, 200f, 600f);
        Assert.InRange(seen.Y, 100f, 450f);

        _ = model.Remove([far.Id], []);
        Frame(Draw);
        canvas.ShowSelection();
        Frame(Draw);
        Frame(Draw);
        Assert.Equal(whole, Pan());
    }

    [Fact]
    public void ANodeWithATextureShowsItBesideItsOutputsAndIsNoLargerForIt()
    {
        _rig.Write("game/shaders/water.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        _rig.Write("game/textures/waves.png", "an image");
        var model = new GraphEditorModel(_rig.Project.Session.Files!, "res://shaders/water.vshd");
        Content.Graphs.GraphNode node = model.AddNode("texture.sample", 0f, 0f);
        Content.Graphs.GraphNode Node() => model.Document.FindNode(node.Id)!;
        var sides = new List<float>();
        using var canvas = new GraphCanvas(GraphKind.Material, new GraphCanvasHooks
        {
            HasPicture = n => MaterialGraphProperties.TextureOf(_context, n) is not null,
            DrawPicture = (n, side) =>
            {
                sides.Add(side);
                MaterialGraphProperties.DrawPicture(_context, model, n, side);
            },
        });
        void Draw()
        {
            _ = Ui.Begin("Graph");
            canvas.Draw(_context, model);
            Ui.End();
        }

        int Framed()
        {
            // A frame goes around the node as it is drawn: its size says the node's.
            canvas.Select(node.Id);
            Frame(Draw);
            Frame(Draw);
            canvas.FrameSelection(model);
            return model.Document.Groups.Count - 1;
        }

        Frame(Draw);
        int before = Framed();
        Assert.Empty(sides);                                    // it names no texture
        Assert.Null(MaterialGraphProperties.TextureOf(_context, Node()));

        model.SetProperty(node.Id, Content.Graphs.GraphProperty.Asset("texture", AssetRef.FromPath("res://textures/waves.png")));
        Assert.Equal("res://textures/waves.png", MaterialGraphProperties.TextureOf(_context, Node()));
        int after = Framed();
        Assert.NotEmpty(sides);
        Assert.All(sides, side => Assert.InRange(side, 48f, 120f));
        Assert.Equal(model.Document.Groups[before].Width, model.Document.Groups[after].Width);
        Assert.Equal(model.Document.Groups[before].Height, model.Document.Groups[after].Height);
    }
}
