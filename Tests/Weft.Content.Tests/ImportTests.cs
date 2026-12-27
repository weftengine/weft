using Weft.Core.Graphics;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Textures;
using Xunit;

namespace Weft.Content.Tests;

public class ImporterTests
{
    private sealed class Project : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Project()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
        }

        public VirtualFileSystem Files { get; }

        public string Root => _folder.Root;

        public void Write(string path, byte[] bytes)
        {
            string full = Path.Combine(_folder.Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        public void Write(string path, string text) => Write(path, Encoding.UTF8.GetBytes(text));

        public ImportReport Import(bool force = false) => new AssetImporter(Files).Run(force);

        public void Dispose() => _folder.Dispose();
    }

    private static byte[] Png(int width, int height, int seed = 0)
    {
        byte[] rgba = new byte[width * height * 4];
        new Random(seed).NextBytes(rgba);
        return Weft.Content.Png.Encode(width, height, rgba);
    }

    /// <summary>A glTF with an external buffer and an external texture, as a pair of files.</summary>
    private static (string Gltf, byte[] Bin) ModelWithFiles()
    {
        var builder = new GltfBuilder
        {
            Images = "[{\"uri\":\"wood.png\"}]",
            Textures = "[{\"source\":0}]",
            Materials = "[{\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}}}]",
        };
        string json = Encoding.UTF8.GetString(builder.AddMesh(GltfBuilder.Triangle, indices: [0, 1, 2], material: 0).ToBytes());
        Match match = Regex.Match(json, "\"uri\":\"data:application/octet-stream;base64,([^\"]+)\"");
        return (json.Replace(match.Value, "\"uri\":\"car.bin\"", StringComparison.Ordinal), Convert.FromBase64String(match.Groups[1].Value));
    }

    private static void Car(Project project)
    {
        (string gltf, byte[] bin) = ModelWithFiles();
        project.Write("models/car.gltf", gltf);
        project.Write("models/car.bin", bin);
        project.Write("models/wood.png", Png(16, 16, 1));
    }

    [Fact]
    public void ModelsAndImagesBecomeArtifactsWithAnIndex()
    {
        using var project = new Project();
        Car(project);
        project.Write("textures/ground.png", Png(32, 16, 2));
        project.Write("readme.txt", "not an asset");

        ImportReport report = project.Import();

        Assert.True(report.Success);
        Assert.Equal(["models/car.gltf", "textures/ground.png"], report.Imported); // wood.png belongs to the model
        Assert.True(project.Files.FileExists("res://imported/models/car.gltf.wmdl"));
        Assert.True(project.Files.FileExists("res://imported/textures/ground.png.wtex"));
        Assert.False(project.Files.Exists("res://imported/models/wood.png.wtex"));
        string index = project.Files.ReadAllText("res://imported/index.xml");
        Assert.Contains("source=\"models/car.gltf\"", index);
        Assert.Contains("<Dependency path=\"models/car.bin\"/>", index);
        Assert.Contains("<Dependency path=\"models/wood.png\"/>", index);

        TextureData ground = TextureLoader.Load("g", project.Files.ReadAllBytes("res://imported/textures/ground.png.wtex"), true, TextureCaps.None, SamplerData.Default);
        Assert.Equal((32, 16, 6), (ground.Width, ground.Height, ground.Mips.Count));
    }

    [Fact]
    public void TheMapsOfATerrainAreNotTexturesButAPngWithoutADocumentIs()
    {
        using var project = new Project();
        project.Write("levels/hill.wter", Weft.Content.Terrain.TerrainAsset.Starter(Weft.Core.Assets.AssetUid.New(), "hill").ToXml());
        project.Write("levels/hill.heights.png", Png(8, 8, 1));
        project.Write("levels/hill.splat.png", Png(8, 8, 2));
        project.Write("levels/hill.splat2.png", Png(8, 8, 3));
        project.Write("levels/hill.holes.png", Png(8, 8, 4));
        project.Write("levels/lone.heights.png", Png(8, 8, 6));        // no lone.wter: an image like any other
        project.Write("levels/hill.png", Png(8, 8, 7));                // the stem alone is an image
        project.Write("levels/other.heights.png.txt", "x");

        ImportReport report = project.Import();

        Assert.True(report.Success);
        Assert.Equal(["levels/hill.png", "levels/lone.heights.png"], report.Imported);
        var importer = new AssetImporter(project.Files);
        Assert.Equal(AssetStatus.NotImportable, importer.StatusOf("levels/hill.heights.png"));
        Assert.Equal(AssetStatus.NotImportable, importer.StatusOf("levels/hill.splat.png"));
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("levels/lone.heights.png"));
        Assert.False(importer.Reimport("levels/hill.holes.png").Success);
        Assert.DoesNotContain(AssetImporter.LoadIndex(project.Files), e => e.Source.Contains("hill.heights", StringComparison.Ordinal));
        Assert.False(project.Files.FileExists("res://levels/hill.heights.png.wimp"));
    }

    [Fact]
    public void NothingIsImportedAgainWhileItsKeyIsTheSame()
    {
        using var project = new Project();
        Car(project);
        project.Import();
        DateTime written = File.GetLastWriteTimeUtc(Path.Combine(project.Root, "imported", "models", "car.gltf.wmdl"));

        ImportReport second = project.Import();

        Assert.Empty(second.Imported);
        Assert.Equal(["models/car.gltf"], second.UpToDate);
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(project.Root, "imported", "models", "car.gltf.wmdl")));
        Assert.Equal(["models/car.gltf"], project.Import(force: true).Imported);
    }

    [Fact]
    public void ChangingTheSourceItsDependenciesOrItsSettingsImportsItAgain()
    {
        using var project = new Project();
        Car(project);
        project.Write("textures/ground.png", Png(8, 8, 2));
        project.Import();

        project.Write("models/wood.png", Png(16, 16, 99)); // a texture the model reads
        Assert.Equal(["models/car.gltf"], project.Import().Imported);

        project.Write("models/car.bin", File.ReadAllBytes(Path.Combine(project.Root, "models", "car.bin")).Reverse().ToArray()); // the buffer
        ImportReport buffer = project.Import();
        Assert.Contains("models/car.gltf", buffer.Imported.Concat(buffer.Failed.Select(f => f.Source)));

        project.Write("textures/ground.png", Png(8, 8, 3)); // the image itself
        Assert.Contains("textures/ground.png", project.Import().Imported);

        project.Write("textures/ground.png.wimp", "<Import srgb=\"false\" mips=\"false\"/>"); // its settings
        ImportReport settings = project.Import();
        Assert.Equal(["textures/ground.png"], settings.Imported);
        TextureData ground = TextureLoader.Load("g", project.Files.ReadAllBytes("res://imported/textures/ground.png.wtex"), false, TextureCaps.None, SamplerData.Default);
        Assert.Equal((Weft.Core.Graphics.PixelFormat.R8G8B8A8Unorm, 1), (ground.Format, ground.Mips.Count));
    }

    [Fact]
    public void AnArtifactWhoseSourceIsGoneIsDeleted()
    {
        using var project = new Project();
        project.Write("textures/a.png", Png(8, 8, 1));
        project.Write("textures/b.png", Png(8, 8, 2));
        project.Import();

        File.Delete(Path.Combine(project.Root, "textures", "b.png"));
        ImportReport report = project.Import();

        Assert.Equal(["imported/textures/b.png.wtex"], report.Removed);
        Assert.False(project.Files.Exists("res://imported/textures/b.png.wtex"));
        Assert.True(project.Files.Exists("res://imported/textures/a.png.wtex"));
        Assert.DoesNotContain("b.png", project.Files.ReadAllText("res://imported/index.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedImportIsReportedKeepsTheOldArtifactAndDoesNotStopTheRest()
    {
        using var project = new Project();
        project.Write("textures/good.png", Png(8, 8, 1));
        project.Write("textures/bad.png", Png(8, 8, 2));
        project.Import();
        string oldArtifact = project.Files.ReadAllText("res://imported/index.xml");

        project.Write("textures/bad.png", "this is not a png");
        project.Write("textures/good.png", Png(8, 8, 5));
        project.Write("textures/odd.png", Png(4, 4, 6));
        project.Write("textures/odd.png.wimp", "<Import srgb=\"maybe\"/>");
        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.Equal(["textures/bad.png", "textures/odd.png"], report.Failed.Select(f => f.Source).Order());
        Assert.Contains(report.Failed, f => f.Source == "textures/odd.png" && f.Message.Contains("'maybe' is not a boolean", StringComparison.Ordinal));
        Assert.Equal(["textures/good.png"], report.Imported);
        Assert.True(project.Files.Exists("res://imported/textures/bad.png.wtex")); // what the game had is still there
        Assert.Contains("bad.png", project.Files.ReadAllText("res://imported/index.xml"), StringComparison.Ordinal);
        Assert.NotEqual("", oldArtifact);
    }

    [Fact]
    public void HiddenFoldersAndTheCacheItselfAreNotImported()
    {
        using var project = new Project();
        project.Write(".git/x.png", Png(4, 4));
        project.Write("imported/stray.png", Png(4, 4));
        project.Write("a/.hidden/y.png", Png(4, 4));
        project.Write("real.png", Png(4, 4));

        Assert.Equal(["real.png"], project.Import().Imported);
    }

    [Fact]
    public void TheLoaderTakesTheArtifactAndFallsBackToTheSource()
    {
        using var project = new Project();
        Car(project);
        project.Write("textures/ground.png", Png(16, 16, 4));
        project.Write("models/car.gltf.wimp", "<Import compression=\"none\"/>"); // RGBA8, so that the textures come back exactly
        project.Write("textures/ground.png.wimp", "<Import compression=\"none\"/>");
        var loader = new ContentLoader(project.Files);

        ModelData fromSource = loader.LoadModel("res://models/car.gltf", new ContentOptions { TextureCaps = TextureCaps.None });
        TextureData textureFromSource = loader.LoadTexture("res://textures/ground.png", srgb: true, TextureCaps.None);
        project.Import();
        loader.Refresh();
        ModelData imported = loader.LoadModel("res://models/car.gltf");
        TextureData textureImported = loader.LoadTexture("res://textures/ground.png", srgb: true, TextureCaps.None);

        Assert.Equal(fromSource.Meshes[0].Vertices, imported.Meshes[0].Vertices);
        Assert.Equal(fromSource.Meshes[0].Indices, imported.Meshes[0].Indices);
        Assert.Equal(fromSource.Textures[0].Mips[0], imported.Textures[0].Mips[0]);
        Assert.Equal(textureFromSource.Mips.Count, textureImported.Mips.Count);
        Assert.Equal(textureFromSource.Mips[0], textureImported.Mips[0]);

        // With the source gone only the artifact can be loaded: proof that it was the one used.
        File.Delete(Path.Combine(project.Root, "models", "car.gltf"));
        File.Delete(Path.Combine(project.Root, "textures", "ground.png"));
        Assert.Single(loader.LoadModel("res://models/car.gltf").Meshes);
        Assert.Equal(16, loader.LoadTexture("res://textures/ground.png", true, TextureCaps.None).Width);
    }

    [Fact]
    public void SkippingTexturesReadsTheMeshesOfAnImportedModelWithoutItsTextureFiles()
    {
        using var project = new Project();
        Car(project);
        project.Write("models/car.gltf.wimp", "<Import compression=\"none\"/>");
        project.Import();
        var loader = new ContentLoader(project.Files);
        ModelData full = loader.LoadModel("res://models/car.gltf");
        var read = new List<string>();

        ModelData skipped = loader.LoadModel("res://models/car.gltf", new ContentOptions
        {
            SkipTextures = true,
            ReadFile = path =>
            {
                read.Add(path);
                return project.Files.ReadAllBytes(path);
            },
        });

        // The meshes, bounds and materials are the model's; each texture is there by name, empty, and no texture file was read.
        Assert.Equal(full.Meshes[0].Vertices, skipped.Meshes[0].Vertices);
        Assert.Equal(full.BoundsMin, skipped.BoundsMin);
        Assert.Equal(full.BoundsMax, skipped.BoundsMax);
        Assert.Equal(full.Materials.Select(m => m.Name), skipped.Materials.Select(m => m.Name));
        Assert.Equal(full.Textures.Select(t => t.Name), skipped.Textures.Select(t => t.Name));
        Assert.NotEmpty(skipped.Textures);
        Assert.All(skipped.Textures, t => Assert.Equal(0, t.Width));
        Assert.DoesNotContain(read, p => p.EndsWith(".wtex", StringComparison.Ordinal));
        Assert.NotEmpty(read);
    }

    [Fact]
    public void FilesThatWereNeverImportedLoadFromTheirSourcesWhereverTheyAre()
    {
        using var project = new Project();
        using var mod = new TempFolder();
        mod.Write("tex.png", "x");
        File.WriteAllBytes(Path.Combine(mod.Root, "tex.png"), Png(8, 8));
        project.Files.Mount("mod://cool", new DirectorySource(mod.Root));
        var loader = new ContentLoader(project.Files);

        Assert.Equal(8, loader.LoadTexture("mod://cool/tex.png", true, TextureCaps.None).Width);
        Assert.Contains("nothing.glb", Assert.Throws<ContentException>(() => loader.LoadModel("res://nothing.glb")).Message);
    }

    [Fact]
    public void AFileOfAPackageOfTheGameLoadsWhatTheGameImportedByEitherOfItsAddresses()
    {
        using var project = new Project();
        project.Write("packages/cool/tex.png", Png(8, 8));
        Assert.True(project.Import().Success);
        File.Delete(Path.Combine(project.Root, "packages", "cool", "tex.png")); // only the artifact is there, as in a cooked pack
        project.Files.Mount("mod://cool", new VfsSubtreeSource(project.Files, "res://packages/cool"));
        var loader = new ContentLoader(project.Files);

        Assert.Equal("res://imported/packages/cool/tex.png.wtex", loader.ArtifactPathFor("res://packages/cool/tex.png"));
        Assert.Equal("res://imported/packages/cool/tex.png.wtex", loader.ArtifactPathFor("mod://cool/tex.png"));
        Assert.Equal(8, loader.LoadTexture("mod://cool/tex.png", true, TextureCaps.None).Width);
        Assert.Null(loader.ArtifactPathFor("mod://cool/other.png"));
        Assert.Null(loader.ArtifactPathFor("mod://other/tex.png"));
    }

    [Fact]
    public void WhatAPackageShippedGoesBeforeWhatTheGameImportedOfIt()
    {
        using var alone = new Project();
        alone.Write("tex.png", Png(4, 4));
        Assert.True(alone.Import().Success);

        using var project = new Project();
        project.Write("packages/cool/tex.png", Png(8, 8));
        foreach (string file in Directory.EnumerateFiles(Path.Combine(alone.Root, "imported"), "*", SearchOption.AllDirectories))
        {
            project.Write("packages/cool/" + Path.GetRelativePath(alone.Root, file).Replace('\\', '/'), File.ReadAllBytes(file));
        }

        Assert.True(project.Import().Success);
        project.Files.Mount("mod://cool", new VfsSubtreeSource(project.Files, "res://packages/cool"));
        var loader = new ContentLoader(project.Files);

        Assert.Equal("mod://cool/imported/tex.png.wtex", loader.ArtifactPathFor("mod://cool/tex.png"));
        Assert.Equal(4, loader.LoadTexture("mod://cool/tex.png", true, TextureCaps.None).Width);
    }

    [Fact]
    public void ADamagedIndexIsAsGoodAsNoneAndEverythingIsImportedAgain()
    {
        using var project = new Project();
        project.Write("a.png", Png(4, 4));
        project.Import();
        project.Write("imported/index.xml", "<Imports><Import");

        Assert.Equal(["a.png"], project.Import().Imported);
    }

    [Fact]
    public void SettingsAreCheckedAgainstTheirSchema()
    {
        Assert.Equal(new ImportSettings(), ImportSettings.Parse("<Import/>", "x.wimp"));
        ImportSettings settings = ImportSettings.Parse("<Import srgb=\"false\" mips=\"false\" optimize=\"false\"/>", "x.wimp");
        Assert.Equal((false, false, false), (settings.Srgb, settings.Mips, settings.Optimize));
        Assert.Contains("'quality' is not an attribute of <Import>", Assert.Throws<ContentException>(() => ImportSettings.Parse("<Import quality=\"9\"/>", "x.wimp")).Message);
    }
}
