using System;
using System.Threading;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Graphs;
using Weft.Editor.Preview;
using Weft.Native.CImGui;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The picture of a visual shader in its editor: what it says when it cannot be drawn, and that it is tried again. The renderer is a fake.</summary>
[Collection("editor")]
public sealed class GraphPreviewTests
{
    [Fact]
    public void AFailedDrawStaysSaidAndIsTriedAgainWhenTheGraphOrTheViewChanges()
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        using var rig = new ProjectRig();
        using var host = new ImGuiHost();
        var context = new EditorContext(rig.Project, new EditorCamera(), new EditorLog(), host);
        var fails = true;
        var gpu = new FakeThumbnailGpu { Fails = () => fails };
        using var preview = new GraphPreview(() => gpu);
        GraphEditorModel model = Open(rig, "one", more: false);
        double now = 0;
        void Frame() => preview.Update(context, rig.Project, model, now += 0.1, settled: true);
        void Until(Func<bool> done)
        {
            for (int i = 0; i < 2000 && !done(); i++)
            {
                Frame();
                Thread.Sleep(1); // the material is prepared on a worker
            }

            Assert.True(done());
        }

        Until(() => gpu.Renders == 1);
        for (int i = 0; i < 5; i++)
        {
            Frame();
            Assert.Contains("could not be drawn", preview.Problem, StringComparison.Ordinal);       // not for one frame only
        }

        Assert.Equal(1, gpu.Renders);                                                               // and not tried every frame

        fails = false;
        preview.Invalidate();                                                                       // the object was turned
        Frame();
        Assert.NotNull(preview.Texture);
        Assert.Null(preview.Problem);

        fails = true;
        preview.Invalidate();
        Frame();
        Assert.NotNull(preview.Problem);
        fails = false;
        model = Open(rig, "two", more: true);                                                           // another graph
        Until(() => gpu.Renders == 4);
        Assert.Null(preview.Problem);
        Assert.Equal("res://materials/two.vshd", gpu.Shaders[^1]!.Path);
    }

    private static GraphEditorModel Open(ProjectRig rig, string name, bool more)
    {
        string path = $"res://materials/{name}.vshd";
        rig.Write($"game/materials/{name}.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        var model = new GraphEditorModel(rig.Project.Session.Files!, path);
        if (more)
        {
            GraphNode add = model.AddNode("math.add", 200f, 120f);
            Assert.True(model.TryAddLink("color", "rgb", add.Id, "a", out _));
            Assert.True(model.TryAddLink(add.Id, "result", "out", "baseColor", out _));
        }

        Assert.True(model.LastCompile is { Success: true });
        return model;
    }
}
