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

    [Fact]
    public void EditsUndoRedoRejectsCyclesAndSavesSlang()
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        GraphDocument initial = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        files.WriteAllText("res://materials/test.wgph", initial.ToXml());

        var model = new GraphEditorModel(files, "res://materials/test.wgph");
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

        // Save writes both .wgph and .slang
        Assert.True(model.Save());
        Assert.False(model.Dirty);
        Assert.True(files.FileExists("res://materials/test.slang"));
        string slang = files.ReadAllText("res://materials/test.slang");
        Assert.Contains("evaluateMaterialGraph(", slang);
    }

    private GraphEditorModel OpenDefault(string folder = "res://materials/test.wgph", bool addMore = true)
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
        files.WriteAllText("mod://pack/g.wgph", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        var model = new GraphEditorModel(files, "mod://pack/g.wgph");
        GraphDocument before = model.Document;

        Assert.True(model.ReadOnly);
        Assert.Empty(model.DuplicateNodes(["color"], 1f, 1f));
        _ = model.Remove(["color"], []);

        Assert.Same(before, model.Document);
        Assert.False(model.CanUndo);
    }
}
