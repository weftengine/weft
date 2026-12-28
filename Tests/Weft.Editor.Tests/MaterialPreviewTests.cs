using System;
using System.IO;
using System.Threading;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Inspector;
using Weft.Editor.Preview;
using Weft.Native.CImGui;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The picture of a material in the Inspector: it follows the values as they are edited, and is drawn no more often than that. The renderer is a fake.</summary>
[Collection("editor")]
public sealed class MaterialPreviewTests : IDisposable
{
    private readonly ProjectRig _rig = new();
    private readonly ImGuiHost _host;
    private readonly EditorContext _context;
    private readonly FakeThumbnailGpu _gpu = new();
    private readonly MaterialPreview _preview;

    public MaterialPreviewTests()
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        _host = new ImGuiHost();
        _context = new EditorContext(_rig.Project, new EditorCamera(), new EditorLog(), _host);
        _preview = new MaterialPreview(() => _gpu);
    }

    public void Dispose()
    {
        _preview.Dispose();
        _host.Dispose();
        _rig.Dispose();
    }

    [Fact]
    public void ItIsDrawnAgainWhileAValueIsDraggedAndNotOtherwise()
    {
        MaterialInspectorModel model = Material("gold", "<Float name=\"roughness\" value=\"0.2\"/>");
        Until(() => _gpu.Renders == 1, model);
        for (int i = 0; i < 5; i++)
        {
            Frame(model);
        }

        Assert.Equal(1, _gpu.Renders);
        Assert.NotNull(_preview.Texture);

        string file = Path.Combine(_rig.Root, "game", "materials", "gold.wmat");
        string before = File.ReadAllText(file);
        model.Preview(() => model.SetFloat("roughness", 0.9f));                                          // the mouse is still down
        Until(() => _gpu.Renders == 2, model);
        Assert.Equal(before, File.ReadAllText(file));
        Frame(model);
        Assert.Equal(2, _gpu.Renders);
    }

    [Fact]
    public void TheShapeAndTheAngleAreDrawnAndStayForTheNextMaterial()
    {
        MaterialInspectorModel gold = Material("gold", "");
        Until(() => _gpu.Renders == 1, gold);
        _preview.Shape = PreviewShape.Cube;
        _preview.Invalidate();
        Frame(gold);
        Assert.Equal(2, _gpu.Renders);

        MaterialInspectorModel tin = Material("tin", "");
        Until(() => _gpu.Renders == 3, tin);
        Assert.Equal(PreviewShape.Cube, _preview.Shape);
        Assert.Null(_preview.Problem);
    }

    [Fact]
    public void AMaterialThatCannotBeReadSaysSo()
    {
        MaterialInspectorModel model = Material("broken", "<Float name=");
        Frame(model);

        Assert.Null(_preview.Texture);
        Assert.False(string.IsNullOrEmpty(_preview.Problem));
        Assert.Equal(0, _gpu.Renders);
    }

    private void Frame(MaterialInspectorModel model) => _preview.Update(_context, _rig.Project, model);

    private void Until(Func<bool> done, MaterialInspectorModel model)
    {
        for (int i = 0; i < 2000 && !done(); i++)
        {
            Frame(model);
            Thread.Sleep(1); // the textures are read on a worker
        }

        Assert.True(done(), _preview.Problem);
    }

    private MaterialInspectorModel Material(string name, string parameters)
    {
        _rig.Write($"game/materials/{name}.wmat", $"<Material version=\"1\">{parameters}</Material>");
        return new MaterialInspectorModel(_rig.Project, $"res://materials/{name}.wmat");
    }
}
