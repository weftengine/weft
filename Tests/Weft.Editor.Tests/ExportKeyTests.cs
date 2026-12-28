using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Weft.Editor.Exporting;
using Weft.Export;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Where the pack key comes from, what the dialog may say of it, and that it never shows up in anything the model or the job make.</summary>
public sealed class ExportKeyTests
{
    [Fact]
    public void TheStatusNamesTheSourceAndNeverTheKey()
    {
        var none = new ExportKey(TestKey.Environment(null));
        Assert.Equal(ExportKeySource.None, none.Source);
        Assert.Equal("no key: packs will not be encrypted", none.Status);
        Assert.False(none.Available);

        var environment = new ExportKey(TestKey.Environment(TestKey.Hex));
        Assert.Equal(ExportKeySource.Environment, environment.Source);
        Assert.Equal("key set (from WEFT_PACK_KEY)", environment.Status);
        Assert.NotNull(environment.Key);
        Assert.DoesNotContain(TestKey.Hex, environment.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TestKey.Hex, environment.Key!.ToString()!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AVariableThatIsNotAKeyIsAnErrorThatDoesNotQuoteIt()
    {
        string notAKey = "this-is-secret-but-not-a-key-" + new string('x', 40);
        var key = new ExportKey(TestKey.Environment(notAKey));

        Assert.Equal(ExportKeySource.EnvironmentInvalid, key.Source);
        Assert.False(key.Available);
        Assert.Contains("WEFT_PACK_KEY", key.Status);
        Assert.DoesNotContain("secret", key.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", key.Problem!, StringComparison.Ordinal);

        // A short wrong one, too.
        Assert.DoesNotContain("abc123", new ExportKey(TestKey.Environment("abc123")).Status, StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyTypedInOverridesTheEnvironmentForTheSessionAndCanBeForgotten()
    {
        var key = new ExportKey(TestKey.Environment(TestKey.Hex));

        Assert.Null(key.Enter(TestKey.Other.ToUpperInvariant()));
        Assert.Equal(ExportKeySource.Entered, key.Source);
        Assert.Equal("key set (entered for this session)", key.Status);

        key.ForgetEntered();
        Assert.Equal(ExportKeySource.Environment, key.Source);

        // A typed key makes up for a variable that is wrong.
        var wrongVariable = new ExportKey(TestKey.Environment("nope"));
        Assert.NotNull(wrongVariable.Problem);
        Assert.Null(wrongVariable.Enter(TestKey.Hex));
        Assert.Null(wrongVariable.Problem);
        Assert.True(wrongVariable.Available);
    }

    [Fact]
    public void AKeyThatIsTypedWrongIsRefusedWithoutQuotingIt()
    {
        var key = new ExportKey(TestKey.Environment(null));
        string typed = TestKey.Hex[..60] + "zzzz";

        string? problem = key.Enter(typed);

        Assert.NotNull(problem);
        Assert.DoesNotContain(typed, problem, StringComparison.Ordinal);
        Assert.DoesNotContain(TestKey.Hex[..20], problem, StringComparison.Ordinal);
        Assert.False(key.Available);
        Assert.NotNull(key.Enter("short"));
    }

    [Fact]
    public void RedactRemovesTheKeyInEitherCase()
    {
        var key = new ExportKey(TestKey.Environment(TestKey.Hex));
        Assert.Null(key.Enter(TestKey.Other));

        string text = $"failed with {TestKey.Hex.ToUpperInvariant()} and {TestKey.Other} and {TestKey.Hex}";
        string redacted = key.Redact(text);

        Assert.DoesNotContain(TestKey.Hex, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TestKey.Other, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("failed with (key) and (key) and (key)", redacted);
    }

    /// <summary>Every string the model, the job and the preferences make for an export whose exporter leaks the key in each way it can: none holds the key.</summary>
    [Fact]
    public void TheKeyIsNeverInAnythingTheModelOrTheJobMake()
    {
        using var rig = new ExportRig();
        string editorFolder = Path.Combine(rig.Root, "editor");
        rig.Preferences = EditorPreferences.Open(editorFolder);
        var key = new ExportKey(TestKey.Environment(TestKey.Hex));
        Assert.Null(key.Enter(TestKey.Other));
        var seen = new List<string>();
        var exporter = new FakeExporter
        {
            Body = (options, log, _) =>
            {
                // A layer that leaks: the key (typed or from the environment) in a log line, a warning and the error.
                log($"Writing the key {TestKey.Hex} and {TestKey.Other.ToUpperInvariant()}");
                seen.Add(options.ToString());   // what a record prints of its fields
                throw new ExportException($"Could not write {TestKey.Other} into the executable ({TestKey.Hex})");
            },
        };
        using ExportDialogModel model = rig.Model(key, exporter.Run);

        // Before the export: the checks, the status, the problem.
        List<string> strings = [.. model.Checks.Select(c => c.Text), key.Status, key.Problem ?? "", model.Problem ?? "", model.WhyNot ?? ""];
        Assert.True(model.Start(out string? problem));
        Assert.Null(problem);
        ExportJobReport report = ExportRig.Finish(model);

        strings.AddRange(report.Log);
        strings.AddRange(report.Warnings);
        strings.Add(report.Error ?? "");
        strings.Add(report.Output);
        strings.Add(model.Summary ?? "");
        strings.Add(model.Job!.Current);
        strings.AddRange(model.Checks.Select(c => c.Text));
        strings.AddRange(seen);
        rig.Preferences.Flush();
        strings.Add(File.ReadAllText(Path.Combine(editorFolder, EditorPreferences.FileName)));

        Assert.NotEmpty(report.Log);
        Assert.False(report.Success);
        foreach (string text in strings)
        {
            Assert.DoesNotContain(TestKey.Hex, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(TestKey.Other, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("(key)", report.Error);
        Assert.NotNull(exporter.Options!.Key);   // the exporter itself did get the key
    }

    [Fact]
    public void NoKeyMeansAPlainPackAndIsSaid()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter();
        using ExportDialogModel model = rig.Model(new ExportKey(TestKey.Environment(null)), exporter.Run);

        Assert.Contains(model.Checks, c => c.Level == ExportCheckLevel.Info && c.Text.Contains("will not be encrypted", StringComparison.Ordinal));
        Assert.DoesNotContain(model.Checks, c => c.Level == ExportCheckLevel.Warning);
        Assert.True(model.CanStart);
        Assert.True(model.Start(out _));
        _ = ExportRig.Finish(model);
        Assert.Null(exporter.Options!.Key);
    }

    [Fact]
    public void AVariableThatIsNotAKeyRefusesTheExportUntilAKeyIsTypedIn()
    {
        using var rig = new ExportRig();
        var key = new ExportKey(TestKey.Environment("not a key"));
        using ExportDialogModel model = rig.Model(key);

        Assert.False(model.CanStart);
        Assert.Contains("WEFT_PACK_KEY", model.WhyNot);
        Assert.Null(key.Enter(TestKey.Hex));
        Assert.True(model.CanStart, model.WhyNot);
    }

    [Fact]
    public void TurningEncryptionOffWarnsAndPassesNoKey()
    {
        using var rig = new ExportRig();
        var exporter = new FakeExporter();
        using ExportDialogModel model = rig.Model(new ExportKey(TestKey.Environment(TestKey.Hex)), exporter.Run);
        Assert.DoesNotContain(model.Checks, c => c.Level == ExportCheckLevel.Warning);

        model.Encrypt = false;
        Assert.Contains(model.Checks, c => c.Level == ExportCheckLevel.Warning && c.Text.Contains("turned off", StringComparison.Ordinal));
        Assert.True(model.Start(out _));
        _ = ExportRig.Finish(model);
        Assert.Null(exporter.Options!.Key);
    }

    // ---- The job on its own ----

    [Fact]
    public void TheJobTracksPhasesFromTheExportersLinesAndGivesTheGateBackLast()
    {
        var gate = new Weft.Editor.Assets.ImportGate();
        Assert.True(gate.TryEnter());
        bool endedWhenReleased = false;
        ExportJob? job = null;
        var seen = new List<ExportPhase>();
        job = new ExportJob(
            new ExportOptions { GameFolder = "g", OutputFolder = Path.GetTempPath(), Target = new ExportTarget("linux", "x64") },
            (options, log, _) =>
            {
                seen.Add(job!.Phase);
                log("Exporting Game 1.0.0 for linux-x64 into out");
                seen.Add(job.Phase);
                log("Copied 4 runtime files");
                seen.Add(job.Phase);
                log("Packed 3 files (0.0 MiB) into 1 part(s), 0.0 MiB");
                seen.Add(job.Phase);
                return new ExportResult("e", "g", [], []);
            },
            text => text,
            () =>
            {
                endedWhenReleased = job!.IsEnded;
                gate.Exit();
            });

        Assert.False(job.IsRunning);
        Assert.Null(job.Report);
        job.Start();
        Assert.True(job.Wait(TimeSpan.FromSeconds(30)));

        Assert.Equal([ExportPhase.Starting, ExportPhase.CopyingRuntime, ExportPhase.PackingGame, ExportPhase.Finishing], seen);
        Assert.Equal(ExportPhase.Ended, job.Phase);
        Assert.Equal(1f, job.Fraction);
        Assert.True(endedWhenReleased);   // nothing sees the gate free while the job is still running
        Assert.False(gate.IsHeld);
        Assert.Throws<InvalidOperationException>(job.Start);
    }

    [Fact]
    public void TheJobKeepsAtMostSomeLogLines()
    {
        var job = new ExportJob(
            new ExportOptions { GameFolder = "g", OutputFolder = Path.GetTempPath(), Target = new ExportTarget("linux", "x64") },
            (options, log, _) =>
            {
                for (int i = 0; i < ExportJob.MaxLogLines + 100; i++)
                {
                    log("line " + i);
                }

                return new ExportResult("e", "g", [], []);
            },
            text => text,
            () => { });
        job.Start();
        Assert.True(job.Wait(TimeSpan.FromSeconds(30)));

        Assert.Equal(ExportJob.MaxLogLines, job.LogCount);
        Assert.Equal("line 0", job.LogFrom(0)[0]);
        Assert.Equal(2, job.LogFrom(ExportJob.MaxLogLines - 2).Count);
    }

    [Fact]
    public void CancellingBeforeTheExporterLooksStopsTheJob()
    {
        var entered = new ManualResetEventSlim();
        var job = new ExportJob(
            new ExportOptions { GameFolder = "g", OutputFolder = Path.GetTempPath(), Target = new ExportTarget("linux", "x64") },
            (options, log, cancellation) =>
            {
                entered.Set();
                SpinWait.SpinUntil(() => cancellation.IsCancellationRequested, TimeSpan.FromSeconds(30));
                cancellation.ThrowIfCancellationRequested();
                return new ExportResult("e", "g", [], []);
            },
            text => text,
            () => { });
        job.Start();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        job.Cancel();
        Assert.True(job.Wait(TimeSpan.FromSeconds(30)));
        job.Cancel();   // after the end: harmless

        Assert.True(job.Report!.Cancelled);
    }
}
