using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Weft.Editor.Exporting;
using Weft.Export;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The lines of an export job: the key is taken out of them even when the exporter split it over two lines or more.</summary>
public sealed class ExportJobTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(60);

    private static IReadOnlyList<string> Lines(ExportKey key, params string[] lines)
    {
        var job = new ExportJob(
            new ExportOptions { GameFolder = "game", OutputFolder = "out", Target = new ExportTarget("linux", "x64") },
            (_, log, _) =>
            {
                foreach (string line in lines)
                {
                    log(line);
                }

                return new ExportResult("", "", [], []);
            },
            key.Redact,
            static () => { },
            key.HoldBack);
        job.Start();
        Assert.True(job.Wait(s_wait));
        return job.Report!.Log;
    }

    private static ExportKey KeyOf(string hex) => new(TestKey.Environment(hex));

    [Fact]
    public void AKeyInOneLineIsTakenOut()
    {
        Assert.Equal(["wrote (key) to the executable", "done"], Lines(KeyOf(TestKey.Hex), "wrote " + TestKey.Hex + " to the executable", "done"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(32)]
    [InlineData(63)]
    public void AKeySplitOverTwoLinesIsTakenOutWhereverItIsCut(int cut)
    {
        string[] lines = Lines(KeyOf(TestKey.Hex), "wrote " + TestKey.Hex[..cut], TestKey.Hex[cut..] + " into the executable", "done").ToArray();

        Assert.Equal(["wrote (key) into the executable", "done"], lines);
    }

    [Fact]
    public void AKeySplitOverThreeLinesAndInCapitalsIsTakenOutToo()
    {
        string upper = TestKey.Hex.ToUpperInvariant();

        IReadOnlyList<string> lines = Lines(KeyOf(TestKey.Hex), "a " + upper[..20], upper[20..45], upper[45..] + " b", "done");

        Assert.Equal(["a (key) b", "done"], lines);
    }

    [Fact]
    public void ALineThatEndsLikeTheStartOfTheKeyButIsNotItIsKeptInOrderAndNotLost()
    {
        IReadOnlyList<string> lines = Lines(KeyOf(TestKey.Hex), "wrote 9f2b", "something else", "ends with 9", "and then more");

        Assert.Equal(["wrote 9f2b", "something else", "ends with 9", "and then more"], lines);
    }

    [Fact]
    public void ALastLineThatEndsLikeTheStartOfTheKeyIsNotLostWhenTheExportEnds()
    {
        IReadOnlyList<string> lines = Lines(KeyOf(TestKey.Hex), "first", "ends with 9f2b6c");

        Assert.Equal(["first", "ends with 9f2b6c"], lines);
    }

    [Fact]
    public void WithoutAKeyEveryLineIsKeptAtOnce()
    {
        IReadOnlyList<string> lines = Lines(new ExportKey(TestKey.Environment(null)), "9f2b6c1d9f2b6c1d", "9f2b6c1d");

        Assert.Equal(["9f2b6c1d9f2b6c1d", "9f2b6c1d"], lines);
    }

    [Fact]
    public void BothTheEnteredKeyAndTheEnvironmentsAreHeldBackAndTakenOut()
    {
        var key = new ExportKey(TestKey.Environment(TestKey.Hex));
        Assert.Null(key.Enter(TestKey.Other));

        IReadOnlyList<string> lines = Lines(key, TestKey.Hex[..40], TestKey.Hex[40..] + " and " + TestKey.Other[..10], TestKey.Other[10..]);

        Assert.Equal(["(key) and (key)"], lines);
    }

    [Fact]
    public void TheHoldBackIsTheLongestEndThatStartsAKey()
    {
        ExportKey key = KeyOf(TestKey.Hex);

        Assert.Equal(0, key.HoldBack("nothing"));
        Assert.Equal(0, key.HoldBack(""));
        Assert.Equal(1, key.HoldBack("x9"));
        Assert.Equal(4, key.HoldBack("ends 9F2B"));
        Assert.Equal(63, key.HoldBack("x" + TestKey.Hex[..63]));
        Assert.Equal(0, key.HoldBack(TestKey.Hex + "!"));   // the whole key is the redaction's business, not the hold back's
    }

    [Fact]
    public void ALineHeldBackShowsWhenTheNextOneArrivesNotBefore()
    {
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        ExportKey key = KeyOf(TestKey.Hex);
        var job = new ExportJob(
            new ExportOptions { GameFolder = "game", OutputFolder = "out", Target = new ExportTarget("linux", "x64") },
            (_, log, _) =>
            {
                log("first line");
                log("second ends with 9f2b");
                held.Set();
                Assert.True(release.Wait(s_wait, CancellationToken.None));
                log("third");
                return new ExportResult("", "", [], []);
            },
            key.Redact,
            static () => { },
            key.HoldBack);
        job.Start();
        Assert.True(held.Wait(s_wait, TestContext.Current.CancellationToken));

        Assert.Equal(["first line"], job.LogFrom(0));      // the second may be the start of the key: it waits for the next line
        release.Set();
        Assert.True(job.Wait(s_wait));

        Assert.Equal(["first line", "second ends with 9f2b", "third"], job.Report!.Log);
    }
}
