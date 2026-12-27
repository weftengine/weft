using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Weft.Content.Assets;
using Weft.Content.Formats;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Content.Models;
using Weft.Content.Packs;
using Weft.Content.Textures;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>A model's textures as sub-assets: the files an import makes of them, their UIDs, where they go when the model moves, and what happens when writing them fails.</summary>
public class ModelSubAssetTests
{
    internal sealed class Project : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Project()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
        }

        public VirtualFileSystem Files { get; }

        public string Root => _folder.Root;

        public string Full(string path) => Path.Combine(_folder.Root, path);

        public void Write(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
            File.WriteAllBytes(Full(path), bytes);
        }

        public void Write(string path, string text) => Write(path, Encoding.UTF8.GetBytes(text));

        public byte[] Read(string path) => File.ReadAllBytes(Full(path));

        public ImportReport Import(bool force = false) => new AssetImporter(Files).Run(force);

        public ImportSettings Sidecar(string source) => ImportSettings.Parse(File.ReadAllText(Full(source + ".wimp")), source);

        public ImportEntry Entry(string source) => AssetImporter.LoadIndex(Files).Single(e => e.Source == source);

        public void Dispose() => _folder.Dispose();
    }

    internal static string Image(int seed) => GltfBuilder.PngUri(16, 16, (x, y) => ((byte)(x * 16), (byte)(y * 16), (byte)(seed * 40), 255));

    /// <summary>A model of two materials that both use the same base colour image; the second also has a normal map: two textures in all (an image used twice is one texture).</summary>
    internal static byte[] Crate(int seed = 1)
    {
        var builder = new GltfBuilder
        {
            Images = $"[{{\"uri\":\"{Image(seed)}\"}},{{\"uri\":\"{Image(seed + 1)}\"}}]",
            Textures = "[{\"source\":0},{\"source\":1}]",
            Materials = "[{\"name\":\"wood\",\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}}},{\"name\":\"metal\",\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}},\"normalTexture\":{\"index\":1}}]",
            Nodes = "[{\"mesh\":0},{\"mesh\":1,\"translation\":[2,0,0]}]",
            Scenes = "[{\"nodes\":[0,1]}]",
        };
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], uvs: [Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY], material: 0);
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], uvs: [Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY], material: 1);
        return builder.ToBytes();
    }

    internal static byte[] Plain()
    {
        var builder = new GltfBuilder { Materials = "[{\"name\":\"flat\"}]" };
        builder.AddMesh(GltfBuilder.Triangle, indices: [0, 1, 2], material: 0);
        return builder.ToBytes();
    }

    internal static readonly string[] s_textureFiles = ["imported/models/crate.glb/0.wtex", "imported/models/crate.glb/1.wtex"];

    // ---- What an import makes ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void EachTextureIsAFileOfItsOwnWithTheUidAndTheImportHashInItsHeader()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());

        ImportReport report = project.Import();

        Assert.True(report.Success);
        ImportEntry entry = project.Entry("models/crate.glb");
        ImportedSubAsset[] textureSubs = [.. entry.SubAssets.Where(s => s.Path.EndsWith(".wtex", StringComparison.Ordinal))];
        Assert.Equal(s_textureFiles, textureSubs.Select(s => s.Path));
        Assert.Equal(["texture/image0", "texture/image1"], textureSubs.Select(s => s.Name));
        ImportSettings sidecar = project.Sidecar("models/crate.glb");
        byte[] hash = Convert.FromHexString(entry.Key)[..16];
        foreach (ImportedSubAsset sub in textureSubs)
        {
            WtexFile texture = WtexFile.Read(project.Read(sub.Path), sub.Path);
            Assert.Equal(sidecar.SubAssets.Single(s => s.Name == sub.Name).Uid, texture.Uid);
            Assert.False(texture.Uid.IsNone);
            Assert.Equal(hash, texture.ImportHash.ToArray());
            Assert.True(texture.Info.IsPortable);
        }

        WmdlFile model = WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl"), "crate.wmdl");
        Assert.Equal(sidecar.Uid, model.Uid);
        Assert.Equal(hash, model.ImportHash.ToArray());
        Assert.Equal(sidecar.SubAssets.Where(s => s.Name.StartsWith("texture/", StringComparison.Ordinal)).Select(s => s.Uid), model.Textures.Select(t => t.Uid));
        Assert.Equal(sidecar.SubAssets.Where(s => s.Name.StartsWith("material/", StringComparison.Ordinal)).Select(s => s.Uid), model.MaterialSlots.Select(s => s.Uid));
        Assert.Contains("<SubAsset name=\"texture/image0\" path=\"imported/models/crate.glb/0.wtex\"/>", project.Files.ReadAllText("res://imported/index.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void ATextureTwoMaterialsShareIsStoredOnce()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());

        project.Import();

        Assert.Equal(2, project.Files.EnumerateFiles("res://imported/models/crate.glb", "*.wtex").Count); // two materials use the first image, and the model has two textures
        Assert.Equal(2, WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl")).MaterialCount);
        ModelData loaded = new ContentLoader(project.Files).LoadModel("res://models/crate.glb");
        Assert.Equal(loaded.Materials[0].BaseColorTexture!.Value.Texture, loaded.Materials[1].BaseColorTexture!.Value.Texture);
        Assert.Equal(2, loaded.Textures.Count);
    }

    [Fact]
    public void TheUidsDoNotChangeWhenTheModelIsImportedAgainAndNothingIsWrittenTwice()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        string sidecar = File.ReadAllText(project.Full("models/crate.glb.wimp"));
        Dictionary<string, byte[]> before = Snapshot(project);
        DateTime textureWritten = File.GetLastWriteTimeUtc(project.Full(s_textureFiles[0]));

        Assert.Empty(project.Import().Imported);
        Assert.Equal(textureWritten, File.GetLastWriteTimeUtc(project.Full(s_textureFiles[0])));
        Assert.Equal(["models/crate.glb"], project.Import(force: true).Imported);

        Assert.Equal(sidecar, File.ReadAllText(project.Full("models/crate.glb.wimp")));
        Dictionary<string, byte[]> after = Snapshot(project);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        foreach (string path in before.Keys)
        {
            Assert.True(before[path].AsSpan().SequenceEqual(after[path]), path + " changed"); // the same UIDs, the same key, the same encoder: the same bytes
        }
    }

    internal static Dictionary<string, byte[]> Snapshot(Project project) =>
        Directory.EnumerateFiles(project.Root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(project.Root, f).Replace('\\', '/'), File.ReadAllBytes);

    [Fact]
    public void ChangingATextureKeepsTheUidAndChangesTheFile()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate(1));
        project.Import();
        AssetUid uid = WtexFile.Read(project.Read(s_textureFiles[0])).Uid;
        byte[] first = project.Read(s_textureFiles[0]);

        project.Write("models/crate.glb", Crate(3));
        Assert.Equal(["models/crate.glb"], project.Import().Imported);

        Assert.Equal(uid, WtexFile.Read(project.Read(s_textureFiles[0])).Uid);
        Assert.NotEqual(first, project.Read(s_textureFiles[0]));
    }

    [Fact]
    public void AModelWithoutTexturesMakesNoFolder()
    {
        using var project = new Project();
        project.Write("models/flat.glb", Plain());

        Assert.True(project.Import().Success);

        Assert.DoesNotContain(project.Entry("models/flat.glb").SubAssets, s => s.Path.EndsWith(".wtex", StringComparison.Ordinal));
        Assert.Empty(new ContentLoader(project.Files).LoadModel("res://models/flat.glb").Textures);
    }

    [Fact]
    public void ATextureTheModelNoLongerHasIsDeleted()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        AssetUid gone = WtexFile.Read(project.Read(s_textureFiles[1])).Uid;

        project.Write("models/crate.glb", Plain());
        Assert.Equal(["models/crate.glb"], project.Import().Imported);

        Assert.DoesNotContain(project.Entry("models/crate.glb").SubAssets, s => s.Path.EndsWith(".wtex", StringComparison.Ordinal));
        Assert.False(project.Files.Exists("res://imported/models/crate.glb/0.wtex"));
        Assert.Null(new AssetDatabase(project.Files).PathOf(gone));
    }

    [Fact]
    public void AnImportThatIsMissingAFileIsMadeAgain()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        var assets = new AssetImporter(project.Files);
        Assert.Equal(AssetStatus.UpToDate, assets.StatusOf("models/crate.glb"));

        File.Delete(project.Full(s_textureFiles[1]));

        Assert.Equal(AssetStatus.NotImported, assets.StatusOf("models/crate.glb"));
        Assert.Equal(["models/crate.glb"], project.Import().Imported);
        Assert.True(File.Exists(project.Full(s_textureFiles[1])));
        Assert.Equal(AssetStatus.UpToDate, assets.StatusOf("models/crate.glb"));
    }

    [Fact]
    public void AnArtifactWhoseSourceIsGoneTakesItsTexturesAndItsFolderWithIt()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Write("models/flat.glb", Plain());
        project.Import();

        File.Delete(project.Full("models/crate.glb"));
        ImportReport report = project.Import();

        Assert.Equal(["imported/models/crate.glb.wmdl"], report.Removed);
        Assert.False(project.Files.Exists("res://imported/models/crate.glb"));
        Assert.True(project.Files.FileExists("res://imported/models/flat.glb.wmdl"));
        Assert.DoesNotContain("crate", project.Files.ReadAllText("res://imported/assets.xml"), StringComparison.Ordinal);
    }

    // ---- UIDs ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheUidsOfTheTexturesResolveToTheirFilesAndBackThroughTheDatabase()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        var database = new AssetDatabase(project.Files);

        foreach (string path in s_textureFiles)
        {
            AssetUid uid = WtexFile.Read(project.Read(path)).Uid;
            Assert.Equal("res://" + path, database.PathOf(uid));
            Assert.Equal(uid, database.UidOf("res://" + path));
            Assert.Equal("res://" + path, database.Resolve(AssetRef.FromUid(uid)));
        }

        Assert.Empty(database.Duplicates);
        Assert.Contains("imported/models/crate.glb/0.wtex", project.Files.ReadAllText("res://imported/assets.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void ATextureThatWasMovedIsFoundByItsUidWhenTheListIsOutOfDate()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        AssetUid uid = WtexFile.Read(project.Read(s_textureFiles[0])).Uid;
        Directory.CreateDirectory(project.Full("imported/elsewhere"));
        File.Move(project.Full(s_textureFiles[0]), project.Full("imported/elsewhere/tex.wtex"));
        var database = new AssetDatabase(project.Files);

        Assert.Equal("res://imported/elsewhere/tex.wtex", database.PathOf(uid)); // the list says where it was; the files say where it is

        var loader = new ContentLoader(project.Files);
        Assert.Equal(2, loader.LoadModel("res://models/crate.glb").Textures.Count); // the model finds it by the UID it lists
    }

    [Fact]
    public void TwoTexturesWithTheSameUidAreReportedAsDuplicates()
    {
        using var project = new Project();
        var uid = new AssetUid(0xABCDEF);
        byte[] texture = WtexFile.Write(new WtexInfo { Width = 1, Height = 1, MipCount = 1, Payload = WtexPayload.Rgba8, Flags = WtexTraits.Portable }, [new byte[4]], new WtexWriteOptions { Uid = uid });
        project.Write("imported/a/0.wtex", texture);
        project.Write("imported/b/0.wtex", texture);
        project.Write("imported/.cooked/c.wtex", texture); // the export cache is not an asset
        project.Write("imported/m.png.wtex", texture); // an artifact of a source: its UID is its source's, not a second one
        project.Write("imported/index.xml", "<Imports version=\"6\"><Import source=\"m.png\" artifact=\"imported/m.png.wtex\" key=\"k\"/></Imports>");
        var database = new AssetDatabase(project.Files);

        (AssetUid duplicated, IReadOnlyList<string> paths) = Assert.Single(database.Duplicates);

        Assert.Equal(uid, duplicated);
        Assert.Equal(["res://imported/a/0.wtex", "res://imported/b/0.wtex"], paths.Order(StringComparer.Ordinal));
        Assert.Contains(database.PathOf(uid), paths);
    }

    [Fact]
    public void ACopyOfAModelAndItsSidecarGetsUidsOfItsOwnForItsTexturesToo()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        project.Write("models/copy.glb", project.Read("models/crate.glb"));
        project.Write("models/copy.glb.wimp", project.Read("models/crate.glb.wimp")); // what copying a model in a file manager does

        ImportReport report = project.Import();

        Assert.True(report.Success);
        Assert.Single(report.Reassigned);
        var database = new AssetDatabase(project.Files);
        Assert.Empty(database.Duplicates);
        string[] copyFiles = ["imported/models/copy.glb/0.wtex", "imported/models/copy.glb/1.wtex"];
        AssetUid[] uids = [.. s_textureFiles.Concat(copyFiles).Select(f => WtexFile.Read(project.Read(f)).Uid)];
        Assert.Equal(4, uids.Distinct().Count());
        Assert.Equal(project.Sidecar("models/copy.glb").SubAssets.Where(s => s.Name.StartsWith("texture/", StringComparison.Ordinal)).Select(s => s.Uid), WmdlFile.Read(project.Read("imported/models/copy.glb.wmdl")).Textures.Select(t => t.Uid)); // the model names the new ones
        Assert.Equal(uids[2], project.Sidecar("models/copy.glb").SubAssets.Single(s => s.Name == "texture/image0").Uid);
        foreach (string path in s_textureFiles.Concat(copyFiles))
        {
            Assert.Equal("res://" + path, database.PathOf(WtexFile.Read(project.Read(path)).Uid));
        }
    }

    // ---- Moving, loading ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void RenamingTheModelMovesItsFolderAndEverythingStillLoads()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        var database = new AssetDatabase(project.Files);
        AssetUid uid = WtexFile.Read(project.Read(s_textureFiles[1])).Uid;
        byte[] texture = project.Read(s_textureFiles[1]);

        MoveReport preview = database.Move("res://models/crate.glb", "res://props/box.glb", dryRun: true);
        Assert.False(preview.Applied);
        Assert.Contains("res://imported/props/box.glb/1.wtex", preview.Files);
        Assert.True(File.Exists(project.Full(s_textureFiles[1])));

        MoveReport report = database.Move("res://models/crate.glb", "res://props/box.glb");

        Assert.True(report.Applied);
        Assert.Empty(report.Warnings);
        Assert.False(project.Files.Exists("res://imported/models/crate.glb")); // the old folder is gone
        Assert.Equal(texture, project.Read("imported/props/box.glb/1.wtex"));
        Assert.True(File.Exists(project.Full("imported/props/box.glb.wmdl")));
        ImportEntry entry = project.Entry("props/box.glb");
        Assert.Equal(["imported/props/box.glb/0.wtex", "imported/props/box.glb/1.wtex", "imported/props/box.glb/m0.wmat", "imported/props/box.glb/m1.wmat"], entry.SubAssets.Select(s => s.Path));
        Assert.Equal("res://imported/props/box.glb/1.wtex", database.PathOf(uid));
        Assert.Contains("imported/props/box.glb/1.wtex", project.Files.ReadAllText("res://imported/assets.xml"), StringComparison.Ordinal);
        Assert.DoesNotContain("crate", project.Files.ReadAllText("res://imported/assets.xml"), StringComparison.Ordinal);

        Assert.Equal(2, new ContentLoader(project.Files).LoadModel("res://props/box.glb").Textures.Count);
        Assert.Empty(project.Import().Imported); // nothing imports again: the artifact is still good
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("props/box.glb"));
    }

    [Fact]
    public void TheLoaderTakesTheTexturesFromTheirFilesAndGivesWhatTheSourceGives()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Write("models/crate.glb.wimp", "<Import compression=\"none\"/>"); // RGBA8, so that the pixels come back exactly
        var loader = new ContentLoader(project.Files);
        ModelData fromSource = loader.LoadModel("res://models/crate.glb", new ContentOptions { TextureCaps = TextureCaps.None });

        project.Import();
        loader.Refresh();
        ModelData imported = loader.LoadModel("res://models/crate.glb");

        Assert.Equal(fromSource.Textures.Count, imported.Textures.Count);
        for (int i = 0; i < fromSource.Textures.Count; i++)
        {
            TextureData a = fromSource.Textures[i];
            TextureData b = imported.Textures[i];
            Assert.Equal((a.Name, a.Format, a.Width, a.Height, a.Srgb, a.Sampler), (b.Name, b.Format, b.Width, b.Height, b.Srgb, b.Sampler));
            Assert.Equal(a.Mips, b.Mips);
        }

        Assert.Equal(fromSource.Meshes[1].Vertices, imported.Meshes[1].Vertices);
        Assert.Equal(fromSource.Materials.Select(m => m.NormalTexture), imported.Materials.Select(m => m.NormalTexture));
    }

    [Fact]
    public void ALoadWithAMissingTextureNamesWhatToDo()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        File.Delete(project.Full(s_textureFiles[0]));
        var loader = new ContentLoader(project.Files);

        string message = Assert.Throws<ContentException>(() => loader.LoadModel("res://models/crate.glb")).Message;

        Assert.Contains("texture 'image0'", message, StringComparison.Ordinal);
        Assert.Contains("Import the model again", message, StringComparison.Ordinal);
    }

    // ---- Failing ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnImportThatCannotWriteAFileLeavesNothingBehind()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Write("imported/models/crate.glb/1.wtex/in_the_way", "this is a folder where a texture goes");

        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.Equal("models/crate.glb", Assert.Single(report.Failed).Source);
        Assert.False(File.Exists(project.Full(s_textureFiles[0]))); // the first texture was written, and is taken back
        Assert.False(File.Exists(project.Full("imported/models/crate.glb.wmdl")));
        Assert.False(File.Exists(project.Full("models/crate.glb.wimp"))); // not even the sidecar: the UIDs were not kept
        Assert.DoesNotContain("crate", File.Exists(project.Full("imported/index.xml")) ? File.ReadAllText(project.Full("imported/index.xml")) : "", StringComparison.Ordinal);
        Assert.True(File.Exists(project.Full("imported/models/crate.glb/1.wtex/in_the_way"))); // what was there is not touched
    }

    [Fact]
    public void AnImportThatFailsHalfWayPutsTheOldFilesBack()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate(1));
        Assert.True(project.Import().Success);
        Dictionary<string, byte[]> before = Snapshot(project);

        // The second texture's file is now a folder: the next import writes the first texture, fails on the second, and has to take the first back.
        File.Delete(project.Full(s_textureFiles[1]));
        project.Write(s_textureFiles[1] + "/in_the_way", "x");
        project.Write("models/crate.glb", Crate(3));
        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.Equal(before["imported/models/crate.glb/0.wtex"], project.Read(s_textureFiles[0]));
        Assert.Equal(before["imported/models/crate.glb.wmdl"], project.Read("imported/models/crate.glb.wmdl"));
        Assert.Equal(before["models/crate.glb.wimp"], project.Read("models/crate.glb.wimp"));
        Assert.Equal(before["imported/index.xml"], project.Read("imported/index.xml")); // the game still has what it had
    }

    [Fact]
    public void AModelThatCannotBeImportedWritesNothing()
    {
        using var project = new Project();
        project.Write("models/bad.glb", "this is not a model");

        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.False(File.Exists(project.Full("imported/models/bad.glb.wmdl")));
        Assert.False(Directory.Exists(project.Full("imported/models/bad.glb")));
        Assert.False(File.Exists(project.Full("models/bad.glb.wimp")));
    }

    // ---- The sidecar says more ----------------------------------------------------------------------------------------------------

    [Fact]
    public void AMaterialRemapAndTheSocketsOfTheSidecarGoIntoTheModel()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Write("materials/paint.wmat", "<Material uid=\"uid://0123456789abc\"/>");
        project.Write("models/crate.glb.wimp", "<Import>\n  <MaterialRemap slot=\"wood\" ref=\"materials/paint.wmat\"/>\n  <MaterialRemap slot=\"metal\" ref=\"uid://0123456789abd\"/>\n  <MaterialRemap slot=\"glass\" ref=\"materials/glass.wmat\"/>\n  <Socket name=\"lid\" node=\"top\" position=\"0 1 0\" rotation=\"0 0 0 1\"/>\n</Import>");

        Assert.True(project.Import().Success);

        WmdlFile model = WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl"));
        Assert.True(AssetUid.TryParse("uid://0123456789abc", out AssetUid paint));
        Assert.True(AssetUid.TryParse("uid://0123456789abd", out AssetUid other));
        Assert.Equal(new AssetRef("res://materials/paint.wmat", paint), model.MaterialSlots[0].Remap);
        Assert.Equal(AssetRef.FromUid(other), model.MaterialSlots[1].Remap);
        Assert.Equal([new ImportSocket("lid", "top", new Vector3(0, 1, 0), Quaternion.Identity)], model.Sockets);
        Assert.True(project.Sidecar("models/crate.glb").MaterialRemaps.Count == 3, "the sidecar keeps what it was given");
    }

    [Theory]
    [InlineData("people/hero.wskl", "res://people/hero.wskl|uid://0123456789abc")]
    [InlineData("res://people/hero.wskl", "res://people/hero.wskl|uid://0123456789abc")]
    [InlineData("uid://0123456789abc", "uid://0123456789abc")]
    [InlineData("res://people/hero.wskl|uid://0123456789abd", "res://people/hero.wskl|uid://0123456789abd")]
    [InlineData("res://people/later.wskl", "res://people/later.wskl")]
    [InlineData("", "")]
    public void TheSkeletonThatTheSidecarNamesGoesIntoTheModel(string written, string kept)
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Write("people/hero.wskl", "<Skeleton uid=\"uid://0123456789abc\"><Joint name=\"Hips\"/></Skeleton>");
        project.Write("models/crate.glb.wimp", $"<Import skeleton=\"{written}\"/>");

        Assert.True(project.Import().Success);
        Assert.Equal(kept, WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl")).Skeleton.ToString());

        // The skeleton is no part of the model: a change to it imports nothing again, another one does.
        project.Write("people/hero.wskl", "<Skeleton uid=\"uid://0123456789abc\"><Joint name=\"Root\"/></Skeleton>");
        Assert.Empty(project.Import().Imported);
        project.Write("models/crate.glb.wimp", File.ReadAllText(project.Full("models/crate.glb.wimp")).Replace($"skeleton=\"{written}\"", "skeleton=\"res://other.wskl\"", StringComparison.Ordinal));
        Assert.Equal(["models/crate.glb"], project.Import().Imported);
        Assert.Equal("res://other.wskl", WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl")).Skeleton.ToString());
    }

    [Fact]
    public void SocketsAreTakenOutOfASidecarAndTheRestStaysAsItIs()
    {
        const string Before = "<Import uid=\"uid://0123456789abc\">\n  <!-- hands -->\n  <Socket name=\"palm\" node=\"Hand\"/>\n  <Socket\n    name=\"hat\" node='Head' ></Socket>\n  <Collision kind=\"box\"/>\n  <Socket name=\"a &amp; b\"/>\n</Import>\n";
        string after = ImportSidecar.RemoveSockets(Before, ["hat", "a & b", "none"]);
        Assert.Contains("  <!-- hands -->\n  <Socket name=\"palm\" node=\"Hand\"/>\n", after, StringComparison.Ordinal);
        Assert.Contains("<Collision kind=\"box\"/>", after, StringComparison.Ordinal);
        Assert.Equal(["palm"], ImportSettings.Parse(after, "a.wimp").Sockets.Select(s => s.Name));
        Assert.Same(Before, ImportSidecar.RemoveSockets(Before, ["none"]));
        Assert.Equal("", ImportSidecar.RemoveSockets("", ["hat"]));
        Assert.Throws<ContentException>(() => ImportSidecar.RemoveSockets("<Other/>", ["hat"]));
    }

    [Theory]
    [InlineData("people/hero.glb", "not a .wskl")]
    [InlineData("uid://nope", "not an asset reference")]
    [InlineData("a|b", "not an asset reference")]
    public void ASkeletonThatIsNoneIsRefused(string written, string mention) =>
        Assert.Contains(mention, Assert.Throws<ContentException>(() => ImportSettings.Parse($"<Import skeleton=\"{written}\"/>", "a.glb.wimp")).Message, StringComparison.Ordinal);

    [Fact]
    public void AModelFileFromBeforeSkeletonsNamesNoneAndADamagedNameIsRefused()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Write("models/crate.glb.wimp", "<Import skeleton=\"res://hero.wskl\"/>");
        Assert.True(project.Import().Success);
        BinaryAsset now = BinaryAsset.Read(project.Read("imported/models/crate.glb.wmdl"), "crate");

        byte[] With(int version, byte[] meta)
        {
            var writer = new BinaryAssetWriter(WmdlFile.Magic, version);
            writer.AddMeta(meta);
            for (int i = 1; i < now.Blocks.Count; i++)
            {
                BinaryBlock b = now.Blocks[i];
                writer.AddBlock(b.Kind, now.ReadBlock(i).ToArray(), b.Codec, b.AlignmentLog2, b.Stride, b.Flags);
            }

            return writer.ToArray();
        }

        byte[] meta = now.Meta.ToArray();
        int name = "res://hero.wskl".Length;
        WmdlFile old = WmdlFile.Read(With(7, meta[..^(4 + name)]), "old.wmdl");
        Assert.True(old.Skeleton.IsEmpty);
        Assert.Empty(old.ReadAnimations().Sockets);
        Assert.Contains("skeleton", Assert.Throws<ContentException>(() => WmdlFile.Read(With(8, [.. meta[..^1], (byte)'x']), "x.wmdl")).Message, StringComparison.Ordinal);
        Assert.Throws<ContentException>(() => WmdlFile.Read(With(8, meta[..^1]), "x.wmdl"));
    }

    [Fact]
    public void ChangingTheRemapsOfTheSidecarImportsTheModelAgain()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();

        project.Write("models/crate.glb.wimp", File.ReadAllText(project.Full("models/crate.glb.wimp")).Replace("</Import>", "  <MaterialRemap slot=\"wood\" ref=\"materials/paint.wmat\"/>\n</Import>", StringComparison.Ordinal));

        Assert.Equal(["models/crate.glb"], project.Import().Imported);
        Assert.Equal("res://materials/paint.wmat", WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl")).MaterialSlots[0].Remap.Path);
    }

    // ---- Packing ------------------------------------------------------------------------------------------------------------------

    /// <summary>A glTF with a buffer and a texture as files of their own: what a model from a modelling tool is.</summary>
    private static (string Gltf, byte[] Bin) ModelWithFiles()
    {
        var builder = new GltfBuilder
        {
            Images = "[{\"uri\":\"wood.png\"}]",
            Textures = "[{\"source\":0}]",
            Materials = "[{\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}}}]",
        };
        string text = Encoding.UTF8.GetString(builder.AddMesh(GltfBuilder.Triangle, indices: [0, 1, 2], material: 0).ToBytes());
        Match match = Regex.Match(text, "\"uri\":\"data:application/octet-stream;base64,([^\"]+)\"");
        return (text.Replace(match.Value, "\"uri\":\"car.bin\"", StringComparison.Ordinal), Convert.FromBase64String(match.Groups[1].Value));
    }

    [Fact]
    public void ACookedPackHoldsTheModelAndItsTexturesAndNotTheSources()
    {
        using var project = new Project();
        (string gltf, byte[] bin) = ModelWithFiles();
        project.Write("models/car.gltf", gltf);
        project.Write("models/car.bin", bin);
        project.Write("models/wood.png", Convert.FromBase64String(Image(2)["data:image/png;base64,".Length..]));
        Assert.True(project.Import().Success);
        AssetUid uid = WtexFile.Read(project.Read("imported/models/car.gltf/0.wtex")).Uid;
        string output = Path.Combine(project.Root, "..", "pack-" + Guid.NewGuid().ToString("N"), "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = output, Cooked = true });

        using (PackSource pack = PackSource.Open(report.Parts[0]))
        {
            var files = new VirtualFileSystem();
            files.Mount("res://", pack);
            List<string> paths = [.. files.EnumerateFiles("res://", recursive: true).Select(p => p["res://".Length..])];
            Assert.Contains("imported/models/car.gltf.wmdl", paths);
            Assert.Contains("imported/models/car.gltf/0.wtex", paths);
            Assert.DoesNotContain("models/car.gltf", paths);
            Assert.DoesNotContain("models/car.bin", paths); // what the import read is not shipped
            Assert.DoesNotContain("models/wood.png", paths);
            Assert.DoesNotContain("models/car.gltf.wimp", paths);

            var loader = new ContentLoader(files);
            ModelData model = loader.LoadModel("res://models/car.gltf", new ContentOptions { TextureCaps = new TextureCaps(Bc: true, Astc: false) }); // found by the path of the source it replaced, its texture by the folder of the artifact
            Assert.Single(model.Textures);
            Assert.Equal((16, PixelFormat.Bc7SrgbBlock, true), (model.Textures[0].Width, model.Textures[0].Format, model.Textures[0].IsPacked)); // cooked: BC7, read as it is
            Assert.Equal("res://imported/models/car.gltf/0.wtex", new AssetDatabase(files).PathOf(uid)); // and the cooked list of UIDs names it
        }

        Directory.Delete(Path.GetDirectoryName(output)!, recursive: true);
    }

    [Fact]
    public void EachMaterialIsAWmatSubAssetWithSidecarUidAndTextureRefs()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());

        ImportReport report = project.Import();
        Assert.True(report.Success);

        ImportEntry entry = project.Entry("models/crate.glb");
        ImportedSubAsset[] materialSubs = [.. entry.SubAssets.Where(s => s.Path.EndsWith(".wmat", StringComparison.Ordinal))];
        Assert.Equal(["imported/models/crate.glb/m0.wmat", "imported/models/crate.glb/m1.wmat"], materialSubs.Select(s => s.Path));

        ImportSettings sidecar = project.Sidecar("models/crate.glb");
        WmdlFile model = WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl"), "crate.wmdl");
        Assert.Equal(materialSubs.Length, model.MaterialSlots.Count);

        for (int i = 0; i < materialSubs.Length; i++)
        {
            ImportedSubAsset sub = materialSubs[i];
            AssetUid sidecarUid = sidecar.SubAssets.Single(s => s.Name == sub.Name).Uid;
            Assert.Equal(sidecarUid, model.MaterialSlots[i].Uid);

            MaterialAsset loaded = MaterialAsset.Load(project.Files, "res://" + sub.Path);
            Assert.Equal(sidecarUid, loaded.Uid);
            Assert.True(loaded.Shader.IsEmpty);
            Assert.Contains(loaded.Parameters, p => p.Name == "baseColor");
            Assert.Contains(loaded.Parameters, p => p.Name == "metallic");
            Assert.Contains(loaded.Parameters, p => p.Name == "roughness");
            Assert.All(loaded.Textures, t => Assert.StartsWith("res://imported/models/crate.glb/", t.Ref.Path, StringComparison.Ordinal));
            Assert.All(loaded.Textures, t => Assert.False(t.Ref.Uid.IsNone));
        }

        // Re-importing without changes is a no-op and preserves material UIDs.
        ImportReport second = project.Import();
        Assert.Empty(second.Imported);
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("models/crate.glb"));
    }

    [Fact]
    public void MaterialMapperFromMaterialDataRoundTripsExtensionFields()
    {
        var texUid = AssetUid.New();
        var matUid = AssetUid.New();
        var source = new MaterialData
        {
            Name = "custom",
            BaseColorFactor = new Vector4(0.8f, 0.2f, 0.1f, 0.9f),
            BaseColorTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f),
            MetallicFactor = 0.25f,
            RoughnessFactor = 0.6f,
            NormalScale = 1.4f,
            OcclusionStrength = 0.7f,
            EmissiveFactor = new Vector3(0.5f, 0.4f, 0.1f),
            AlphaMode = AlphaMode.Mask,
            AlphaCutoff = 0.35f,
            DoubleSided = true,
            Unlit = true,
            ClearcoatFactor = 0.8f,
            ClearcoatRoughnessFactor = 0.2f,
            ClearcoatNormalScale = 0.9f,
            SheenColorFactor = new Vector3(0.3f, 0.4f, 0.5f),
            SheenRoughnessFactor = 0.45f,
            SpecularFactor = 0.85f,
            SpecularColorFactor = new Vector3(0.9f, 0.8f, 0.7f),
            Ior = 1.65f,
            AnisotropyStrength = 0.5f,
            AnisotropyRotation = 0.75f,
        };

        MaterialAsset asset = MaterialMapper.FromMaterialData(source, matUid, i => new AssetRef($"res://imported/m/{i}.wtex", texUid));
        ResolvedMaterial resolved = asset.Resolve(new AssetDatabase(new VirtualFileSystem()), "res://imported/m/m0.wmat");
        var textures = new Dictionary<string, TextureData>
        {
            ["baseColor"] = new TextureData("albedo", PixelFormat.R8G8B8A8Srgb, 1, 1, new byte[] { 255, 255, 255, 255 }, [0L], true, SamplerData.Default),
        };

        (MaterialData roundTripped, List<TextureData> loadedTextures) = MaterialMapper.ToMaterialData(resolved, "custom", textures);
        Assert.Single(loadedTextures);
        Assert.Equal(source.BaseColorFactor, roundTripped.BaseColorFactor);
        Assert.Equal(source.MetallicFactor, roundTripped.MetallicFactor);
        Assert.Equal(source.RoughnessFactor, roundTripped.RoughnessFactor);
        Assert.Equal(source.NormalScale, roundTripped.NormalScale);
        Assert.Equal(source.OcclusionStrength, roundTripped.OcclusionStrength);
        Assert.Equal(source.EmissiveFactor, roundTripped.EmissiveFactor);
        Assert.Equal(source.AlphaMode, roundTripped.AlphaMode);
        Assert.Equal(source.AlphaCutoff, roundTripped.AlphaCutoff);
        Assert.Equal(source.DoubleSided, roundTripped.DoubleSided);
        Assert.Equal(source.Unlit, roundTripped.Unlit);
        Assert.Equal(source.ClearcoatFactor, roundTripped.ClearcoatFactor);
        Assert.Equal(source.ClearcoatRoughnessFactor, roundTripped.ClearcoatRoughnessFactor);
        Assert.Equal(source.ClearcoatNormalScale, roundTripped.ClearcoatNormalScale);
        Assert.Equal(source.SheenColorFactor, roundTripped.SheenColorFactor);
        Assert.Equal(source.SheenRoughnessFactor, roundTripped.SheenRoughnessFactor);
        Assert.Equal(source.SpecularFactor, roundTripped.SpecularFactor);
        Assert.Equal(source.SpecularColorFactor, roundTripped.SpecularColorFactor);
        Assert.Equal(source.Ior, roundTripped.Ior);
        Assert.Equal(source.AnisotropyStrength, roundTripped.AnisotropyStrength);
        Assert.Equal(source.AnisotropyRotation, roundTripped.AnisotropyRotation);
    }
}
