using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Formats;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Content.Packs;
using Weft.Content.Textures;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Xunit;
using Project = Weft.Content.Tests.ModelSubAssetTests.Project;

namespace Weft.Content.Tests;

/// <summary>What the import of a model must never do (delete what is not its own, abort the run, keep UIDs that no sidecar lists) and what it does when files disagree.</summary>
public class ModelImportHardeningTests
{
    private static byte[] Crate(int seed = 1) => ModelSubAssetTests.Crate(seed);

    private static string[] TextureFiles => ModelSubAssetTests.s_textureFiles;

    // ---- The index is a cache that can be wrong ------------------------------------------------------------------------------------

    [Fact]
    public void AnIndexCannotMakeTheImportDeleteWhatIsNotTheCacheOfItsSource()
    {
        using var project = new Project();
        project.Write("models/keep.glb", ModelSubAssetTests.Plain());
        project.Write("models/keep.glb.wimp", "<Import uid=\"uid://0123456789abc\"/>");
        project.Write("models/car.glb", ModelSubAssetTests.Plain());
        project.Write("notes/keep.txt", "mine");
        project.Write("imported/models/other.glb/0.wtex", "another model's texture");
        project.Write("imported/models/other.glb.wmdl", "another model");
        project.Write("imported/.cooked/c.wtex", "the export cache");
        project.Write("imported/models/folder/x.txt", "a folder of the cache");
        project.Write("imported/index.xml", """
            <Imports version="6">
              <Import source="gone1.glb" artifact="models" key="k"/>
              <Import source="gone2.glb" artifact="imported" key="k"/>
              <Import source="gone3.glb" artifact="" key="k"/>
              <Import source="gone4.glb" artifact="imported/gone4.glb.wmdl" key="k">
                <SubAsset name="a" path="imported/models"/>
                <SubAsset name="b" path="imported/.cooked"/>
                <SubAsset name="c" path="imported/models/other.glb/0.wtex"/>
                <SubAsset name="d" path="imported/models/other.glb.wmdl"/>
                <SubAsset name="e" path="imported/assets.xml"/>
                <SubAsset name="f" path="models/keep.glb"/>
                <SubAsset name="g" path="imported/gone4.glb/../../notes/keep.txt"/>
                <SubAsset name="h" path="imported/gone4.glb/models"/>
              </Import>
              <Import source="models/car.glb" artifact="models" key="k"/>
              <Import source="notes" artifact="imported/notes.wmdl" key="k"/>
              <Import source="models/../notes/keep.txt" artifact="imported/models/../notes/keep.txt.wmdl" key="k"/>
            </Imports>
            """);

        ImportReport report = project.Import();

        Assert.True(report.Success);
        Assert.Contains("models/car.glb", report.Imported); // its entry was no entry: it is imported, and what was imported there before does not matter
        foreach (string kept in new[] { "models/keep.glb", "models/keep.glb.wimp", "models/car.glb", "notes/keep.txt", "imported/models/other.glb/0.wtex", "imported/models/other.glb.wmdl", "imported/.cooked/c.wtex", "imported/models/folder/x.txt" })
        {
            Assert.True(File.Exists(project.Full(kept)), kept + " was deleted");
        }

        Assert.DoesNotContain("gone", project.Files.ReadAllText("res://imported/index.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void AnIndexEntryIsOnlyWhatTheImporterWouldHaveWritten()
    {
        using var project = new Project();
        project.Write("imported/index.xml", """
            <Imports version="6">
              <Import source="a.glb" artifact="imported/a.glb.wmdl" key="k"><SubAsset name="x" path="imported/a.glb/0.wtex"/><SubAsset name="y" path="imported/a.glb/sub/1.wtex"/><SubAsset name="z" path="imported/b.glb/0.wtex"/></Import>
              <Import source="crate..v2.glb" artifact="imported/crate..v2.glb.wmdl" key="k"><SubAsset name="x" path="imported/crate..v2.glb/0.wtex"/></Import>
              <Import source="c.glb" artifact="imported/c.glb/inner.wmdl" key="k"/>
              <Import source="d.glb" artifact="imported/d.glb" key="k"/>
              <Import source="../e.glb" artifact="imported/../e.glb.wmdl" key="k"/>
            </Imports>
            """);

        IReadOnlyList<ImportEntry> entries = AssetImporter.LoadIndex(project.Files);

        Assert.Equal(["a.glb", "crate..v2.glb"], entries.Select(e => e.Source).Order(StringComparer.Ordinal));
        Assert.Equal(["imported/a.glb/0.wtex"], entries.Single(e => e.Source == "a.glb").SubAssets.Select(s => s.Path));
        Assert.Equal(["imported/crate..v2.glb/0.wtex"], entries.Single(e => e.Source == "crate..v2.glb").SubAssets.Select(s => s.Path)); // dots in a name are not a path that goes up
    }

    [Fact]
    public void AModelWhoseNameHasTwoDotsKeepsItsTexturesWhenItIsMoved()
    {
        using var project = new Project();
        project.Write("models/crate..v2.glb", Crate());
        Assert.True(project.Import().Success);
        Assert.Equal(4, project.Entry("models/crate..v2.glb").SubAssets.Count);

        new AssetDatabase(project.Files).Move("res://models/crate..v2.glb", "res://props/box.glb");

        Assert.False(project.Files.Exists("res://imported/models/crate..v2.glb"));
        Assert.True(File.Exists(project.Full("imported/props/box.glb/1.wtex")));
        Assert.Equal(2, new ContentLoader(project.Files).LoadModel("res://props/box.glb").Textures.Count);
    }

    [Fact]
    public void ADeletedFileOfTheCacheIsDeletedAsAFileAndNeverAsAFolder()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        File.Delete(project.Full("models/crate.glb"));
        // A folder where a file of the entry should be: it is not the importer's, and is left with what is in it.
        File.Delete(project.Full(TextureFiles[0]));
        project.Write(TextureFiles[0] + "/in_the_way", "x");

        ImportReport report = project.Import();

        Assert.True(report.Success);
        Assert.True(File.Exists(project.Full(TextureFiles[0] + "/in_the_way")));
        Assert.False(File.Exists(project.Full("imported/models/crate.glb.wmdl")));
    }

    // ---- One asset's failure is its own ----------------------------------------------------------------------------------------------

    [Fact]
    public void AModelThatIsBrokenInAWayNobodyThoughtOfIsOneFailure()
    {
        using var project = new Project();
        string json = Encoding.UTF8.GetString(Crate());
        int start = json.IndexOf("data:image/png;base64,", StringComparison.Ordinal);
        project.Write("models/a_broken.gltf", json.Insert(start + "data:image/png;base64,".Length, "@@@"));
        project.Write("models/b_good.glb", Crate());
        project.Write("textures/good.png", Png.Encode(2, 2, new byte[16]));

        ImportReport report = project.Import();

        (string source, string message) = Assert.Single(report.Failed);
        Assert.Equal("models/a_broken.gltf", source);
        Assert.Contains("base64", message, StringComparison.Ordinal);
        Assert.Equal(["models/b_good.glb", "textures/good.png"], report.Imported);
        Assert.Empty(project.Import().Imported);
    }

    private sealed class Thrower(Func<string, Exception?> failure) : IAssetImporter
    {
        public string Name => "thrower";

        public IReadOnlyList<string> Extensions { get; } = [".thr"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => failure(context.Source) is { } e ? throw e : new ImportResult([1, 2, 3], ".out");
    }

    [Fact]
    public void WhatAnImporterThrowsIsTheFailureOfItsAsset()
    {
        using var project = new Project();
        project.Write("a.thr", "a");
        project.Write("b.thr", "b");

        ImportReport report = new AssetImporter(project.Files, [new Thrower(s => s == "a.thr" ? new InvalidOperationException("no such luck") : null)]).Run();

        Assert.Equal([("a.thr", "InvalidOperationException: no such luck")], report.Failed);
        Assert.Equal(["b.thr"], report.Imported);
    }

    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(OutOfMemoryException))]
    public void ARunThatIsStoppedKeepsWhatItHasDone(Type stop)
    {
        using var project = new Project();
        project.Write("a.thr", "a");
        project.Write("b.thr", "b");
        project.Write("c.thr", "c");
        Assert.Equal(3, new AssetImporter(project.Files, [new Thrower(_ => null)]).Run().Imported.Count);
        project.Write("a.thr", "a2");
        project.Write("b.thr", "b2");

        Assert.Throws(stop, () => new AssetImporter(project.Files, [new Thrower(s => s == "b.thr" ? (Exception)Activator.CreateInstance(stop)! : null)]).Run());

        Assert.Equal(["b.thr"], new AssetImporter(project.Files, [new Thrower(_ => null)]).Run().Imported);
    }

    [Fact]
    public void ARunWritesWhatItHasDoneAsItGoes()
    {
        using var project = new Project();
        project.Write("a.thr", "a");
        project.Write("b.thr", "b");
        project.Write("c.thr", "c");
        var known = new List<int>();
        IAssetImporter[] importers = [new Thrower(_ =>
        {
            known.Add(AssetImporter.LoadIndex(project.Files).Count); // what is left if the program is killed now
            return null;
        })];

        _ = new AssetImporter(project.Files, importers) { SaveEvery = TimeSpan.Zero }.Run();

        Assert.Equal([0, 1, 2], known);
    }

    private static byte[] ManyPrimitives(int count)
    {
        var builder = new GltfBuilder { Materials = "[{\"name\":\"flat\"}]", Nodes = "[" + string.Join(',', Enumerable.Range(0, count).Select(i => $"{{\"mesh\":{i}}}")) + "]", Scenes = "[{\"nodes\":[" + string.Join(',', Enumerable.Range(0, count)) + "]}]" };
        for (int i = 0; i < count; i++)
        {
            builder.AddMesh(GltfBuilder.Triangle, indices: [0, 1, 2], material: 0, name: "m" + i);
        }

        return builder.ToBytes();
    }

    [Fact]
    public void AModelWithTooManyPrimitivesFailsOnItsOwnAndTheRunGoesOn()
    {
        using var project = new Project();
        project.Write("models/city.glb", ManyPrimitives(WmdlFile.MaxMeshes + 1));
        project.Write("models/crate.glb", Crate());

        ImportReport report = project.Import();

        (string source, string message) = Assert.Single(report.Failed);
        Assert.Equal("models/city.glb", source);
        Assert.Contains("2048 primitives", message, StringComparison.Ordinal);
        Assert.Contains("at most 2047", message, StringComparison.Ordinal);
        Assert.Equal(["models/crate.glb"], report.Imported);
        Assert.True(File.Exists(project.Full("imported/index.xml")));
        Assert.Contains("models/crate.glb", project.Files.ReadAllText("res://imported/assets.xml"), StringComparison.Ordinal);
        Assert.False(File.Exists(project.Full("imported/models/city.glb.wmdl")));
        Assert.False(File.Exists(project.Full("models/city.glb.wimp")));
        Assert.Equal(["models/city.glb"], project.Import().Failed.Select(f => f.Source)); // and the next run is the same, with the crate up to date
    }

    [Fact]
    public void AModelAtTheLimitOfPrimitivesImports()
    {
        using var project = new Project();
        project.Write("models/town.glb", ManyPrimitives(WmdlFile.MaxMeshes));

        Assert.True(project.Import().Success);
        Assert.Equal(WmdlFile.MaxMeshes, new ContentLoader(project.Files).LoadModel("res://models/town.glb").Meshes.Count);
    }

    [Fact]
    public void AFileThatCannotBeDeletedDoesNotStopTheRun()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("A folder is made read-only with Unix modes here.");
            return;
        }

        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Write("models/flat.glb", ModelSubAssetTests.Plain());
        project.Import();
        File.Delete(project.Full("models/crate.glb"));
        File.Delete(project.Full("models/flat.glb"));
        string locked = project.Full("imported/models/crate.glb");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.SkipWhen(CanWriteIn(locked), "The folder is still writable (running as root?).");

            ImportReport report = project.Import();

            Assert.True(report.Success);
            Assert.Equal(["imported/models/flat.glb.wmdl"], report.Removed); // the other asset's files went
            Assert.Contains("models/crate.glb", project.Files.ReadAllText("res://imported/index.xml"), StringComparison.Ordinal); // and the entry stays, for the next run
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Contains("imported/models/crate.glb.wmdl", project.Import().Removed);
        Assert.False(Directory.Exists(locked));
    }

    private static bool CanWriteIn(string folder)
    {
        try
        {
            string probe = Path.Combine(folder, "probe");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public void ARenameThatOnlyChangesTheCaseOfTheNamesDoesNotLoseWhatWasJustWritten()
    {
        using var project = new Project();
        project.Write("models/car.glb", Crate());
        // The index of the last run knows the model as Car.glb: the folder (or a person) renamed it. On a file system that folds case, the files of that entry are the new ones.
        project.Write("imported/index.xml", """
            <Imports version="6">
              <Import source="models/Car.glb" artifact="imported/models/Car.glb.wmdl" key="k">
                <SubAsset name="texture/image0" path="imported/models/Car.glb/0.wtex"/>
              </Import>
            </Imports>
            """);
        project.Write("imported/models/Car.glb.wmdl", "the old spelling's artifact");

        ImportReport report = project.Import();

        Assert.True(report.Success);
        ImportEntry entry = project.Entry("models/car.glb");
        Assert.True(File.Exists(project.Full(entry.Artifact)));
        Assert.All(entry.SubAssets, s => Assert.True(File.Exists(project.Full(s.Path)), s.Path));
        Assert.Equal(2, new ContentLoader(project.Files).LoadModel("res://models/car.glb").Textures.Count);
    }

    // ---- UIDs: the sidecar and the files agree --------------------------------------------------------------------------------------

    [Fact]
    public void AModelsTexturesKeepTheirUidsWhenItsSidecarIsDeleted()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        AssetUid[] uids = [.. TextureFiles.Select(f => WtexFile.Read(project.Read(f)).Uid)];

        File.Delete(project.Full("models/crate.glb.wimp"));
        Assert.Empty(project.Import().Imported); // nothing changed: the sidecar is written again, with the UIDs the files have
        Assert.Equal(uids, project.Sidecar("models/crate.glb").SubAssets.Where(s => s.Name.StartsWith("texture/", StringComparison.Ordinal)).Select(s => s.Uid));

        File.Delete(project.Full("models/crate.glb.wimp"));
        project.Write("models/crate.glb", Crate(3)); // and when the model changes in the same run
        Assert.Equal(["models/crate.glb"], project.Import().Imported);
        Assert.Equal(uids, project.Sidecar("models/crate.glb").SubAssets.Where(s => s.Name.StartsWith("texture/", StringComparison.Ordinal)).Select(s => s.Uid));
        Assert.Equal(uids, TextureFiles.Select(f => WtexFile.Read(project.Read(f)).Uid));
    }

    [Fact]
    public void AUidInTheSidecarThatTheFilesDoNotHaveImportsTheModelAgain()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        AssetUid before = WtexFile.Read(project.Read(TextureFiles[0])).Uid;
        string sidecar = File.ReadAllText(project.Full("models/crate.glb.wimp"));
        var other = AssetUid.New();
        project.Write("models/crate.glb.wimp", sidecar.Replace(before.ToString(), other.ToString(), StringComparison.Ordinal)); // an import that did not finish, or a copy that was given new ones

        Assert.Equal(["models/crate.glb"], project.Import().Imported);

        Assert.Equal(other, WtexFile.Read(project.Read(TextureFiles[0])).Uid);
        Assert.Contains(other, WmdlFile.Read(project.Read("imported/models/crate.glb.wmdl")).Textures.Select(t => t.Uid));
        Assert.Empty(project.Import().Imported);
    }

    [Fact]
    public void ACopyOfAModelWithoutTexturesGetsUidsOfItsOwnInItsFilesToo()
    {
        using var project = new Project();
        project.Write("models/flat.glb", ModelSubAssetTests.Plain());
        project.Import();
        project.Write("models/copy.glb", project.Read("models/flat.glb"));
        project.Write("models/copy.glb.wimp", project.Read("models/flat.glb.wimp"));

        ImportReport report = project.Import();

        Assert.Single(report.Reassigned);
        AssetUid flat = project.Sidecar("models/flat.glb").Uid;
        AssetUid copy = project.Sidecar("models/copy.glb").Uid;
        Assert.NotEqual(flat, copy);
        Assert.Equal(flat, WmdlFile.Read(project.Read("imported/models/flat.glb.wmdl")).Uid);
        Assert.Equal(copy, WmdlFile.Read(project.Read("imported/models/copy.glb.wmdl")).Uid);
        Assert.NotEqual(WmdlFile.Read(project.Read("imported/models/flat.glb.wmdl")).MaterialSlots[0].Uid, WmdlFile.Read(project.Read("imported/models/copy.glb.wmdl")).MaterialSlots[0].Uid);
    }

    /// <summary>The model importer, counted: how many times a run made the model.</summary>
    private sealed class CountingImporter : IAssetImporter
    {
        private readonly ModelImporter _inner = new();

        public List<string> Imported { get; } = [];

        public string Name => _inner.Name;

        public IReadOnlyList<string> Extensions => _inner.Extensions;

        public string Fingerprint => _inner.Fingerprint;

        public ImportResult? Import(ImportContext context)
        {
            Imported.Add(context.Source);
            return _inner.Import(context);
        }
    }

    [Fact]
    public void ANewCopyIsEncodedOnceAndAnImportedOneWhoseUidsChangedIsImportedAgain()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        var counting = new CountingImporter();
        IReadOnlyList<IAssetImporter> importers = [counting, new ImageImporter()];
        new AssetImporter(project.Files, importers).Run();
        counting.Imported.Clear();
        project.Write("models/copy.glb", project.Read("models/crate.glb"));
        project.Write("models/copy.glb.wimp", project.Read("models/crate.glb.wimp"));

        ImportReport report = new AssetImporter(project.Files, importers).Run();

        Assert.Equal(["models/copy.glb"], counting.Imported); // once: the copy was given its UIDs before it was imported, and the original was up to date
        Assert.Single(report.Reassigned);
        Assert.Empty(new AssetDatabase(project.Files).Duplicates);

        // The same copy, imported already, is then given the original's sub-asset UIDs by a tool that changed only its own: the run finds them shared, and the copy gets new ones.
        string copySidecar = File.ReadAllText(project.Full("models/copy.glb.wimp"));
        string crateSidecar = File.ReadAllText(project.Full("models/crate.glb.wimp"));
        AssetUid[] crate = [.. project.Sidecar("models/crate.glb").SubAssets.Select(s => s.Uid)];
        AssetUid[] mine = [.. project.Sidecar("models/copy.glb").SubAssets.Select(s => s.Uid)];
        string shared = copySidecar;
        for (int i = 0; i < mine.Length; i++)
        {
            shared = shared.Replace(mine[i].ToString(), crate[i].ToString(), StringComparison.Ordinal);
        }

        project.Write("models/copy.glb.wimp", shared);
        counting.Imported.Clear();
        new AssetImporter(project.Files, importers).Run();

        Assert.Equal(["models/copy.glb"], counting.Imported);
        Assert.Empty(new AssetDatabase(project.Files).Duplicates);
        Assert.Equal(crateSidecar, File.ReadAllText(project.Full("models/crate.glb.wimp"))); // the original keeps what it had
    }

    // ---- The files of one import belong together ------------------------------------------------------------------------------------

    [Fact]
    public void ATextureFromAnotherImportThanTheModelIsRefused()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate(1));
        project.Import();
        using var other = new Project();
        other.Write("models/crate.glb", Crate(5));
        other.Import();
        File.WriteAllBytes(project.Full(TextureFiles[0]), other.Read(TextureFiles[0])); // what an interrupted import, or a copy of a file, leaves

        string message = Assert.Throws<ContentException>(() => new ContentLoader(project.Files).LoadModel("res://models/crate.glb")).Message;

        Assert.Contains("not from the same import", message, StringComparison.Ordinal);
        Assert.Contains("image0", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASuccessfulImportLeavesNoCopiesOfTheFilesItReplaced()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate(1));
        project.Import();
        project.Write("models/crate.glb", Crate(3));
        project.Import();
        project.Import(force: true);

        Assert.Empty(Directory.EnumerateFiles(project.Root, "*.bak", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(project.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void AFailedImportLeavesNoCopiesEither()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate(1));
        project.Import();
        File.Delete(project.Full(TextureFiles[1]));
        project.Write(TextureFiles[1] + "/in_the_way", "x");
        project.Write("models/crate.glb", Crate(3));

        Assert.False(project.Import().Success);

        Assert.Empty(Directory.EnumerateFiles(project.Root, "*.bak", SearchOption.AllDirectories));
    }

    // ---- The sidecar does not grow without end -------------------------------------------------------------------------------------

    [Fact]
    public void NamesThatAreNoLongerAskedForGoWhenThereAreTooMany()
    {
        string Element(int i) => $"  <SubAsset name=\"texture/old{i}\" uid=\"{new AssetUid((ulong)i + 1000)}\"/>\n";
        string many = "<Import uid=\"uid://0123456789abc\">\n" + string.Concat(Enumerable.Range(0, ImportSidecar.PruneAbove + 10).Select(Element)) + "</Import>\n";
        string few = "<Import uid=\"uid://0123456789abc\">\n" + string.Concat(Enumerable.Range(0, 10).Select(Element)) + "</Import>\n";
        ImportSubAsset added = new("texture/new", new AssetUid(5));
        HashSet<string> requested = ["texture/new", "texture/old3"];

        ImportSettings pruned = ImportSettings.Parse(ImportSidecar.Refresh(many, new string('0', 64), [added], requested), "many");
        ImportSettings kept = ImportSettings.Parse(ImportSidecar.Refresh(few, new string('0', 64), [added], requested), "few");

        Assert.Equal(["texture/new", "texture/old3"], pruned.SubAssets.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.Equal(11, kept.SubAssets.Count); // under the limit nothing is taken out: a name that comes back has its UID
        Assert.Equal(new AssetUid(1003), pruned.SubAssets.Single(s => s.Name == "texture/old3").Uid);
    }

    [Fact]
    public void ASidecarThatWouldBeTooLongIsAFailureOfTheModelAndNotAFileThatCannotBeRead()
    {
        string name = new('n', 250);
        string text = "<Import uid=\"uid://0123456789abc\">\n" + string.Concat(Enumerable.Range(0, 4000).Select(i => $"  <SubAsset name=\"{name}{i:D4}\" uid=\"{new AssetUid((ulong)i + 1000)}\"/>\n")) + "</Import>\n";
        var requested = new HashSet<string>(Enumerable.Range(0, 4000).Select(i => $"{name}{i:D4}"));

        ContentException e = Assert.Throws<ContentException>(() => ImportSidecar.Refresh(text, new string('0', 64), [], requested));

        Assert.Contains("too many sub-assets", e.Message, StringComparison.Ordinal);
    }

    // ---- Names ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void OneImageUsedAsColourAndAsDataIsNamedByWhatItIsWhateverTheOrderOfTheModel()
    {
        string Gltf(bool colourFirst)
        {
            string image = ModelSubAssetTests.Image(2);
            string colour = "\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}}";
            string normal = "\"normalTexture\":{\"index\":0}";
            var builder = new GltfBuilder { Images = $"[{{\"uri\":\"{image}\"}}]", Textures = "[{\"source\":0}]", Materials = "[{" + (colourFirst ? colour + "," + normal : normal + "," + colour) + "}]" };
            builder.AddMesh(GltfBuilder.Triangle, indices: [0, 1, 2], material: 0);
            return Encoding.UTF8.GetString(builder.ToBytes());
        }

        Dictionary<string, bool> Names(bool colourFirst)
        {
            ModelData model = GltfLoader.Load(Encoding.UTF8.GetBytes(Gltf(colourFirst)), "", new ContentOptions { TextureCaps = TextureCaps.None }, "m");
            List<string> names = ModelImporter.SubAssetNames(model);
            return model.Textures.Select((t, i) => (names[model.Materials.Count + i], t.Srgb)).ToDictionary(p => p.Item1, p => p.Srgb);
        }

        Dictionary<string, bool> first = Names(colourFirst: true);
        Dictionary<string, bool> second = Names(colourFirst: false);

        Assert.Equal(new Dictionary<string, bool> { ["texture/image0"] = true, ["texture/image0@linear"] = false }.OrderBy(p => p.Key), first.OrderBy(p => p.Key));
        Assert.Equal(first.OrderBy(p => p.Key), second.OrderBy(p => p.Key));
    }

    [Fact]
    public void ALongNameIsNotCutInTheMiddleOfACharacter()
    {
        string name = new string('a', 239) + "\U0001F600" + "tail"; // the 240th character is half of a pair
        var texture = new TextureData(name, PixelFormat.R8G8B8A8Unorm, 1, 1, [new byte[4]], false, SamplerData.Default);
        var model = new ModelData { Name = "m", Meshes = [], Instances = [], Materials = [], Textures = [texture], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.Zero };

        string result = Assert.Single(ModelImporter.SubAssetNames(model));

        Assert.True(result.Length <= 240);
        _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(result); // a lone half of a pair would throw
        Assert.StartsWith("texture/aaa", result, StringComparison.Ordinal);
    }

    // ---- The list of UIDs ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void AModelFileThatTheIndexDoesNotListIsNotASubAssetWhoseUidIsAClash()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        File.Delete(project.Full("imported/index.xml")); // an index that is gone: every artifact is unlisted
        var database = new AssetDatabase(project.Files);

        Assert.Empty(database.Duplicates);
        Assert.Equal("res://models/crate.glb", database.PathOf(project.Sidecar("models/crate.glb").Uid));
    }

    [Fact]
    public void ACookedPackIsNotScannedForAUidItsListDoesNotHave()
    {
        string folder = Path.Combine(Path.GetTempPath(), "weft-cooked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string pack = Path.Combine(folder, "game.wpak");
            var info = new WtexInfo { Width = 1, Height = 1, MipCount = 1, Payload = WtexPayload.Rgba8, Flags = WtexTraits.Portable };
            var stray = new AssetUid(0xABCDEF);
            using (var writer = new PackWriter(pack))
            {
                var list = new XmlNode("Assets");
                list.SetAttribute("version", "1");
                writer.Add("imported/assets.xml", XmlBinary.Write(list));
                writer.Add("imported/index.xml", "<Imports version=\"6\"/>"u8);
                writer.Add("imported/stray/0.wtex", WtexFile.Write(info, [new byte[4]], new WtexWriteOptions { Uid = stray }));
                writer.Finish();
            }

            using var source = PackSource.Open(pack);
            var files = new VirtualFileSystem();
            files.Mount("res://", source);
            var database = new AssetDatabase(files);

            Assert.Null(database.PathOf(stray)); // a cooked list is believed: the files are not read to look for what it does not have
            Assert.Empty(database.Duplicates);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- Packing -------------------------------------------------------------------------------------------------------------------

    private static PackRequest Cooked(Project project, string output) => new() { Folder = project.Root, Output = output, Cooked = true };

    [Fact]
    public void ACookedPackIsRefusedWhenAFileOfTheImportIsMissingAndLeavesOutWhatTheIndexDoesNotName()
    {
        using var project = new Project();
        project.Write("models/crate.glb", Crate());
        project.Import();
        project.Write("imported/models/crate.glb/9.wtex", "an orphan");
        string output = Path.Combine(Path.GetTempPath(), "weft-pack-" + Guid.NewGuid().ToString("N"), "game.wpak");
        try
        {
            PackReport report = GamePacker.Pack(Cooked(project, output));
            using (var pack = PackSource.Open(report.Parts[0]))
            {
                var files = new VirtualFileSystem();
                files.Mount("res://", pack);
                List<string> paths = [.. files.EnumerateFiles("res://", recursive: true).Select(p => p["res://".Length..])];
                Assert.Contains("imported/models/crate.glb/0.wtex", paths);
                Assert.DoesNotContain("imported/models/crate.glb/9.wtex", paths);
            }

            File.Delete(project.Full(TextureFiles[1]));
            string message = Assert.Throws<ContentException>(() => GamePacker.Pack(Cooked(project, output + "2"))).Message;
            Assert.Contains("imported/models/crate.glb/1.wtex", message, StringComparison.Ordinal);
            Assert.Contains("Import it again", message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(output)!, recursive: true);
        }
    }

    // ---- Loading hostile geometry ----------------------------------------------------------------------------------------------

    [Fact]
    public void GeometryThatDecodesToFarMoreThanItStoresIsRefused()
    {
        const int vertices = 90_000; // 4.3 MB of one vertex over and over: the codec stores it in about 7 KB
        var mesh = new MeshData("flat", new Vertex[vertices], [], -1, Vector3.Zero, Vector3.One);
        var model = new ModelData { Name = "m", Meshes = [mesh], Instances = [new MeshInstance(0, Matrix4x4.Identity)], Materials = [], Textures = [], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One };

        ArgumentException refused = Assert.Throws<ArgumentException>(() => WmdlFile.Write(model));
        Assert.Contains("more than 32 times", refused.Message, StringComparison.Ordinal);

        // The same file made by hand, with every checksum right: the reader refuses it before it decodes anything.
        byte[] small = WmdlFile.Write(new ModelData { Name = "m", Meshes = [new MeshData("f", new Vertex[3], [], -1, Vector3.Zero, Vector3.One)], Instances = [new MeshInstance(0, Matrix4x4.Identity)], Materials = [], Textures = [], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One });
        BinaryAsset asset = BinaryAsset.Read(small, "x");
        byte[] meta = asset.Meta.ToArray();
        int vertexCount = 4 + 5 + 24 + 4 + 4 + 4 + 4 + 1 + 4 + 24; // flags, name, bounds, three counts, the mesh's name (one letter) and material and bounds
        BitConverter.GetBytes((uint)vertices).CopyTo(meta, vertexCount);
        var writer = new BinaryAssetWriter(WmdlFile.Magic, WmdlFile.FormatVersion);
        writer.AddMeta(meta);
        writer.AddBlock(WmdlFile.VertexKind(0), new byte[vertices * 56], BlockCodec.MeshoptVertex, WmdlFile.GeometryAlignmentLog2, 56);
        writer.AddBlock(WmdlFile.IndexKind(0), Array.Empty<byte>(), BlockCodec.None, WmdlFile.GeometryAlignmentLog2);

        ContentException e = Assert.Throws<ContentException>(() => WmdlFile.Read(writer.ToArray(), "hostile.wmdl"));

        Assert.Contains("more than 32 times its size", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARepetitiveMeshUnderTheFloorIsStillAFile()
    {
        var mesh = new MeshData("flat", new Vertex[5000], [], -1, Vector3.Zero, Vector3.One); // 240 KB: repetitive, and small
        var model = new ModelData { Name = "m", Meshes = [mesh], Instances = [new MeshInstance(0, Matrix4x4.Identity)], Materials = [], Textures = [], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One };

        Assert.Equal(5000, WmdlFile.Read(WmdlFile.Write(model)).ToModelData([]).Meshes[0].Vertices.Length);
    }
}
