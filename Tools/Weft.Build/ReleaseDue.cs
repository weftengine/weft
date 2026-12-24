using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Weft.Build;

/// <summary>
/// <c>./build.sh version due</c>: whether a release is due, by the rule of <c>Docs/contributing/releases.md</c>. A version in <c>Engine.props</c> that has no tag is to be tagged; when the last tag is more than
/// <see cref="Days"/> days old and the engine has changed since (a feature, a fix, a breaking change), the version is to be bumped, and the message says to which.
/// </summary>
public static partial class ReleaseDue
{
    /// <summary>How long features and fixes may wait for a release.</summary>
    public const int Days = 30;

    /// <summary>Prints where the versions are.</summary>
    /// <returns>0 when no release is due, 1 when one is, 2 when git cannot say.</returns>
    public static int Run(string root)
    {
        string version = EngineProps.Load(root).Text;
        string? tag = Git(root, "describe", "--tags", "--abbrev=0", "--match", "v[0-9]*")?.Trim();
        if (tag is null)
        {
            Console.Error.WriteLine("version: git finds no release tag (v0.1.0) in the history of this commit; a shallow clone has none: git fetch --unshallow --tags");
            return 2;
        }

        string tagged = Git(root, "log", "-1", "--format=%ct", tag)!.Trim();
        int days = (int)(DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(long.Parse(tagged, CultureInfo.InvariantCulture))).TotalDays;
        string[] commits = Git(root, "log", "--format=%B%x00", tag + "..HEAD")!.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        string? due = Message(version, tag, days, commits);
        Console.WriteLine(due ?? $"No release is due: {version} was tagged {days} days ago, {commits.Length} commits since.");
        return due is null ? 0 : 1;
    }

    /// <summary>What there is to do about the version, or null when nothing is.</summary>
    /// <param name="version">The version of <c>Engine.props</c>.</param>
    /// <param name="tag">The last release tag.</param>
    /// <param name="days">How old the tag is.</param>
    /// <param name="commits">The messages of the commits since the tag.</param>
    public static string? Message(string version, string tag, int days, IReadOnlyCollection<string> commits)
    {
        if (tag != "v" + version)
        {
            return $"Engine.props says {version}, which has no tag; the last one is {tag}, {days} days and {commits.Count} commits ago. Tag a commit whose CI is green: git tag -s v{version}";
        }

        int breaking = commits.Count(c => Breaking().IsMatch(c));
        int features = commits.Count(c => c.StartsWith("feat", StringComparison.Ordinal));
        int fixes = commits.Count(c => c.StartsWith("fix", StringComparison.Ordinal) || c.StartsWith("perf", StringComparison.Ordinal));
        return days <= Days || breaking + features + fixes == 0
            ? null
            : $"A release is due: {tag} is {days} days old, with {features} features, {fixes} fixes and {breaking} breaking changes since. The next version is {Next(tag, breaking > 0, features > 0)} (or the next status of this one).";
    }

    /// <summary>The number after a tag's: before 1.0 a breaking change or a feature is a minor version, from 1.0 a breaking change is a major one; fixes alone are a patch.</summary>
    private static string Next(string tag, bool breaking, bool features)
    {
        int[] parts = [.. tag[1..].Split('-')[0].Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture))];
        return breaking && parts[0] > 0 ? $"{parts[0] + 1}.0.0" : breaking || features ? $"{parts[0]}.{parts[1] + 1}.0" : $"{parts[0]}.{parts[1]}.{parts[2] + 1}";
    }

    private static string? Git(string root, params string[] arguments)
    {
        var info = new ProcessStartInfo("git", arguments) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        try
        {
            using Process process = Process.Start(info) ?? throw new IOException("Could not start git");
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch (Win32Exception e)
        {
            throw new IOException("Could not start git: " + e.Message, e);
        }
    }

    [GeneratedRegex(@"\A\w+(\([^)]*\))?!:|^BREAKING CHANGE: ", RegexOptions.Multiline)]
    private static partial Regex Breaking();
}
