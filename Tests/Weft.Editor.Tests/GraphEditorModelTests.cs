using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Editor.Graphs;
using Xunit;

namespace Weft.Editor.Tests;

public sealed class GraphEditorModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-graph-editor-" + Guid.NewGuid().ToString("N"));

    public GraphEditorModelTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private (VirtualFileSystem Files, GraphEditorModel Model) Open()
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        files.WriteAllText("res://materials/test.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        return (files, new GraphEditorModel(files, "res://materials/test.vshd"));
    }

    [Fact]
    public void SaveDoesNotOverwriteWhatSomethingElseWroteUntilToldTo()
    {
        (VirtualFileSystem files, GraphEditorModel model) = Open();
        string theirs = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml();
        model.AddNode("math.add", 200f, 120f);
        files.WriteAllText(model.Path, theirs);

        Assert.False(model.Save());

        Assert.True(model.ChangedOnDisk);
        Assert.True(model.Dirty);
        Assert.Contains("changed or deleted on disk", model.SaveProblem, StringComparison.Ordinal);
        Assert.Equal(theirs, files.ReadAllText(model.Path));

        Assert.True(model.Save(overwrite: true));
        Assert.False(model.ChangedOnDisk);
        Assert.Equal(model.Document.ToXml(), files.ReadAllText(model.Path));
        model.AddNode("math.add", 300f, 120f);
        Assert.True(model.Save());                                                         // its own write is not somebody else's
    }

    [Fact]
    public void SaveDoesNotBringADeletedFileBack()
    {
        (VirtualFileSystem files, GraphEditorModel model) = Open();
        model.AddNode("math.add", 200f, 120f);
        files.Delete(model.Path);

        Assert.False(model.Save());
        Assert.False(files.FileExists(model.Path));
    }

    [Fact]
    public void AGraphFollowsItsFileUnlessItHasChangesOfItsOwn()
    {
        (VirtualFileSystem files, GraphEditorModel model) = Open();
        Assert.False(model.FollowDisk());
        AssetUid theirs = AssetUid.New();
        files.WriteAllText(model.Path, MaterialGraphRegistry.CreateDefaultGraph(theirs).ToXml());

        Assert.True(model.FollowDisk());
        Assert.Equal(theirs, model.Document.Uid);

        model.AddNode("math.add", 200f, 120f);
        files.WriteAllText(model.Path, MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        Assert.False(model.FollowDisk());
        Assert.True(model.ChangedOnDisk);
        Assert.Equal(theirs, model.Document.Uid);

        model.Reload();
        Assert.False(model.ChangedOnDisk);
        Assert.NotEqual(theirs, model.Document.Uid);
    }

    [Fact]
    public void EditsUndoRedoRejectsCyclesAndSavesOnlyTheGraph()
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        GraphDocument initial = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        files.WriteAllText("res://materials/test.vshd", initial.ToXml());

        var model = new GraphEditorModel(files, "res://materials/test.vshd");
        Assert.Null(model.LoadProblem);
        Assert.True(model.LastCompile?.Success);

        GraphNode add = model.AddNode("math.add", 200f, 120f);
        Assert.True(model.Dirty);
        Assert.True(model.CanUndo);

        // Link color -> add.a and add.result -> out.baseColor
        Assert.True(model.TryAddLink("color", "rgb", add.Id, "a", out _));
        Assert.True(model.TryAddLink(add.Id, "result", "out", "baseColor", out _));

        // Cycle must be rejected
        Assert.False(model.TryAddLink("add", "result", "add", "b", out _));
        Assert.False(model.TryAddLink(add.Id, "result", add.Id, "b", out _));

        // Undo / Redo
        Assert.True(model.Undo());
        Assert.True(model.CanRedo);
        Assert.True(model.Redo());

        // Save writes the .vshd and nothing beside it: the importer compiles the .vshd itself, a .slang next to it would be a second shader in the asset browser.
        Assert.True(model.Save());
        Assert.False(model.Dirty);
        Assert.False(files.FileExists("res://materials/test.slang"));
        Assert.Equal(["test.vshd"], Directory.GetFiles(Path.Combine(_root, "materials")).Select(Path.GetFileName));
        Assert.Contains("evaluateMaterialGraph(", model.GeneratedCode);
    }

    private GraphEditorModel OpenDefault(string folder = "res://materials/test.vshd", bool addMore = true)
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        files.WriteAllText(folder, MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        var model = new GraphEditorModel(files, folder);
        if (addMore)
        {
            GraphNode add = model.AddNode("math.add", 200f, 120f);
            Assert.True(model.TryAddLink("color", "rgb", add.Id, "a", out _));
            Assert.True(model.TryAddLink(add.Id, "result", "out", "baseColor", out _));
        }

        return model;
    }

    [Fact]
    public void DuplicatingNodesIsOneUndoStepThatCopiesTheirProperties()
    {
        GraphEditorModel model = OpenDefault();
        model.SetProperty("color", GraphProperty.Text("value", "0.25 0.5 0.75 1"));
        model.SetProperty("tex", GraphProperty.Text("slot", "normal"));
        int nodes = model.Document.Nodes.Count;

        IReadOnlyList<GraphNode> copies = model.DuplicateNodes(["color", "tex", "no-such-node"], 40f, 30f);

        Assert.Equal(2, copies.Count);
        Assert.Equal(nodes + 2, model.Document.Nodes.Count);
        Assert.Equal(copies.Select(c => c.Id).Distinct().Count(), copies.Count);
        Assert.All(copies, c => Assert.Single(model.Document.Nodes, n => n.Id == c.Id));                   // each id is the id of one node
        GraphNode color = model.Document.FindNode(copies[0].Id)!;
        Assert.Equal("const.color", color.Type);
        Assert.Equal("0.25 0.5 0.75 1", color.FindProperty("value")!.Value);
        Assert.Equal(model.Document.FindNode("color")!.X + 40f, color.X);
        Assert.Equal(model.Document.FindNode("color")!.Y + 30f, color.Y);
        Assert.Equal("normal", model.Document.FindNode(copies[1].Id)!.FindProperty("slot")!.Value);
        Assert.DoesNotContain(model.Document.Links, l => l.FromNode == color.Id || l.ToNode == color.Id);   // links are not copied

        Assert.True(model.Undo());                                                                       // one step brings back all of it
        Assert.Equal(nodes, model.Document.Nodes.Count);
        Assert.Equal("0.25 0.5 0.75 1", model.Document.FindNode("color")!.FindProperty("value")!.Value);
        Assert.True(model.Redo());
        Assert.Equal(nodes + 2, model.Document.Nodes.Count);
    }

    [Fact]
    public void DuplicatingOneNodeIsOneStepAndNothingToDuplicateChangesNothing()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        model.SetProperty("color", GraphProperty.Text("value", "1 0 0 1"));
        GraphNode? copy = model.DuplicateNode("color", 10f, 10f);

        Assert.NotNull(copy);
        Assert.Equal("1 0 0 1", model.Document.FindNode(copy!.Id)!.FindProperty("value")!.Value);
        Assert.True(model.Undo());
        Assert.Null(model.Document.FindNode(copy.Id));
        Assert.Equal("1 0 0 1", model.Document.FindNode("color")!.FindProperty("value")!.Value);   // the undo went back one step, not to the start

        GraphDocument before = model.Document;
        Assert.Empty(model.DuplicateNodes(["missing"], 1f, 1f));
        Assert.Null(model.DuplicateNode("missing", 1f, 1f));
        Assert.Same(before, model.Document);
    }

    [Fact]
    public void RemovingSeveralNodesAndLinksIsOneUndoStep()
    {
        GraphEditorModel model = OpenDefault();
        GraphDocument before = model.Document;
        string add = model.Document.Nodes.Single(n => n.Type == "math.add").Id;
        GraphLink texLink = new("color", "rgb", add, "a");

        Assert.True(model.Remove([add, "tex"], [texLink]));

        Assert.Equal(["color", "out"], model.Document.Nodes.Select(n => n.Id));
        Assert.Empty(model.Document.Links);                                                         // the links of the removed nodes went with them

        Assert.True(model.Undo());
        Assert.Same(before, model.Document);                                                        // everything came back in one step
    }

    [Fact]
    public void RemovingOnlyLinksKeepsTheNodesAndRemovingNothingIsNotAStep()
    {
        GraphEditorModel model = OpenDefault();
        GraphLink link = model.Document.Links[0];
        int links = model.Document.Links.Count;

        Assert.True(model.Remove([], [link]));
        Assert.Equal(links - 1, model.Document.Links.Count);
        Assert.DoesNotContain(link, model.Document.Links);

        GraphDocument now = model.Document;
        Assert.False(model.Remove(["missing"], [link]));                                            // gone already: nothing to do
        Assert.Same(now, model.Document);

        Assert.True(model.RemoveNode("tex"));                                                       // the single removal is the same step
        Assert.Null(model.Document.FindNode("tex"));
        Assert.True(model.Undo());
        Assert.NotNull(model.Document.FindNode("tex"));
        Assert.Equal(links - 1, model.Document.Links.Count);
    }

    [Fact]
    public void ADragOfNodesIsOneUndoStepWhenTheMouseIsReleased()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        GraphNode color = model.Document.FindNode("color")!;
        GraphNode tex = model.Document.FindNode("tex")!;

        // The mouse is down for ten frames and the canvas moves both nodes a little further each frame: the model is not touched.
        for (int frame = 1; frame <= 10; frame++)
        {
            GraphNodeDrag.Settle(model, [("color", color.X + frame * 5f, color.Y + frame * 2f), ("tex", tex.X + frame * 5f, tex.Y)], mouseDown: true);
        }

        Assert.Equal(color.X, model.Document.FindNode("color")!.X);
        Assert.False(model.CanUndo);

        // Released: one step for both nodes.
        Assert.True(GraphNodeDrag.Settle(model, [("color", color.X + 50f, color.Y + 20f), ("tex", tex.X + 50f, tex.Y)], mouseDown: false));
        Assert.Equal(color.X + 50f, model.Document.FindNode("color")!.X);
        Assert.Equal(tex.X + 50f, model.Document.FindNode("tex")!.X);
        Assert.True(model.Dirty);

        // Nothing is left to commit once the document has caught up.
        Assert.False(GraphNodeDrag.Settle(model, [("color", color.X + 50f, color.Y + 20f), ("tex", tex.X + 50f, tex.Y)], mouseDown: false));

        Assert.True(model.Undo());
        Assert.Equal(color.X, model.Document.FindNode("color")!.X);
        Assert.Equal(tex.X, model.Document.FindNode("tex")!.X);
        Assert.False(model.CanUndo);                                   // the drag was the only step
    }

    [Fact]
    public void AClickOnANodeWithoutMovingItRecordsNothing()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        GraphNode color = model.Document.FindNode("color")!;

        Assert.False(GraphNodeDrag.Settle(model, [("color", color.X, color.Y)], mouseDown: true));
        Assert.False(GraphNodeDrag.Settle(model, [("color", color.X + 0.2f, color.Y)], mouseDown: false));   // below what the eye sees

        Assert.False(model.CanUndo);
        Assert.False(model.Dirty);
    }

    [Fact]
    public void MovingSeveralNodesIsOneStepAndIgnoresUnknownOnes()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        GraphNode color = model.Document.FindNode("color")!;

        Assert.False(model.MoveNodes([("missing", 1f, 1f), ("color", color.X, color.Y)]));
        Assert.False(model.CanUndo);

        Assert.True(model.MoveNodes([("color", 11f, 12f), ("tex", 21f, 22f), ("missing", 1f, 1f)]));
        Assert.Equal(11f, model.Document.FindNode("color")!.X);
        Assert.Equal(22f, model.Document.FindNode("tex")!.Y);
        Assert.True(model.Undo());
        Assert.False(model.CanUndo);
        Assert.Equal(color.X, model.Document.FindNode("color")!.X);
    }

    [Fact]
    public void AGraphOfAModOrPackageCannotBeEdited()
    {
        var files = new VirtualFileSystem();
        files.Mount("mod://pack/", new DirectorySource(_root, writable: true));
        files.WriteAllText("mod://pack/g.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        var model = new GraphEditorModel(files, "mod://pack/g.vshd");
        GraphDocument before = model.Document;

        Assert.True(model.ReadOnly);
        Assert.Empty(model.DuplicateNodes(["color"], 1f, 1f));
        _ = model.Remove(["color"], []);

        Assert.Same(before, model.Document);
        Assert.False(model.CanUndo);
    }

    [Fact]
    public void AGraphThatDoesNotCompileHasNoGeneratedCode()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        Assert.NotNull(model.GeneratedCode);

        Assert.True(model.Remove(["out"], []));

        Assert.False(model.LastCompile!.Success);
        Assert.Null(model.GeneratedCode);
    }

    [Fact]
    public void MergedEditsOfOnePropertyAreOneUndoStepUntilTheGestureEnds()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        string original = model.Document.FindNode("color")!.FindProperty("value")!.Value;

        for (int i = 1; i <= 5; i++)
        {
            model.SetProperty("color", GraphProperty.Text("value", $"0.{i} 0 0 1"), merge: true);
        }

        model.SetProperty("tex", GraphProperty.Text("slot", "normal"), merge: true);   // another property: another step
        Assert.True(model.Undo());
        Assert.Equal("baseColor", model.Document.FindNode("tex")!.FindProperty("slot")!.Value);
        Assert.Equal("0.5 0 0 1", model.Document.FindNode("color")!.FindProperty("value")!.Value);
        Assert.True(model.Undo());
        Assert.Equal(original, model.Document.FindNode("color")!.FindProperty("value")!.Value);
        Assert.False(model.CanUndo);

        model.SetProperty("color", GraphProperty.Text("value", "1 0 0 1"), merge: true);
        model.EndGesture();
        model.SetProperty("color", GraphProperty.Text("value", "0 1 0 1"), merge: true);   // after the gesture ended: a new step
        Assert.True(model.Undo());
        Assert.Equal("1 0 0 1", model.Document.FindNode("color")!.FindProperty("value")!.Value);
        Assert.True(model.Undo());
        Assert.Equal(original, model.Document.FindNode("color")!.FindProperty("value")!.Value);
    }

    [Fact]
    public void UnmergedEditsAreAStepEachAndAnEditInBetweenBreaksTheGesture()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        model.SetProperty("color", GraphProperty.Text("value", "1 0 0 1"));
        model.SetProperty("color", GraphProperty.Text("value", "0 1 0 1"));
        Assert.True(model.Undo());
        Assert.True(model.Undo());
        Assert.False(model.CanUndo);

        model.SetProperty("color", GraphProperty.Text("value", "1 0 0 1"), merge: true);
        _ = model.MoveNodes([("color", 99f, 99f)]);
        model.SetProperty("color", GraphProperty.Text("value", "0 0 1 1"), merge: true);   // the move in between ended the gesture
        Assert.True(model.Undo());
        Assert.Equal("1 0 0 1", model.Document.FindNode("color")!.FindProperty("value")!.Value);
        Assert.Equal(99f, model.Document.FindNode("color")!.X);
    }

    [Fact]
    public void ANewNodeDroppedFromAPinIsLinkedToItsFirstCompatiblePinInOneStep()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        int links = model.Document.Links.Count;

        // Dragging from the colour's rgb output: the new Lerp takes it on its first free vec3 input.
        GraphNode? lerp = model.AddNodeLinked("math.lerp", 200f, 50f, "color", "rgb", GraphPinDirection.Out);

        Assert.NotNull(lerp);
        Assert.Contains(model.Document.Links, l => l == new GraphLink("color", "rgb", lerp.Id, "a"));
        Assert.Equal(links + 1, model.Document.Links.Count);
        Assert.True(model.Undo());                                        // the node and its link, together
        Assert.Null(model.Document.FindNode(lerp.Id));
        Assert.Equal(links, model.Document.Links.Count);
        Assert.False(model.CanUndo);

        // Dragging from an input pin: the new node's output feeds it, and the one that fits (a float for alpha).
        GraphNode? dot = model.AddNodeLinked("math.dot", 0f, 0f, "out", "alpha", GraphPinDirection.In);
        Assert.Contains(model.Document.Links, l => l == new GraphLink(dot!.Id, "result", "out", "alpha"));

        // A node with no pin that fits is added alone (an input node has no input to take a link).
        int before = model.Document.Links.Count;
        GraphNode? uv = model.AddNodeLinked("input.uv", 0f, 0f, "color", "rgb", GraphPinDirection.Out);
        Assert.NotNull(uv);
        Assert.Equal(before, model.Document.Links.Count);
    }

    [Fact]
    public void ALinkDroppedOnANodeGoesToItsFirstCompatiblePinAndIsRefusedWhenItWouldLoop()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        GraphNode add = model.AddNode("math.add", 200f, 100f);
        model.EndGesture();

        Assert.True(model.LinkToNode("color", "rgb", GraphPinDirection.Out, add.Id));
        Assert.Contains(model.Document.Links, l => l == new GraphLink("color", "rgb", add.Id, "a"));

        // The second link takes the next free input, not the one that is taken.
        GraphNode other = model.AddNode("const.vec3", 0f, 0f);
        Assert.True(model.LinkToNode(other.Id, "value", GraphPinDirection.Out, add.Id));
        Assert.Contains(model.Document.Links, l => l == new GraphLink(other.Id, "value", add.Id, "b"));

        // From the add's output back to a node that feeds it: a loop, which the model refuses.
        Assert.True(model.LinkToNode(add.Id, "result", GraphPinDirection.Out, "out"));
        Assert.False(model.LinkToNode(add.Id, "result", GraphPinDirection.Out, add.Id));
        Assert.False(model.LinkToNode("nope", "rgb", GraphPinDirection.Out, add.Id));
    }

    [Fact]
    public void FramesAreAddedRenamedResizedMovedWithTheirNodesAndRemovedEachInOneStep()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        GraphNode color = model.Document.FindNode("color")!;   // at 40, 60
        GraphNode tex = model.Document.FindNode("tex")!;       // at 40, 240
        GraphNode output = model.Document.FindNode("out")!;    // at 360, 100

        int index = model.AddGroup("Albedo", 0f, 0f, 200f, 150f);
        Assert.Equal(0, index);
        Assert.Equal(["color"], model.NodesInside(model.Document.Groups[0]));

        Assert.True(model.SetGroup(0, model.Document.Groups[0] with { Title = "Base", Width = 500f }));
        Assert.False(model.SetGroup(0, model.Document.Groups[0]));                      // the same frame: no step
        Assert.Equal(["color", "out"], model.NodesInside(model.Document.Groups[0]));

        IReadOnlyList<string> carried = model.NodesInside(model.Document.Groups[0]);
        Assert.True(model.MoveGroup(0, 10f, -5f, carried));
        Assert.Equal(10f, model.Document.Groups[0].X);
        Assert.Equal(color.X + 10f, model.Document.FindNode("color")!.X);
        Assert.Equal(output.Y - 5f, model.Document.FindNode("out")!.Y);
        Assert.Equal(tex.X, model.Document.FindNode("tex")!.X);                           // outside: it stays

        Assert.True(model.Undo());                                                        // the frame and its nodes come back together
        Assert.Equal(0f, model.Document.Groups[0].X);
        Assert.Equal(color.X, model.Document.FindNode("color")!.X);
        Assert.True(model.Redo());

        Assert.True(model.RemoveGroup(0));
        Assert.Empty(model.Document.Groups);
        Assert.NotNull(model.Document.FindNode("color"));                                 // a frame holds no nodes
        Assert.False(model.RemoveGroup(0));
        Assert.True(model.Undo());
        Assert.Single(model.Document.Groups);
    }

    [Fact]
    public void FramingNodesMakesAFrameThatCoversThemAndTheFrameSurvivesSaving()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        int index = model.FrameNodes(["color", "tex", "missing"], "Inputs");
        GraphGroup group = model.Document.Groups[index];

        Assert.True(group.X < 40f && group.Y < 60f);
        Assert.True(group.X + group.Width > 40f + 200f && group.Y + group.Height > 240f + 100f);
        Assert.Equal(["color", "tex"], model.NodesInside(group));
        Assert.Equal(-1, model.FrameNodes(["missing"], "Nothing"));
        Assert.True(model.Save());

        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        var reloaded = new GraphEditorModel(files, model.Path);
        Assert.Equal(group, reloaded.Document.Groups.Single());
    }

    [Fact]
    public void AFrameCoversEachNodeAtTheSizeItWasDrawnWith()
    {
        GraphEditorModel model = OpenDefault(addMore: false);
        GraphNode color = model.Document.FindNode("color")!;
        GraphNode tex = model.Document.FindNode("tex")!;

        // The Sample Texture node is drawn with a preview picture: 150 units wide and 410 tall, far more than the 220 by 120 a node is guessed to be.
        (float, float)? Measure(string id) => id == "tex" ? (150f, 410f) : id == "color" ? (180f, 90f) : null;
        int tallIndex = model.FrameNodes(["color", "tex"], "Both", sizeOf: Measure);
        GraphGroup tall = model.Document.Groups[tallIndex];

        Assert.True(tall.Y + tall.Height >= tex.Y + 410f + GraphEditorModel.FramePadding, $"the frame ends at {tall.Y + tall.Height}, the node at {tex.Y + 410f}");
        Assert.True(tall.X + tall.Width >= Math.Max(color.X + 180f, tex.X + 150f) + GraphEditorModel.FramePadding);
        Assert.True(tall.X <= Math.Min(color.X, tex.X) - GraphEditorModel.FramePadding);
        Assert.Equal(["color", "tex"], model.NodesInside(tall));

        // A node the canvas has no size for (not drawn yet) is given the guess; with no measure at all the guess is used for every node.
        int guessedIndex = model.FrameNodes(["tex"], "Guess", sizeOf: _ => null);
        GraphGroup guessed = model.Document.Groups[guessedIndex];
        Assert.Equal(220f + (2 * GraphEditorModel.FramePadding), guessed.Width, 0.01f);
        Assert.Equal(120f + (GraphEditorModel.FramePadding * 2.5f), guessed.Height, 0.01f);

        int plainIndex = model.FrameNodes(["tex"], "Plain");
        GraphGroup plain = model.Document.Groups[plainIndex];
        Assert.Equal(guessed, plain with { Title = "Guess" });
    }
}
