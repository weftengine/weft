using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Weft.Ecs.Tests;

/// <summary>
/// Which seeds the prefab fuzz tests run. A normal run (a developer's, a pull request's) takes <see cref="Default"/> of them, evenly spread over the <see cref="All"/> there are; the nightly CI run takes them all
/// (<c>WEFT_FUZZ_SEEDS=600</c>). The <see cref="Regressions"/> run always, whatever the count. A failure names its seed (<c>…(seed: 325)</c>), and <c>WEFT_FUZZ_SEED=325</c> runs that seed alone.
/// </summary>
public static class FuzzSeeds
{
    /// <summary>The seeds go from 0 to this: the count of edits grows with the seed, so the spread has short runs and long ones.</summary>
    public const int All = 600;

    /// <summary>How many seeds a run takes when <c>WEFT_FUZZ_SEEDS</c> does not say.</summary>
    public const int Default = 120;

    /// <summary>
    /// Every seed that has ever found a bug: add to this list, never take from it. A seed replays the same edits only while the generator (<see cref="PrefabFuzzBase"/>) stays as it is, so the bug also gets a test of its own.
    /// </summary>
    public static IReadOnlyList<int> Regressions { get; } =
    [
        325, // a copied entity whose components were read from a table that had moved: a lost prefab instance (EditingTests has the case itself)
    ];

    /// <summary>The seeds of this run, from the environment.</summary>
    public static IEnumerable<int> OfThisRun() => Choose(Environment.GetEnvironmentVariable("WEFT_FUZZ_SEEDS"), Environment.GetEnvironmentVariable("WEFT_FUZZ_SEED"));

    /// <summary>The seeds for the values of <c>WEFT_FUZZ_SEEDS</c> (how many) and <c>WEFT_FUZZ_SEED</c> (that one alone).</summary>
    public static IEnumerable<int> Choose(string? count, string? only)
    {
        if (!string.IsNullOrEmpty(only))
        {
            return [int.Parse(only, NumberStyles.None, CultureInfo.InvariantCulture)];
        }

        int seeds = string.IsNullOrEmpty(count) ? Default : int.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture);
        if (seeds is < 1 or > All)
        {
            throw new InvalidOperationException($"WEFT_FUZZ_SEEDS is {seeds}: it is a count from 1 to {All}.");
        }

        return Enumerable.Range(0, seeds).Select(i => i * All / seeds).Concat(Regressions).Distinct().Order();
    }
}
