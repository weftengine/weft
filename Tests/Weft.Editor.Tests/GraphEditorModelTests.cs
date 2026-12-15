using System;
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
}
