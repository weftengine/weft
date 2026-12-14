using System;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Ecs;
using Weft.Rendering;
using Xunit;

namespace Weft.Host.Tests;

public class MaterialScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-mat-host-" + Guid.NewGuid().ToString("N"));

    public MaterialScriptTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private void Write(string relativePath, string text)
    {
        string full = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Fact]
    public void MaterialLibraryLoadsByPathAndRoundTripsInSceneXml()
    {
        Write("shaders/lit.slang", "// shader");
        Write("materials/wood.wmat", """
            <Material version="1" uid="uid://4k2m9x7q1w3ze" shader="res://shaders/lit.slang">
              <Color name="baseColor" value="0.6 0.4 0.2 1"/>
            </Material>
            """);

        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(_root, writable: true));
        var content = new ContentLoader(files);
        using var models = new ModelLibrary(files, content);
        using var materials = new MaterialLibrary(files, content);
        using var environments = new EnvironmentLibrary(files, content);

        uint matId = materials.Load("uid://4k2m9x7q1w3ze");
        Assert.NotEqual(0u, matId);
        Assert.Equal("res://materials/wood.wmat", materials.PathOf(matId));

        using var world = new World();
        world.Files = files;
        world.Assets = content.Assets;
        world.RegisterAssetType("model", id => models.PathOf(id) is { } p ? content.Assets.RefOf(p) : null, r => content.Assets.Resolve(r) is { } p ? models.Load(p) : 0);
        world.RegisterAssetType("material", id => materials.PathOf(id) is { } p ? content.Assets.RefOf(p) : null, r => content.Assets.Resolve(r) is { } p ? materials.Load(p) : 0);

        var entity = world.CreateEntity("Crate");
        world.Set(entity, new ModelRenderer { Model = 0, Material = matId });

        string sceneXml = world.SaveScene();
        Assert.Contains("Material=\"res://materials/wood.wmat|uid://4k2m9x7q1w3ze\"", sceneXml, StringComparison.Ordinal);

        using var reloaded = new World();
        reloaded.Files = files;
        reloaded.Assets = content.Assets;
        reloaded.RegisterAssetType("model", id => models.PathOf(id) is { } p ? content.Assets.RefOf(p) : null, r => content.Assets.Resolve(r) is { } p ? models.Load(p) : 0);
        reloaded.RegisterAssetType("material", id => materials.PathOf(id) is { } p ? content.Assets.RefOf(p) : null, r => content.Assets.Resolve(r) is { } p ? materials.Load(p) : 0);
        reloaded.LoadScene(sceneXml);

        uint foundMaterial = 0;
        using var query = reloaded.Query<ModelRenderer>();
        query.Each((Weft.Reflection.Entity _, ref ModelRenderer mr) => foundMaterial = mr.Material);
        Assert.Equal(matId, foundMaterial);
    }
}
