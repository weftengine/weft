using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Weft.Content;
using Weft.Editor.Editing;
using Weft.Editor.Exporting;
using Weft.Export;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The Export dialog's model: what it checks before an export, what it refuses, the options it builds, and the export it runs on a worker, all over a fake project and a fake exporter.</summary>
public sealed class ExportDialogModelTests
{
    private static readonly ExportTarget s_linux = new("linux", "x64");

    private static ExportCheck? Find(ExportDialogModel model, ExportCheckLevel level, string text) =>
        model.Checks.FirstOrDefault(c => c.Level == level && c.Text.Contains(text, StringComparison.OrdinalIgnoreCase));

    // ---- The options ----

    [Fact]
    public void TheOptionsAreWhatTheDialogSays()
    {
        using var rig = new ExportRig();
        var key = new ExportKey(TestKey.Environment(TestKey.Hex));
        using ExportDialogModel model = rig.Model(key);
        model.Cooked = false;
        model.Console = true;

        ExportOptions options = model.BuildOptions();

        Assert.Equal(Path.GetFullPath(rig.Game), options.GameFolder);
        Assert.Equal(Path.GetFullPath(rig.Out), options.OutputFolder);
        Assert.Equal(s_linux, options.Target);
        Assert.Equal(Path.GetFullPath(rig.Runtime), options.RuntimeDirectory);
        Assert.False(options.Cooked);
        Assert.False(options.Console);   // a console is a Windows thing
        Assert.NotNull(options.Key);
        model.Encrypt = false;
        Assert.Null(model.BuildOptions().Key);
    }

    [Fact]
    public void CookedIsOnByDefaultAndTheKeyIsUsedWhenThereIsOne()
    {
        using var rig = new ExportRig();
        using var withKey = new ExportDialogModel(rig.Host, new ExportKey(TestKey.Environment(TestKey.Hex)), EditorPreferences.InMemory(), null, []);
        using var without = new ExportDialogModel(rig.Host, new ExportKey(TestKey.Environment(null)), EditorPreferences.InMemory(), null, []);

        Assert.True(withKey.Cooked);
        Assert.True(withKey.Encrypt);
        Assert.False(without.Encrypt);
        without.Encrypt = true;   // wanted, but there is no key to do it with
        Assert.False(without.Encrypt);
    }

    // ---- The manifest ----

    [Fact]
    public void AMissingOrInvalidManifestRefusesTheExport()
    {
        using var rig = new ExportRig();
        File.Delete(Path.Combine(rig.Game, "game.wgam"));
        using ExportDialogModel model = rig.Model();

        Assert.NotNull(Find(model, ExportCheckLevel.Error, "has no game.wgam"));
        Assert.False(model.CanStart);
        Assert.False(model.Start(out string? problem));
        Assert.Contains("game.wgam", problem);

        rig.Write("game/game.wgam", "<Game name=\"\"");
        model.Refresh();
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "is wrong"));
        Assert.False(model.CanStart);
    }

    [Fact]
    public void TheEntryIconAndEngineAreChecked()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();
        Assert.True(model.CanStart, model.WhyNot);
        Assert.DoesNotContain(model.Checks, c => c.Level == ExportCheckLevel.Warning);
        Assert.NotNull(Find(model, ExportCheckLevel.Info, "not be encrypted"));   // a game without a key is ordinary: said, not warned about

        // The entry scene is gone.
        File.Delete(Path.Combine(rig.Game, "scenes", "main.wscn"));
        model.Refresh();
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "entry scene scenes/main.wscn does not exist"));
        rig.Write("game/scenes/main.wscn", "<Scene/>");

        // An icon that is not an image refuses the export (the platform step would fail on it); a small one only warns; a missing one warns.
        rig.Write("game/icon.png", "not an image");
        model.Refresh();
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "cannot be used"));
        rig.Write("game/icon.png", Png.Encode(64, 64, new byte[64 * 64 * 4]));
        model.Refresh();
        Assert.Null(Find(model, ExportCheckLevel.Error, "icon"));
        Assert.NotNull(Find(model, ExportCheckLevel.Warning, "64x64"));
        File.Delete(Path.Combine(rig.Game, "icon.png"));
        model.Refresh();
        Assert.NotNull(Find(model, ExportCheckLevel.Warning, "does not exist: the game has no icon"));
        Assert.True(model.CanStart, model.WhyNot);

        // An engine range the running engine is outside of.
        rig.Write("game/game.wgam", ExportRig.GameXml.Replace("version=\"1.2.3\"", "version=\"1.2.3\" engine=\"&gt;=99.0\""));
        model.Refresh();
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "99.0"));
    }

    [Fact]
    public void UnsavedChangesWarnAndSavingClearsTheWarning()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();
        rig.Host.SceneDirty = true;
        ExportCheck warning = Find(model, ExportCheckLevel.Warning, "not saved")!;
        Assert.Equal(ExportCheckAction.SaveScene, warning.Action);
        Assert.True(model.CanStart);   // a warning, not a refusal

        model.Act(ExportCheckAction.SaveScene);
        Assert.Equal(1, rig.Host.Saves);
        Assert.Null(Find(model, ExportCheckLevel.Warning, "not saved"));

        // A scene that has no file cannot be saved from here: the warning says where to.
        rig.Host.SceneDirty = true;
        rig.Host.ScenePath = null;
        Assert.Equal(ExportCheckAction.None, Find(model, ExportCheckLevel.Warning, "no file yet")!.Action);

        // A save that fails says why.
        rig.Host.ScenePath = "res://scenes/main.wscn";
        rig.Host.SaveFails = "the file is read-only";
        model.Act(ExportCheckAction.SaveScene);
        Assert.NotNull(Find(model, ExportCheckLevel.Warning, "read-only"));
    }

    [Fact]
    public void ManifestEditsThatAreNotAppliedWarn()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();
        rig.Host.ManifestHasUnappliedEdits = true;

        Assert.NotNull(Find(model, ExportCheckLevel.Warning, "not applied"));
        Assert.True(model.CanStart);
    }

    // ---- The output folder ----

    [Fact]
    public void AnOutputThatIsTheGameOrInsideItOrHoldsItIsRefusedBeforeStarting()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();
        var exporter = new FakeExporter();

        foreach (string bad in new[] { rig.Game, Path.Combine(rig.Game, "build"), Path.Combine(rig.Game, "data"), rig.Root })
        {
            model.OutputFolder = bad;
            Assert.NotNull(model.Checks.FirstOrDefault(c => c.Level == ExportCheckLevel.Error && (c.Text.Contains("game folder", StringComparison.Ordinal))));
            Assert.False(model.Start(out string? problem), bad);
            Assert.NotNull(problem);
        }

        Assert.Equal(0, exporter.Calls);
        Assert.False(File.Exists(Path.Combine(rig.Game, ".weft-export")));
    }

    [Fact]
    public void AnOutputInsideTheEnginesOwnFolderIsRefused()
    {
        using var rig = new ExportRig();
        string bin = Path.Combine(rig.Root, "engine", "Bin");
        Directory.CreateDirectory(bin);
        using ExportDialogModel model = rig.Model(null, null, Path.Combine(bin, "game-export"), bin);

        Assert.NotNull(Find(model, ExportCheckLevel.Error, "engine's own folder"));
        model.OutputFolder = bin;
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "engine's own folder"));
        model.OutputFolder = Path.Combine(rig.Root, "engine", "elsewhere");
        Assert.Null(Find(model, ExportCheckLevel.Error, "engine's own folder"));
    }

    [Fact]
    public void TheOutputFolderIsChecked()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();

        model.OutputFolder = "";
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "Choose the folder"));
        model.OutputFolder = "relative/folder";
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "full path"));
        string file = rig.Write("a-file", "x");
        model.OutputFolder = file;
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "is a file"));

        // A folder with somebody's files in it is not touched (the exporter's rule, checked up front)...
        rig.Write("foreign/notes.txt", "mine");
        model.OutputFolder = Path.Combine(rig.Root, "foreign");
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "is not empty and is not an earlier export"));
        Assert.False(model.CanStart);

        // ... an empty one, or one that does not exist, is fine.
        Directory.CreateDirectory(Path.Combine(rig.Root, "empty"));
        model.OutputFolder = Path.Combine(rig.Root, "empty");
        Assert.True(model.CanStart, model.WhyNot);
        model.OutputFolder = Path.Combine(rig.Root, "not", "there", "yet");
        Assert.True(model.CanStart, model.WhyNot);
    }

    [Fact]
    public void AnEarlierExportNeedsExplicitConfirmation()
    {
        using var rig = new ExportRig();
        rig.Write("out/Game", "old");
        rig.Write("out/" + GameExporter.MarkerFile, new ExportRecord(ExportRecord.NewId(), "0.2.0", "linux-x64", finished: true, [new ExportEntry(ExportEntryKind.File, "Game", 3)]).ToText());
        var exporter = new FakeExporter();
        using ExportDialogModel model = rig.Model(null, exporter.Run);

        Assert.True(model.NeedsConfirmation);
        Assert.NotNull(Find(model, ExportCheckLevel.Warning, "earlier export"));
        Assert.False(model.CanStart);
        Assert.False(model.Start(out string? problem));
        Assert.Contains("Confirm", problem);
        Assert.Equal(0, exporter.Calls);

        model.ConfirmOverwrite = true;
        Assert.True(model.CanStart, model.WhyNot);
        Assert.True(model.Start(out _));
        _ = ExportRig.Finish(model);
        Assert.Equal(1, exporter.Calls);

        // The confirmation is for the folder it was given for: a folder that changes loses it.
        rig.Write("other/" + GameExporter.MarkerFile, "x");
        rig.Write("other/f", "x");
        model.ConfirmOverwrite = true;
        model.OutputFolder = Path.Combine(rig.Root, "other");
        Assert.False(model.ConfirmOverwrite);
        Assert.False(model.CanStart);
    }

    [Fact]
    public void AMarkerThatIsNotARecordOfThisExporterIsNotAnEarlierExport()
    {
        using var rig = new ExportRig();
        rig.Write("out/" + GameExporter.MarkerFile, "Export Game 1.2.3 for linux-x64\n");   // what the first version of the marker said, or anything somebody else wrote
        rig.Write("out/precious.txt", "mine");
        var exporter = new FakeExporter();
        using ExportDialogModel model = rig.Model(null, exporter.Run);
        model.ConfirmOverwrite = true;

        Assert.False(model.NeedsConfirmation);
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "not the record of an earlier export"));
        Assert.False(model.CanStart);
        Assert.False(model.Start(out _));
        Assert.Equal(0, exporter.Calls);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(rig.Out, "precious.txt")));
    }

    [Fact]
    public void AnEarlierExportWithAFileOfTheirsInItIsRefusedAndTheFileIsNamed()
    {
        using var rig = new ExportRig();
        rig.Write("out/Game", "old");
        rig.Write("out/thesis.txt", "years of work");
        rig.Write("out/" + GameExporter.MarkerFile, new ExportRecord(ExportRecord.NewId(), "0.2.0", "linux-x64", finished: true, [new ExportEntry(ExportEntryKind.File, "Game", 3)]).ToText());
        using ExportDialogModel model = rig.Model(null, new FakeExporter().Run);
        model.ConfirmOverwrite = true;

        Assert.False(model.NeedsConfirmation);
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "thesis.txt"));
        Assert.False(model.CanStart);
    }

    // ---- The runtime ----

    [Fact]
    public void NoRuntimeSaysExactlyWhatToBuild()
    {
        List<ExportCheck> checks = ExportPreflight.CheckRuntime(null, new ExportTarget("win", "x64"), out string? folder, () => null);

        Assert.Null(folder);
        ExportCheck error = Assert.Single(checks);
        Assert.Equal(ExportCheckLevel.Error, error.Level);
        Assert.Contains("./build.sh aot", error.Text);
        Assert.Contains("win-x64", error.Text);
        Assert.Equal(ExportCheckAction.ChooseRuntime, error.Action);
    }

    [Fact]
    public void ARuntimeForAnotherPlatformOrNoRuntimeAtAllRefusesTheExport()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();
        Assert.True(model.CanStart, model.WhyNot);

        // The folder holds a Linux runtime; the target is Windows.
        model.Target = new ExportTarget("win", "x64");
        ExportCheck mismatch = Find(model, ExportCheckLevel.Error, "linux-x64 runtime")!;
        Assert.Contains("./build.sh aot", mismatch.Text);
        Assert.Equal(ExportCheckAction.ChooseRuntime, mismatch.Action);
        Assert.Null(model.ResolvedRuntime);
        Assert.False(model.CanStart);
        Assert.Throws<InvalidOperationException>(() => model.BuildOptions());

        // A folder with no runtime in it, and one that is not there.
        model.Target = s_linux;
        Directory.CreateDirectory(Path.Combine(rig.Root, "nothing"));
        model.RuntimeOverride = Path.Combine(rig.Root, "nothing");
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "not a published runtime"));
        model.RuntimeOverride = Path.Combine(rig.Root, "missing");
        Assert.NotNull(Find(model, ExportCheckLevel.Error, "does not exist"));
    }

    [Fact]
    public void TheDevelopmentRuntimeIsNeverUsed()
    {
        using var rig = new ExportRig();
        rig.Write("runtime/Weft.Runtime.dll", "managed code");   // what the CoreCLR build has beside its program
        using ExportDialogModel model = rig.Model();

        ExportCheck error = Find(model, ExportCheckLevel.Error, "development build")!;
        Assert.Contains("./build.sh aot", error.Text);
        Assert.False(model.CanStart);
        Assert.Null(model.ResolvedRuntime);
    }

    // ---- Refusals ----

    [Fact]
    public void ItIsRefusedWhilePlayingOrWhileAnotherJobRuns()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter();
        using ExportDialogModel model = rig.Model(null, exporter.Run);

        rig.Host.IsPlaying = true;
        Assert.False(model.Start(out string? problem));
        Assert.Contains("playing", problem);
        rig.Host.IsPlaying = false;

        rig.Host.ImportBusy = true;
        Assert.False(model.Start(out problem));
        Assert.Contains("imported", problem);
        rig.Host.ImportBusy = false;

        // The gate is taken by an import that the project does not know of yet.
        Assert.True(rig.Host.ImportGate.TryEnter());
        Assert.False(model.Start(out problem));
        Assert.Contains("import is running", problem);
        rig.Host.ImportGate.Exit();

        Assert.Equal(0, exporter.Calls);
        Assert.True(model.Start(out _));
        _ = ExportRig.Finish(model);
    }

    // ---- The export on its worker ----

    [Fact]
    public void TheRunHappensOffTheMainThreadAndHoldsTheGateUntilItEnds()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter();
        exporter.Proceed.Reset();
        using ExportDialogModel model = rig.Model(null, exporter.Run);

        Assert.True(model.Start(out _));
        Assert.True(exporter.Entered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.True(model.IsRunning);
        Assert.NotEqual(Environment.CurrentManagedThreadId, exporter.Thread);   // the exporter is on the worker, and Start returned meanwhile
        Assert.True(rig.Host.ImportGate.IsHeld);                                  // the hot reloader does not import while the folder is being copied
        Assert.Empty(model.Checks);

        Assert.False(model.Start(out string? problem));                           // a second export is refused
        Assert.Contains("running", problem);

        exporter.Proceed.Set();
        ExportJobReport report = ExportRig.Finish(model);
        Assert.True(report.Success);
        Assert.True(SpinWait.SpinUntil(() => !rig.Host.ImportGate.IsHeld, TimeSpan.FromSeconds(30)));
        Assert.False(model.IsRunning);
        Assert.Equal(1, exporter.Calls);
    }

    [Fact]
    public void TheExporterGetsTheOptionsAndItsWarningsAndLogAreCollected()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter
        {
            Body = (options, log, _) =>
            {
                log($"Exporting Export Game 1.2.3 for {options.Target.Rid} into {options.OutputFolder}");
                log("Copied 3 runtime files");
                log("Packed 12 files (0.1 MiB) into 1 part(s), 0.1 MiB");
                Directory.CreateDirectory(options.OutputFolder);
                File.WriteAllBytes(Path.Combine(options.OutputFolder, "Game"), new byte[2048]);
                return new ExportResult(Path.Combine(options.OutputFolder, "Game"), options.OutputFolder, ["Game"], ["The icon is 64x64; 256x256 or more is advised."]);
            },
        };
        using ExportDialogModel model = rig.Model(null, exporter.Run);

        Assert.True(model.Start(out _));
        ExportJobReport report = ExportRig.Finish(model);

        Assert.True(report.Success);
        Assert.Equal(["The icon is 64x64; 256x256 or more is advised."], report.Warnings);
        Assert.Equal(3, report.Log.Count);
        Assert.Equal(2048, report.Bytes);
        Assert.Equal(ExportPhase.Ended, model.Job!.Phase);
        Assert.Equal(Path.GetFullPath(rig.Out), report.Output);
        Assert.Contains("1 files, 2.0 KiB", model.Summary);
        Assert.Contains("1 warning.", model.Summary);
        Assert.Equal(Path.GetFullPath(rig.Out), exporter.Options!.OutputFolder);

        // Back to the form.
        model.Dismiss();
        Assert.Null(model.Job);
        Assert.Null(model.Summary);
    }

    [Fact]
    public void AnExportExceptionBecomesTheErrorText()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter { Body = (_, _, _) => throw new ExportException("The executable name 'X' is the name of a file of the runtime (X.so).") };
        using ExportDialogModel model = rig.Model(null, exporter.Run);

        Assert.True(model.Start(out _));
        ExportJobReport report = ExportRig.Finish(model);

        Assert.False(report.Success);
        Assert.False(report.Cancelled);
        Assert.Equal("The executable name 'X' is the name of a file of the runtime (X.so).", report.Error);
        Assert.StartsWith("The export failed: The executable name", model.Summary);
        Assert.True(SpinWait.SpinUntil(() => !rig.Host.ImportGate.IsHeld, TimeSpan.FromSeconds(30)));   // the gate comes back after a failure too
    }

    [Fact]
    public void AnUnexpectedFailureOfTheExporterIsAnErrorNotACrash()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter { Body = (_, _, _) => throw new UnauthorizedAccessException("Access to the path is denied.") };
        using ExportDialogModel model = rig.Model(null, exporter.Run);

        Assert.True(model.Start(out _));
        ExportJobReport report = ExportRig.Finish(model);

        Assert.Equal("Access to the path is denied.", report.Error);
        Assert.True(SpinWait.SpinUntil(() => !rig.Host.ImportGate.IsHeld, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void CancellingStopsAtTheNextStepAndSaysWhatWasLeft()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter
        {
            Body = (_, log, cancellation) =>
            {
                log("Exporting Fake for linux-x64 into somewhere");
                SpinWait.SpinUntil(() => cancellation.IsCancellationRequested, TimeSpan.FromSeconds(30));
                cancellation.ThrowIfCancellationRequested();   // between two steps, as the real exporter does
                return new ExportResult("", "", [], []);
            },
        };
        using ExportDialogModel model = rig.Model(null, exporter.Run);

        Assert.True(model.Start(out _));
        Assert.True(exporter.Entered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        model.Cancel();
        ExportJobReport report = ExportRig.Finish(model);

        Assert.True(report.Cancelled);
        Assert.False(report.Success);
        Assert.Null(report.Error);
        Assert.Contains("cancelled", model.Summary);
        Assert.True(SpinWait.SpinUntil(() => !rig.Host.ImportGate.IsHeld, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void TheRealExporterStopsWhenItIsCancelledBeforeItStarts()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model(null, null);   // GameExporter itself
        model.Cooked = false;
        Assert.True(model.Start(out _));
        model.Cancel();
        ExportJobReport report = ExportRig.Finish(model);

        // Either the cancel came first (the usual case) or the export was done before it did: never a failure.
        Assert.True(report.Cancelled || report.Success, report.Error);
    }

    [Fact]
    public void DisposingTheModelCancelsAndWaitsForARunningExport()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter
        {
            Body = (_, _, cancellation) =>
            {
                SpinWait.SpinUntil(() => cancellation.IsCancellationRequested, TimeSpan.FromSeconds(30));
                cancellation.ThrowIfCancellationRequested();
                return new ExportResult("", "", [], []);
            },
        };
        ExportDialogModel model = rig.Model(null, exporter.Run);
        Assert.True(model.Start(out _));
        ExportJob job = model.Job!;

        model.Dispose();

        Assert.True(job.IsEnded);
        Assert.True(job.Report!.Cancelled);
        Assert.False(rig.Host.ImportGate.IsHeld);
    }

    [Fact]
    public async System.Threading.Tasks.Task DisposingTheModelWhileAnExportCannotBeStoppedDoesNotDropItAndGivesTheTaskToWaitFor()
    {
        using var rig = new ExportRig();
        using var proceed = new ManualResetEventSlim();
        using var working = new ManualResetEventSlim();
        var exporter = new FakeExporter
        {
            Body = (_, log, _) =>
            {
                log("Packing: a step that cannot be interrupted");
                working.Set();
                Assert.True(proceed.Wait(TimeSpan.FromSeconds(60), CancellationToken.None));   // it does not look at the cancellation
                return new ExportResult("", "", [], []);
            },
        };
        ExportDialogModel model = rig.Model(null, exporter.Run);
        model.DisposeWait = TimeSpan.FromMilliseconds(100);
        Assert.True(model.Start(out _));
        ExportJob job = model.Job!;
        Assert.True(working.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));       // in the step: before it, the exporter still stops when it is told to

        model.Dispose();                                                                           // the short wait is over: it does not wait for ever, and it does not let go of the work

        Assert.False(job.IsEnded);
        Assert.NotNull(model.FilesInUse);
        Assert.False(model.FilesInUse!.IsCompleted);
        Assert.True(rig.Host.ImportGate.IsHeld);                                                   // nothing imports into the folder meanwhile
        proceed.Set();
        await model.FilesInUse.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.True(job.IsEnded);
        Assert.True(SpinWait.SpinUntil(() => !rig.Host.ImportGate.IsHeld, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void DisposingTheModelOfAnExportThatStopsInTimeLeavesNothingToWaitFor()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter
        {
            Body = (_, _, cancellation) =>
            {
                SpinWait.SpinUntil(() => cancellation.IsCancellationRequested, TimeSpan.FromSeconds(30));
                cancellation.ThrowIfCancellationRequested();
                return new ExportResult("", "", [], []);
            },
        };
        ExportDialogModel model = rig.Model(null, exporter.Run);
        Assert.True(model.Start(out _));

        model.Dispose();

        Assert.Null(model.FilesInUse);
    }

    // ---- The folder that is suggested ----

    [Fact]
    public void AFolderBesideTheGameIsSuggestedAndFollowsThePlatformUntilOneIsGiven()
    {
        using var rig = new ExportRig();
        EditorPreferences preferences = EditorPreferences.Open(Path.Combine(rig.Root, "editor"));
        using (var model = new ExportDialogModel(rig.Host, new ExportKey(TestKey.Environment(null)), preferences, null, []))
        {
            model.Target = new ExportTarget("linux", "x64");
            Assert.Equal(rig.Game + "-linux-x64", model.OutputFolder);
            Assert.False(model.NeedsConfirmation);
            model.Target = new ExportTarget("win", "x64");
            Assert.Equal(rig.Game + "-win-x64", model.OutputFolder);
        }

        // A suggestion is not a choice: it is not remembered, and still follows the platform the next time.
        using (var model = new ExportDialogModel(rig.Host, new ExportKey(TestKey.Environment(null)), preferences, null, []))
        {
            Assert.Equal(rig.Game + "-win-x64", model.OutputFolder);
            model.Target = new ExportTarget("osx", "arm64");
            Assert.Equal(rig.Game + "-osx-arm64", model.OutputFolder);

            model.OutputFolder = rig.Out;
            model.Target = new ExportTarget("linux", "x64");
            Assert.Equal(rig.Out, model.OutputFolder);
        }
    }

    // ---- What is remembered ----

    [Fact]
    public void TheChoicesAreRememberedForTheProjectAndNotTheKey()
    {
        using var rig = new ExportRig();
        string editorFolder = Path.Combine(rig.Root, "editor");
        var key = new ExportKey(TestKey.Environment(TestKey.Hex));
        EditorPreferences first = EditorPreferences.Open(editorFolder);
        using (ExportDialogModel model = new(rig.Host, key, first, null, []))
        {
            model.Target = new ExportTarget("osx", "arm64");
            model.OutputFolder = rig.Out;
            model.Cooked = false;
            model.RuntimeOverride = rig.Runtime;
            Assert.Null(key.Enter(TestKey.Other));   // a key typed in this session
        }

        first.Flush();

        EditorPreferences second = EditorPreferences.Open(editorFolder);
        using var again = new ExportDialogModel(rig.Host, new ExportKey(TestKey.Environment(null)), second, null, []);
        Assert.Equal(new ExportTarget("osx", "arm64"), again.Target);
        Assert.Equal(rig.Out, again.OutputFolder);
        Assert.False(again.Cooked);
        Assert.Equal(rig.Runtime, again.RuntimeOverride);

        // Another project starts from the defaults.
        using var otherGame = new ExportRig();
        using var other = new ExportDialogModel(otherGame.Host, new ExportKey(TestKey.Environment(null)), second, null, []);
        Assert.Equal(otherGame.Game + "-" + other.Target.Rid, other.OutputFolder);
        Assert.True(other.Cooked);

        string text = File.ReadAllText(Path.Combine(editorFolder, EditorPreferences.FileName));
        Assert.Contains("osx-arm64", text);
        Assert.DoesNotContain(TestKey.Hex, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TestKey.Other, text, StringComparison.OrdinalIgnoreCase);
    }

    // ---- The folder dialogs ----

    [Fact]
    public void TheFolderDialogFillsTheOutputFolder()
    {
        using var rig = new ExportRig();
        using ExportDialogModel model = rig.Model();
        var dialogs = new ScriptedFileDialogs();

        Assert.True(model.BrowseOutput(dialogs));
        Assert.Equal(DialogRequestKind.OpenFolder, dialogs.Pending!.Kind);
        Assert.False(model.BrowseRuntime(dialogs));   // one dialog at a time
        string chosen = Path.Combine(rig.Root, "chosen");
        dialogs.Choose(chosen);
        Assert.Equal(chosen, model.OutputFolder);

        // A cancel changes nothing; a dialog that is not there says so, and the typed path still works.
        Assert.True(model.BrowseOutput(dialogs));
        dialogs.Cancel();
        Assert.Equal(chosen, model.OutputFolder);
        Assert.True(model.BrowseRuntime(dialogs));
        dialogs.Fail("no portal");
        Assert.Contains("no portal", model.Problem);

        // The project closed while the dialog was open: its answer is dropped.
        Assert.True(model.BrowseOutput(dialogs));
        model.Dispose();
        dialogs.Choose(Path.Combine(rig.Root, "late"));
        Assert.Equal(chosen, model.OutputFolder);
    }
}
