using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Editor.Assets;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Editor.Tests;

/// <summary>
/// An importer whose import fails with a message, whatever it is given. <paramref name="before"/> runs first, on the worker, and is where a test does what a real importer does before it fails (it writes its
/// UID and hashes into the sidecar): the test says explicitly whether that happened, instead of it depending on how fast a platform is.
/// </summary>
internal sealed class FailingImporter(IAssetImporter like, string message, Action? before = null) : IAssetImporter
{
    public string Name => like.Name;

    public IReadOnlyList<string> Extensions => like.Extensions;

    public string Fingerprint => like.Fingerprint;

    public ImportResult? Import(ImportContext context)
    {
        before?.Invoke();
        throw new ContentException(message);
    }
}

/// <summary>
/// The import settings of one asset without a window: what the description table and the real reader say about a value, that an edit changes only the text it should, that the file is made and never written over a
/// change someone else made, and that the re-import runs on a worker holding the importer's gate. A real project, the real importers; the importers a test watches or breaks wrap them.
/// </summary>
[Collection("editor")]
public sealed class ImportSettingsModelTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(60);

    public ImportSettingsModelTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static string Game(ProjectRig rig) => Path.Combine(rig.Root, "game");

    private static string Physical(ProjectRig rig, string name) => Path.Combine(Game(rig), name);

    /// <summary>A project with <c>shade.png</c> imported once.</summary>
    private static ProjectRig PngRig(string? sidecar = null)
    {
        var rig = new ProjectRig();
        File.WriteAllBytes(Physical(rig, "shade.png"), TestAssets.Png(40));
        ImportedProject.Mark(rig.Project);
        if (sidecar is not null)
        {
            // After the first import, which adds the UID and the hash to a sidecar: the file the test reads is the one it wrote.
            File.WriteAllBytes(Physical(rig, "shade.png.wimp"), new UTF8Encoding(false).GetBytes(sidecar));
        }

        return rig;
    }

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    /// <summary>
    /// Waits for the re-import that was started, and lets the project take its outcome (what the main loop does a frame later). The importer's gate is held meanwhile, so the project's hot reloader (which imports
    /// with the engine's own importers, not the ones a test puts, and only once a change has been quiet for its debounce time) does not run: whether it did would depend on how long the worker took, and
    /// so on the platform. What the importer writes is what a test says it writes (<see cref="FailingImporter"/>'s hook, a file written by hand).
    /// </summary>
    private static void Finish(EditorProject project)
    {
        Assert.True(project.Job is not null, "no import was started");
        Assert.True(project.Job!.Wait(s_wait));
        Assert.True(project.ImportGate.TryEnter());
        try
        {
            project.Update(0f);
        }
        finally
        {
            project.ImportGate.Exit();
        }

        Assert.Null(project.Job);
    }

    /// <summary>What an importer does to a sidecar it has read (a UID, the hash of the source): the text with both added to the root.</summary>
    private static string Stamped(string sidecar, string uid) =>
        sidecar.Replace("<Import", $"<Import uid=\"{uid}\" sourceHash=\"{new string('d', 64)}\"", StringComparison.Ordinal);

    private static string Sidecar(ProjectRig rig) => File.ReadAllText(Physical(rig, "shade.png.wimp"));

    [Fact]
    public void AnEditChangesOnlyTheAttributeAndKeepsEveryOtherByteOfTheFile()
    {
        string uid = AssetUid.New().ToString();
        string original = Lines(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<!-- written by hand: keep it -->",
            $"<Import uid=\"{uid}\" alphaCutoff='0.75'>",
            "  <!-- elements this engine does not use yet stay too -->",
            "  <Clip name=\"walk\" loop=\"true\"/>",
            "  <Lod screenSize=\"0.5\" reduction=\"0.5\"/>",
            "</Import>");
        using ProjectRig rig = PngRig(original);
        var gate = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        var watched = new WatchedImporter(new ImageImporter(), () =>
        {
            entered.Set();
            Assert.True(gate.Wait(s_wait));
        });
        rig.Project.Importers = [watched];

        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("srgb", "false"));
        Assert.True(model.Set("alphaCutoff", "0.25"));
        string expected = original.Replace("alphaCutoff='0.75'>", "alphaCutoff='0.25' srgb=\"false\">", StringComparison.Ordinal);
        Assert.Equal(expected, model.Candidate());

        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success, outcome.Problem);
        Assert.True(outcome.Written && outcome.Started);
        Assert.True(entered.Wait(s_wait, TestContext.Current.CancellationToken));
        // The worker is inside the importer and has written nothing yet: the file is the edit and nothing but the edit, to the byte (the line endings, the comments, the quotes, the UID, the elements).
        Assert.Equal(expected, File.ReadAllText(Physical(rig, "shade.png.wimp")));
        Assert.Equal(new UTF8Encoding(false).GetBytes(expected), File.ReadAllBytes(Physical(rig, "shade.png.wimp")));
        gate.Set();
        Finish(rig.Project);
        string after = Sidecar(rig);
        Assert.Contains("<!-- written by hand: keep it -->", after, StringComparison.Ordinal);
        Assert.Contains("<Clip name=\"walk\" loop=\"true\"/>", after, StringComparison.Ordinal);
        Assert.Contains(uid, after, StringComparison.Ordinal);
        Assert.Contains("srgb=\"false\"", after, StringComparison.Ordinal);
    }

    [Fact]
    public void ADefaultIsNeverWrittenAndAnExplicitOneIsLeftAlone()
    {
        using ProjectRig rig = PngRig("<Import srgb=\"true\" alphaCutoff=\"0.7\"/>\n");
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Field("srgb")!.WasInFile);
        Assert.False(model.Dirty);
        Assert.Equal("<Import srgb=\"true\" alphaCutoff=\"0.7\"/>\n", model.Candidate());   // untouched: not even a default that is there is taken out

        Assert.True(model.Set("mips", "true"));                                               // the default, and not in the file: nothing to write
        Assert.False(model.Dirty);
        Assert.True(model.Set("alphaCutoff", "0.5"));                                         // back to the default: the attribute goes
        Assert.True(model.Dirty);
        Assert.Equal("<Import srgb=\"true\"/>\n", model.Candidate());
        Assert.True(model.Set("normalMap", "true"));
        Assert.True(model.Reset("normalMap"));
        Assert.Equal("<Import srgb=\"true\"/>\n", model.Candidate());
    }

    [Fact]
    public void ChangesThatAreNotAppliedAreKeptWhileAnotherAssetIsShown()
    {
        ProjectRig rig = PngRig();
        var panel = new Weft.Editor.Panels.AssetInspectorPanel();
        ImportSettingsModel shade = panel.SettingsOf(rig.Project, "res://shade.png");
        Assert.Same(shade, panel.SettingsOf(rig.Project, "res://shade.png"));
        Assert.True(shade.Set("alphaCutoff", "0.25"));

        ImportSettingsModel crate = panel.SettingsOf(rig.Project, "res://crate.glb");
        Assert.False(crate.Dirty);
        Assert.Equal("0.25", panel.SettingsOf(rig.Project, "res://shade.png").Field("alphaCutoff")!.Text);

        shade.Revert();                                                                           // nothing to keep: the file is read again
        _ = panel.SettingsOf(rig.Project, "res://crate.glb");
        Assert.NotSame(shade, panel.SettingsOf(rig.Project, "res://shade.png"));

        Assert.True(panel.SettingsOf(rig.Project, "res://shade.png").Set("alphaCutoff", "0.25"));
        rig.Dispose();
        using ProjectRig other = PngRig();
        Assert.False(panel.SettingsOf(other.Project, "res://shade.png").Dirty);                   // a project that was closed leaves nothing for the next one
    }

    [Fact]
    public void InvalidValuesAreRefusedWithTheExactProblemAndNothingIsWritten()
    {
        using ProjectRig rig = PngRig();
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("lodBias", "12"));
        Assert.Equal("lodBias is 12: it has to be a whole number from -8 to 8.", model.Field("lodBias")!.Problem);
        Assert.False(model.IsValid);
        ApplyOutcome outcome = model.Apply();
        Assert.False(outcome.Success);
        Assert.False(outcome.Written);
        Assert.Equal("lodBias is 12: it has to be a whole number from -8 to 8.", outcome.Problem);
        Assert.Equal(outcome.Problem, model.ApplyProblem);

        Assert.True(model.Set("lodBias", "2"));
        Assert.Null(model.Field("lodBias")!.Problem);
        Assert.True(model.Set("group", "sky"));
        Assert.Equal("group is 'sky': it has to be one of world, character, ui, effects, lightmap.", model.Field("group")!.Problem);
        Assert.True(model.Set("alphaCutoff", "1.5"));
        Assert.Equal("alphaCutoff is 1.5: it has to be a number from 0 to 1.", model.Field("alphaCutoff")!.Problem);
        Assert.False(model.Set("noSuchSetting", "1"));
        Assert.False(File.Exists(Physical(rig, "shade.png.wimp")) && Sidecar(rig).Contains("lodBias", StringComparison.Ordinal));
        Assert.False(rig.Project.ImportBusy);
    }

    [Fact]
    public void TheMaxSizeIsASettingOfImagesAndModelsAndIsRefusedWhenItIsNotASize()
    {
        using ProjectRig rig = PngRig();
        var image = new ImportSettingsModel(rig.Project, "res://shade.png");
        ImportField field = image.Field("maxSize")!;
        Assert.Equal("none", field.Def.CanonicalDefault);
        Assert.Equal(["none", "32", "64", "128", "256", "512", "1024", "2048", "4096", "8192", "16384"], field.Def.Choices);

        Assert.True(image.Set("maxSize", "none"));                  // the default: nothing to write
        Assert.False(image.Dirty);
        Assert.True(image.Set("maxSize", "2048"));
        Assert.Contains("maxSize=\"2048\"", image.Candidate(), StringComparison.Ordinal);
        Assert.True(image.Set("maxSize", "3000"));
        Assert.Equal("maxSize is '3000': it has to be one of none, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384.", image.Field("maxSize")!.Problem);
        Assert.False(image.IsValid);

        File.WriteAllBytes(Physical(rig, "crate.glb"), TestAssets.Glb());
        var model = new ImportSettingsModel(rig.Project, "res://crate.glb");
        Assert.Equal("model", model.ImporterName);
        Assert.Equal(["maxSize", "optimize", "rdo", "skeleton"], model.Fields.Select(f => f.Def.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ApplyingTheMaxSizeImportsTheTextureAtTheSmallerSize()
    {
        using var rig = new ProjectRig();
        File.WriteAllBytes(Physical(rig, "wall.png"), Weft.Content.Png.Encode(256, 128, new byte[256 * 128 * 4]));
        ImportedProject.Mark(rig.Project);
        Assert.Equal(256, Weft.Content.Textures.WtexFile.Read(File.ReadAllBytes(Physical(rig, "imported/wall.png.wtex")), "wall").Info.Width);

        var model = new ImportSettingsModel(rig.Project, "res://wall.png");
        Assert.True(model.Set("maxSize", "64"));
        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success, outcome.Problem);
        Finish(rig.Project);

        Weft.Content.Textures.WtexInfo info = Weft.Content.Textures.WtexFile.Read(File.ReadAllBytes(Physical(rig, "imported/wall.png.wtex")), "wall").Info;
        Assert.Equal((64, 32), (info.Width, info.Height));
        Assert.Contains("maxSize=\"64\"", File.ReadAllText(Physical(rig, "wall.png.wimp")), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRdoIsABooleanSettingOfImagesAndModelsThatIsOffAndWrittenOnlyWhenItIsOn()
    {
        using ProjectRig rig = PngRig();
        var image = new ImportSettingsModel(rig.Project, "res://shade.png");
        ImportField field = image.Field("rdo")!;
        Assert.Equal("false", field.Def.CanonicalDefault);
        Assert.Equal("false", field.Text);

        Assert.True(image.Set("rdo", "false"));                     // the default: nothing to write
        Assert.False(image.Dirty);
        Assert.True(image.Set("rdo", "true"));
        Assert.Contains("rdo=\"true\"", image.Candidate(), StringComparison.Ordinal);
        Assert.True(image.IsValid);
        Assert.True(image.Set("rdo", "maybe"));
        Assert.False(image.IsValid);

        File.WriteAllBytes(Physical(rig, "crate.glb"), TestAssets.Glb());
        Assert.Contains("rdo", new ImportSettingsModel(rig.Project, "res://crate.glb").Fields.Select(f => f.Def.Name));
    }

    [Fact]
    public void ApplyingTheRdoWritesTheSidecarAndImportsTheTextureAgain()
    {
        using var rig = new ProjectRig();
        byte[] noise = new byte[96 * 96 * 4]; // a structured picture with some noise: RDO changes what it makes of it
        var random = new Random(5);
        for (int i = 0; i < noise.Length; i += 4)
        {
            int pixel = i / 4;
            noise[i] = (byte)((pixel % 96 >> 2) * 3 + random.Next(32));
            noise[i + 1] = (byte)((pixel / 96 >> 2) * 2 + random.Next(64));
            noise[i + 2] = (byte)(((pixel % 96) ^ (pixel / 96)) + random.Next(32));
            noise[i + 3] = 255;
        }

        File.WriteAllBytes(Physical(rig, "wall.png"), Weft.Content.Png.Encode(96, 96, noise));
        ImportedProject.Mark(rig.Project);
        byte[] before = File.ReadAllBytes(Physical(rig, "imported/wall.png.wtex"));

        var model = new ImportSettingsModel(rig.Project, "res://wall.png");
        Assert.True(model.Set("rdo", "true"));
        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success, outcome.Problem);
        Finish(rig.Project);

        Assert.Contains("rdo=\"true\"", File.ReadAllText(Physical(rig, "wall.png.wimp")), StringComparison.Ordinal);
        Assert.NotEqual(before, File.ReadAllBytes(Physical(rig, "imported/wall.png.wtex")));
        Assert.Equal("true", new ImportSettingsModel(rig.Project, "res://wall.png").Field("rdo")!.Text);
    }

    [Fact]
    public void AMaskCannotBeANormalMap()
    {
        using ProjectRig rig = PngRig();
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("normalMap", "true"));
        Assert.Empty(model.Problems);
        Assert.True(model.Set("channels", "r"));
        Assert.Contains("normal map (normalMap) and a mask of one channel", Assert.Single(model.Problems), StringComparison.Ordinal);
        Assert.False(model.Apply().Success);
        Assert.True(model.Set("normalMap", "false"));
        Assert.Empty(model.Problems);
    }

    [Fact]
    public void SoundRulesBetweenSettingsAreChecked()
    {
        using var rig = new ProjectRig();
        File.WriteAllBytes(Physical(rig, "boom.wav"), [0]);
        var model = new ImportSettingsModel(rig.Project, "res://boom.wav");
        Assert.Equal("sound", model.ImporterName);
        Assert.Equal(["preload", "stream", "loopStart", "loopEnd"], model.Fields.Select(f => f.Def.Name).ToArray());
        Assert.True(model.Set("preload", "pcm"));
        Assert.True(model.Set("stream", "true"));
        Assert.Contains("pcm and stream cannot go together", Assert.Single(model.Problems), StringComparison.Ordinal);
        Assert.Contains("pcm and stream", model.CannotApply, StringComparison.Ordinal);
        Assert.True(model.Set("stream", "false"));
        Assert.Empty(model.Problems);

        Assert.True(model.Set("loopStart", "500"));
        Assert.True(model.Set("loopEnd", "400"));
        Assert.Contains("loop end has to be after the loop start", Assert.Single(model.Problems), StringComparison.Ordinal);
        Assert.True(model.Set("loopEnd", "900"));
        Assert.Empty(model.Problems);
        Assert.Equal("<Import preload=\"pcm\" loopStart=\"500\" loopEnd=\"900\"/>\n", model.Candidate());
        Assert.True(model.Set("loopStart", ""));          // not set again
        Assert.Equal("<Import preload=\"pcm\" loopEnd=\"900\"/>\n", model.Candidate());
    }

    [Fact]
    public void AFileThatChangedSinceItWasReadIsNeverWrittenOver()
    {
        using ProjectRig rig = PngRig("<Import mips=\"false\"/>\n");
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("srgb", "false"));

        string theirs = "<Import mips=\"false\" normalMap=\"true\"/>\n";   // someone else's edit, in another program
        File.WriteAllText(Physical(rig, "shade.png.wimp"), theirs);
        ApplyOutcome outcome = model.Apply();
        Assert.False(outcome.Success);
        Assert.False(outcome.Written || outcome.Started);
        Assert.Contains("changed on disk", outcome.Problem, StringComparison.Ordinal);
        Assert.True(model.ChangedOnDisk);
        Assert.Equal(theirs, Sidecar(rig));
        Assert.Null(rig.Project.Job);

        model.Revert();
        Assert.False(model.ChangedOnDisk);
        Assert.False(model.Dirty);
        Assert.Equal("true", model.Field("normalMap")!.Text);   // their edit is what the form shows now
        Assert.True(model.Set("srgb", "false"));
        ApplyOutcome retry = model.Apply();
        Assert.True(retry.Success, retry.Problem);
        Finish(rig.Project);
        string after = Sidecar(rig);
        Assert.Contains("normalMap=\"true\"", after, StringComparison.Ordinal);   // theirs is kept, ours is added
        Assert.Contains("srgb=\"false\"", after, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatTheImporterWritesIsTakenInAndNeverReadAsSomeoneElsesEdit()
    {
        using ProjectRig rig = PngRig("<Import mips=\"false\"/>\n");
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("srgb", "false"));
        // The importer minted a UID and a hash while the person was editing.
        File.WriteAllText(Physical(rig, "shade.png.wimp"), "<Import mips=\"false\" version=\"2\" sourceHash=\"" + new string('a', 64) + "\"/>\n");
        rig.Project.NotifyAssetsChanged();
        model.Update();
        Assert.False(model.ChangedOnDisk);
        Assert.True(model.Dirty);                 // the edit stands
        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success, outcome.Problem);
        Finish(rig.Project);
        Assert.Contains("srgb=\"false\"", Sidecar(rig), StringComparison.Ordinal);
        Assert.Contains("mips=\"false\"", Sidecar(rig), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssetWithoutASidecarHasNothingWrongWithItAndCanBeReimported()
    {
        using ProjectRig rig = PngRig();
        File.Delete(Physical(rig, "shade.png.wimp"));
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");

        Assert.False(model.SidecarExists);
        Assert.Empty(model.Problems);
        Assert.True(model.IsValid);
        Assert.Null(model.CannotApply);

        // A change taken back leaves nothing to write again, which is as valid as before.
        Assert.True(model.Set("srgb", "false"));
        Assert.True(model.Reset("srgb"));
        Assert.False(model.Dirty);
        Assert.Empty(model.Problems);

        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success && outcome.Started && !outcome.Written, outcome.Problem);
        Finish(rig.Project);
        Assert.Equal(ImportPhase.Done, model.Phase);
    }

    [Fact]
    public void ASidecarThatIsMissingIsMadeByTheFirstApply()
    {
        using ProjectRig rig = PngRig();
        File.Delete(Physical(rig, "shade.png.wimp"));
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.False(model.SidecarExists);
        Assert.False(model.Dirty);
        Assert.True(model.Set("normalMap", "true"));
        Assert.Equal("<Import normalMap=\"true\"/>\n", model.Candidate());

        var gate = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        rig.Project.Importers = [new WatchedImporter(new ImageImporter(), () =>
        {
            entered.Set();
            Assert.True(gate.Wait(s_wait));
        })];
        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success && outcome.Written, outcome.Problem);
        Assert.True(entered.Wait(s_wait, TestContext.Current.CancellationToken));
        Assert.Equal("<Import normalMap=\"true\"/>\n", File.ReadAllText(Physical(rig, "shade.png.wimp")));
        gate.Set();
        Finish(rig.Project);
        Assert.NotEqual(AssetUid.None, ImportSidecar.ReadUid(Sidecar(rig)));   // the importer gave it its UID
        Assert.Contains("normalMap=\"true\"", Sidecar(rig), StringComparison.Ordinal);
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(rig.Project.Session.Files!, rig.Project.Importers).StatusOf("shade.png"));
    }

    [Fact]
    public void TheReimportRunsOffTheMainThreadHoldingTheGateAndOnlyForThisAsset()
    {
        using ProjectRig rig = PngRig();
        File.WriteAllBytes(Physical(rig, "other.png"), TestAssets.Png(90));
        ImportedProject.Mark(rig.Project);
        string otherArtifact = Physical(rig, "imported/other.png.wtex");
        DateTime otherBefore = File.GetLastWriteTimeUtc(otherArtifact);
        string otherKey = AssetImporter.LoadIndex(rig.Project.Session.Files!).Single(e => e.Source == "other.png").Key;

        var gate = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        var watched = new WatchedImporter(new ImageImporter(), () =>
        {
            entered.Set();
            Assert.True(gate.Wait(s_wait));
        });
        rig.Project.Importers = [watched];
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("mips", "false"));
        int main = Environment.CurrentManagedThreadId;

        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Started, outcome.Problem);
        Assert.True(entered.Wait(s_wait, TestContext.Current.CancellationToken));
        Assert.True(rig.Project.ImportGate.IsHeld);            // the worker holds the importer
        Assert.True(model.IsImporting);
        Assert.Equal(ImportPhase.Importing, model.Phase);
        Assert.Contains("Importing shade.png", model.ResultMessage, StringComparison.Ordinal);
        Assert.Equal("An import is running: try again when it has ended.", model.CannotApply);
        Assert.False(model.Apply().Success);                    // a second one is refused, not queued behind the first
        Assert.False(rig.Project.TryStartReimport("res://other.png", out string? problem));
        Assert.Contains("import is running", problem, StringComparison.Ordinal);

        gate.Set();
        Finish(rig.Project);
        Assert.False(rig.Project.ImportGate.IsHeld);
        Assert.DoesNotContain(main, watched.Threads);           // not the thread that drew the form
        Assert.Single(watched.Threads);                         // one asset, once
        Assert.Equal(ImportPhase.Done, model.Phase);
        Assert.Equal("Imported shade.png again.", model.ResultMessage);
        Assert.Equal(otherKey, AssetImporter.LoadIndex(rig.Project.Session.Files!).Single(e => e.Source == "other.png").Key);
        Assert.Equal(otherBefore, File.GetLastWriteTimeUtc(otherArtifact));
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(rig.Project.Session.Files!, [new ImageImporter()]).StatusOf("shade.png"));
    }

    [Fact]
    public void AFailingImportSaysTheImportersMessageAndKeepsTheOldArtifact()
    {
        using ProjectRig rig = PngRig();
        string artifact = Physical(rig, "imported/shade.png.wtex");
        byte[] before = File.ReadAllBytes(artifact);
        rig.Project.Importers = [new FailingImporter(new ImageImporter(), "the encoder ran out of patience")];
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("compression", "none"));
        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success, outcome.Problem);   // it was started: the failure comes from the worker
        Finish(rig.Project);

        Assert.Equal(ImportPhase.Failed, model.Phase);
        Assert.Equal("shade.png could not be imported: the encoder ran out of patience", model.ResultMessage);
        Assert.Equal(before, File.ReadAllBytes(artifact));      // the artifact the asset had
        Assert.False(rig.Project.ImportGate.IsHeld);
        Assert.False(rig.Project.LastReimport!.Success);
        Assert.Contains("compression=\"none\"", Sidecar(rig), StringComparison.Ordinal);   // the settings were saved: the person fixes them or reverts by hand
        Assert.Contains(model.InfoRows, r => r.Label == "Last import" && r.Value.Contains("failed", StringComparison.Ordinal));
    }

    // ---- The write is under the importer's gate; a failed import can be taken back --------------------------------------------------------

    [Fact]
    public void TheGateIsTakenBeforeAnythingIsWrittenAndGivenBackWhenWhatIsToBeWrittenIsRefused()
    {
        using ProjectRig rig = PngRig("<Import mips=\"false\"/>\n");
        EditorProject project = rig.Project;
        bool heldWhileWriting = false;

        Assert.False(project.TryStartReimport("res://shade.png", out string? problem, () =>
        {
            heldWhileWriting = project.ImportGate.IsHeld;
            return "not today";
        }));
        Assert.True(heldWhileWriting);                                  // the writer runs with the gate: no importer can be at the file
        Assert.Equal("not today", problem);
        Assert.False(project.ImportGate.IsHeld);                        // refused: given back, and no job
        Assert.Null(project.Job);

        Assert.True(project.ImportGate.TryEnter());                     // somebody else imports
        bool ran = false;
        Assert.False(project.TryStartReimport("res://shade.png", out _, () =>
        {
            ran = true;
            return null;
        }));
        Assert.False(ran);                                              // the gate could not be had: nothing is written
        project.ImportGate.Exit();

        var model = new ImportSettingsModel(project, "res://shade.png");
        Assert.True(model.Set("srgb", "false"));
        Assert.True(project.ImportGate.TryEnter());                     // an importer (the hot reloader, a drop's job, a deletion) holds the gate
        ApplyOutcome refused = model.Apply();
        Assert.False(refused.Written || refused.Started);
        Assert.Equal("<Import mips=\"false\"/>\n", Sidecar(rig));       // so Apply wrote nothing
        project.ImportGate.Exit();
        Assert.True(model.Apply().Success);
        Finish(project);
        Assert.Contains("srgb=\"false\"", Sidecar(rig), StringComparison.Ordinal);
    }

    [Fact]
    public void AWriterThatComesBetweenTheCheckAndTheReplaceIsNeverOverwritten()
    {
        using ProjectRig rig = PngRig("<Import mips=\"false\"/>\n");
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("srgb", "false"));

        // Another program changes a setting at the last moment.
        string theirs = "<Import mips=\"false\" normalMap=\"true\"/>\n";
        model.BeforeReplaceHook = () => File.WriteAllText(Physical(rig, "shade.png.wimp"), theirs);
        ApplyOutcome lost = model.Apply();
        Assert.False(lost.Written || lost.Started);
        Assert.Contains("changed on disk", lost.Problem, StringComparison.Ordinal);
        Assert.Equal(theirs, Sidecar(rig));                             // theirs, not ours
        Assert.True(model.ChangedOnDisk);
        Assert.Null(rig.Project.Job);
        Assert.False(rig.Project.ImportGate.IsHeld);

        // The importer (or anything that only adds what it writes) at the last moment: not a settings change, but the text the edit was made to is stale, so nothing is written and Apply goes again.
        model.Revert();
        Assert.True(model.Set("srgb", "false"));
        string stamped = "<Import mips=\"false\" normalMap=\"true\" sourceHash=\"" + new string('b', 64) + "\"/>\n";
        model.BeforeReplaceHook = () => File.WriteAllText(Physical(rig, "shade.png.wimp"), stamped);
        ApplyOutcome again = model.Apply();
        Assert.False(again.Written || again.Started);
        Assert.Contains("while it was being saved", again.Problem, StringComparison.Ordinal);
        Assert.Equal(stamped, Sidecar(rig));
        Assert.False(model.ChangedOnDisk);
        Assert.True(model.Dirty);                                       // the edit stands

        model.BeforeReplaceHook = null;
        ApplyOutcome retry = model.Apply();
        Assert.True(retry.Success && retry.Written, retry.Problem);
        Finish(rig.Project);
        string after = Sidecar(rig);
        Assert.Contains("srgb=\"false\"", after, StringComparison.Ordinal);
        Assert.Contains("normalMap=\"true\"", after, StringComparison.Ordinal);
        Assert.Contains("sourceHash=", after, StringComparison.Ordinal);   // what was written meanwhile is in the file that was written
    }

    [Fact]
    public void WhenTheImportFailsTheEarlierSettingsCanBePutBackExactlyAndOnlyWhileTheFileIsWhatApplyWrote()
    {
        const string Original = "<!-- mine -->\n<Import mips=\"false\"/>\n";
        using ProjectRig rig = PngRig(Original);
        rig.Project.Importers = [new FailingImporter(new ImageImporter(), "no luck")];
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.False(model.CanRestore);                                 // nothing was applied
        Assert.True(model.Set("compression", "none"));
        Assert.True(model.Apply().Success);
        Assert.False(model.CanRestore);                                 // the import is running
        Finish(rig.Project);

        Assert.Equal(ImportPhase.Failed, model.Phase);
        Assert.NotEqual(Original, Sidecar(rig));                        // the settings stay written
        Assert.True(model.CanRestore);
        Assert.Null(model.Restore());
        Assert.Equal(Original, Sidecar(rig));                           // the text from before, byte for byte
        Assert.False(model.Dirty);
        Assert.False(model.CanRestore);
        Assert.False(rig.Project.ImportGate.IsHeld);
        Assert.Equal("uastc", model.Field("compression")!.Text);

        // The file is someone else's by now: nothing is put back.
        Assert.True(model.Set("compression", "none"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);
        string theirs = Sidecar(rig).Replace("mips=\"false\"", "mips=\"true\"", StringComparison.Ordinal);
        File.WriteAllText(Physical(rig, "shade.png.wimp"), theirs);
        Assert.True(model.CanRestore);
        Assert.Contains("changed since", model.Restore(), StringComparison.Ordinal);
        Assert.Equal(theirs, Sidecar(rig));

        // What the importer wrote since stays when the settings are put back.
        model.Revert();
        Assert.False(model.CanRestore);                                 // Revert gives up the chance
        File.WriteAllText(Physical(rig, "shade.png.wimp"), Original);
        model.Revert();
        Assert.True(model.Set("compression", "none"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);
        string stamped = Sidecar(rig).Replace("<Import", "<Import sourceHash=\"" + new string('c', 64) + "\"", StringComparison.Ordinal);
        File.WriteAllText(Physical(rig, "shade.png.wimp"), stamped);
        Assert.Null(model.Restore());
        string restored = Sidecar(rig);
        Assert.DoesNotContain("compression", restored, StringComparison.Ordinal);
        Assert.Contains("sourceHash=", restored, StringComparison.Ordinal);
        Assert.Contains("mips=\"false\"", restored, StringComparison.Ordinal);
        Assert.Contains("<!-- mine -->", restored, StringComparison.Ordinal);
    }

    [Fact]
    public void WhenTheImportStampedItsOwnDataBeforeFailingOnlyTheAttributesThatApplyChangedArePutBack()
    {
        const string Original = "<!-- mine -->\n<Import mips=\"false\"/>\n";
        string uid = AssetUid.New().ToString();
        using ProjectRig rig = PngRig(Original);
        string sidecar = Physical(rig, "shade.png.wimp");
        rig.Project.Importers = [new FailingImporter(new ImageImporter(), "no luck", () =>
        {
            // The importer got as far as giving the asset its UID and the hash of its source, as a real one does before the step that fails.
            File.WriteAllBytes(sidecar, new UTF8Encoding(false).GetBytes(Stamped(File.ReadAllText(sidecar), uid)));
        })];
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("compression", "none"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);

        Assert.Equal(ImportPhase.Failed, model.Phase);
        Assert.Contains("compression=\"none\"", Sidecar(rig), StringComparison.Ordinal);
        Assert.True(model.CanRestore);
        Assert.Null(model.Restore());
        string restored = Sidecar(rig);
        Assert.DoesNotContain("compression", restored, StringComparison.Ordinal);   // what Apply changed is back
        Assert.Contains(uid, restored, StringComparison.Ordinal);                    // what the importer wrote stays
        Assert.Contains("sourceHash=", restored, StringComparison.Ordinal);
        Assert.Contains("mips=\"false\"", restored, StringComparison.Ordinal);
        Assert.Contains("<!-- mine -->", restored, StringComparison.Ordinal);
        Assert.Equal(Stamped(Original, uid), restored);                              // and nothing else of the file moved
        Assert.False(model.CanRestore);
        Assert.False(rig.Project.ImportGate.IsHeld);
    }

    [Fact]
    public void AFileApplyMadeThatTheImporterStampedIsKeptWithTheImportersDataAndWithoutTheAttributesOfApply()
    {
        string uid = AssetUid.New().ToString();
        using ProjectRig rig = PngRig();
        string sidecar = Physical(rig, "shade.png.wimp");
        File.Delete(sidecar);
        rig.Project.Importers = [new FailingImporter(new ImageImporter(), "no luck", () =>
        {
            File.WriteAllBytes(sidecar, new UTF8Encoding(false).GetBytes(Stamped(File.ReadAllText(sidecar), uid)));
        })];
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.False(model.SidecarExists);
        Assert.True(model.Set("normalMap", "true"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);
        Assert.Contains("normalMap=\"true\"", Sidecar(rig), StringComparison.Ordinal);

        Assert.Null(model.Restore());
        Assert.True(File.Exists(sidecar));                                           // it holds the importer's data: never deleted
        string restored = Sidecar(rig);
        Assert.DoesNotContain("normalMap", restored, StringComparison.Ordinal);
        Assert.Contains(uid, restored, StringComparison.Ordinal);
        Assert.Contains("sourceHash=", restored, StringComparison.Ordinal);
        Assert.True(model.SidecarExists);
        Assert.False(model.CanRestore);
        Assert.False(rig.Project.ImportGate.IsHeld);
    }

    [Fact]
    public void ARestoreOfAFileThatApplyMadeDeletesItAndAWorkingImportLeavesNothingToRestore()
    {
        using ProjectRig rig = PngRig();
        File.Delete(Physical(rig, "shade.png.wimp"));
        rig.Project.Importers = [new FailingImporter(new ImageImporter(), "no luck")];
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("normalMap", "true"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);
        Assert.True(File.Exists(Physical(rig, "shade.png.wimp")));
        Assert.Null(model.Restore());
        Assert.False(File.Exists(Physical(rig, "shade.png.wimp")));     // there was none before
        Assert.False(model.SidecarExists);

        rig.Project.Importers = [new ImageImporter()];
        Assert.True(model.Set("normalMap", "true"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);
        Assert.Equal(ImportPhase.Done, model.Phase);
        Assert.False(model.CanRestore);                                 // it worked: the settings are the ones the artifact was made with
        Assert.NotNull(model.Restore());
    }

    [Fact]
    public void RevertThrowsTheEditsAwayAndReadsTheFileAgain()
    {
        using ProjectRig rig = PngRig("<Import normalMap=\"true\"/>\n");
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.True(model.Set("normalMap", "false"));
        Assert.True(model.Set("lodBias", "50"));
        Assert.True(model.Dirty);
        Assert.NotNull(model.Field("lodBias")!.Problem);
        model.Revert();
        Assert.False(model.Dirty);
        Assert.True(model.IsValid);
        Assert.Equal("true", model.Field("normalMap")!.Text);
        Assert.Equal("0", model.Field("lodBias")!.Text);
        Assert.Null(model.ApplyProblem);
        Assert.Equal("Re-import", model.ApplyLabel);
        Assert.True(model.Set("mips", "false"));
        Assert.Equal("Apply and re-import", model.ApplyLabel);
    }

    [Fact]
    public void ASidecarTheReaderRefusesLeavesTheFormReadOnlyWithTheText()
    {
        using ProjectRig rig = PngRig("<Import srgb=\"maybe\"/>\n");
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        Assert.NotNull(model.LoadProblem);
        Assert.Contains("srgb", model.LoadProblem, StringComparison.Ordinal);
        Assert.False(model.Set("srgb", "false"));
        Assert.Equal("<Import srgb=\"maybe\"/>\n", model.SidecarText);
        Assert.StartsWith("The import settings file cannot be edited here", model.CannotApply, StringComparison.Ordinal);
        Assert.False(model.Apply().Success);

        File.WriteAllText(Physical(rig, "shade.png.wimp"), "<Import srgb=\"false\"/>\n");   // fixed by hand
        model.Revert();
        Assert.Null(model.LoadProblem);
        Assert.Equal("false", model.Field("srgb")!.Text);

        File.WriteAllText(Physical(rig, "shade.png.wimp"), "<Import version=\"9\"/>\n");      // written by a newer engine
        model.Revert();
        Assert.Contains("newer engine", model.LoadProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileNoImporterTakesHasNoSettingsAndIsNotImportedFromHere()
    {
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        var model = new ImportSettingsModel(rig.Project, "res://notes.txt");
        Assert.False(model.HasImporter);
        Assert.Empty(model.Fields);
        Assert.Equal("No importer takes this file.", model.CannotApply);
        ApplyOutcome outcome = model.Apply();
        Assert.False(outcome.Success);
        Assert.Null(rig.Project.Job);
        Assert.Contains(model.InfoRows, r => r.Label == "Source" && r.Value.StartsWith("res://notes.txt (1 B)", StringComparison.Ordinal));
        Assert.Contains(model.InfoRows, r => r.Label == "Import" && r.Value.Contains("No importer takes this file", StringComparison.Ordinal));
    }

    [Fact]
    public void AShaderListsItsVariantsAndHasNoSettingsToEdit()
    {
        using var rig = new ProjectRig();
        rig.Write("game/lit.slang", "// a module\n");
        rig.Write("game/lit.slang.wimp", "<Import>\n  <Variant><Define name=\"SHADOWS\"/></Variant>\n  <Variant><Define name=\"FOG\" value=\"2\"/></Variant>\n</Import>\n");
        var model = new ImportSettingsModel(rig.Project, "res://lit.slang");
        Assert.Equal("shader", model.ImporterName);
        Assert.Empty(model.Fields);
        Assert.Equal(["2 shader variants"], model.Elements);
        Assert.Null(model.LoadProblem);
        Assert.Contains("<Variant>", model.SidecarText, StringComparison.Ordinal);
    }

    private static byte[] GlbWithMaterial()
    {
        const string Document = """
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],
             "materials":[{"name":"paint"}],
             "meshes":[{"primitives":[{"attributes":{"POSITION":0},"material":0}]}],
             "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]}],
             "bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36}],
             "buffers":[{"byteLength":36}]}
            """;
        byte[] chunk = Encoding.UTF8.GetBytes(Document.Replace("\r\n", "\n", StringComparison.Ordinal));
        chunk = [.. chunk, .. Enumerable.Repeat((byte)' ', (4 - chunk.Length % 4) % 4)];
        float[] positions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        byte[] bin = new byte[positions.Length * sizeof(float)];
        Buffer.BlockCopy(positions, 0, bin, 0, bin.Length);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x46546C67u);
        writer.Write(2u);
        writer.Write((uint)(12 + 8 + chunk.Length + 8 + bin.Length));
        writer.Write((uint)chunk.Length);
        writer.Write(0x4E4F534Au);
        writer.Write(chunk);
        writer.Write((uint)bin.Length);
        writer.Write(0x004E4942u);
        writer.Write(bin);
        writer.Flush();
        return stream.ToArray();
    }

    [Fact]
    public void TheInformationListsTheSourceTheArtifactTheUidAndTheSubAssetsWithTheirUids()
    {
        using var rig = new ProjectRig();
        File.WriteAllBytes(Physical(rig, "car.glb"), GlbWithMaterial());
        ImportedProject.Mark(rig.Project);
        _ = AssetBrowserModelTests.StatusOf(rig.Project.Browser, "res://car.glb");
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.Equal("model", model.ImporterName);
        Assert.Equal(["maxSize", "optimize", "rdo", "skeleton"], model.Fields.Select(f => f.Def.Name).Order(StringComparer.Ordinal).ToArray());

        IReadOnlyList<(string Label, string Value)> rows = model.InfoRows;
        string Row(string label) => rows.First(r => r.Label == label).Value;
        Assert.StartsWith("res://car.glb (", Row("Source"), StringComparison.Ordinal);
        Assert.Equal("imported, up to date", Row("Status"));
        Assert.StartsWith("model, ", Row("Importer"), StringComparison.Ordinal);
        Assert.Contains($"importer version {AssetImporter.ImporterVersion}", Row("Importer"), StringComparison.Ordinal);
        AssetUid uid = ImportSidecar.ReadUid(File.ReadAllText(Physical(rig, "car.glb.wimp")));
        Assert.False(uid.IsNone);
        Assert.Equal(uid.ToString(), Row("UID"));
        Assert.StartsWith("res://imported/car.glb.wmdl (", Row("Artifact"), StringComparison.Ordinal);
        Assert.Contains("car.glb.wimp", Row("Settings"), StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(Row("Import key")));

        ImportSubAsset listed = ImportSettings.Parse(File.ReadAllText(Physical(rig, "car.glb.wimp")), "x").SubAssets.Single();
        Assert.Equal("material/paint", listed.Name);
        string sub = rows.Single(r => r.Label == "Sub-asset").Value;
        Assert.StartsWith("material/paint: res://imported/car.glb/m0.wmat (", sub, StringComparison.Ordinal);
        Assert.Contains(listed.Uid.ToString(), sub, StringComparison.Ordinal);
        Assert.Contains(model.Info.SubAssets, s => s.Name == "material/paint" && s.Uid == listed.Uid && s.Path == "res://imported/car.glb/m0.wmat");
    }

    [Fact]
    public void TheStatusShownFollowsTheFileWithoutTheAssetsPanel()
    {
        using ProjectRig rig = PngRig();
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        string Status() => model.InfoRows.First(r => r.Label == "Status").Value;
        bool Shows(string status) => System.Threading.SpinWait.SpinUntil(() => Status() == status, TimeSpan.FromSeconds(60));   // it is drawn again and again
        Assert.True(Shows("imported, up to date"));

        File.WriteAllBytes(Physical(rig, "shade.png"), TestAssets.Png(200));
        rig.Project.NotifyAssetsChanged();
        model.Update();
        Assert.True(Shows("changed since it was imported"));
    }

    [Fact]
    public void AReimportOfTheBrowserGoesThroughTheSameWorker()
    {
        using ProjectRig rig = PngRig();
        AssetBrowserModel browser = rig.Project.Browser;
        _ = AssetBrowserModelTests.StatusOf(browser, "res://shade.png");
        File.WriteAllBytes(Physical(rig, "shade.png"), TestAssets.Png(200));
        rig.Project.NotifyAssetsChanged();
        Assert.Equal(AssetStatus.Stale, AssetBrowserModelTests.StatusOf(browser, "res://shade.png"));

        Assert.True(browser.Reimport("res://shade.png"));
        Assert.StartsWith("Importing shade.png", browser.Notice, StringComparison.Ordinal);
        Assert.True(rig.Project.Job is { ReimportPath: "res://shade.png" });
        Assert.False(browser.CanReimport("res://shade.png"));   // while it runs
        Finish(rig.Project);
        browser.Tick(1.0);
        Assert.Equal("Imported shade.png again.", browser.Notice);
        Assert.Equal(AssetStatus.UpToDate, AssetBrowserModelTests.StatusOf(browser, "res://shade.png"));
    }
}
