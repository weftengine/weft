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
/// <c>./build.sh version due</c>: whether the version is to be bumped, by the rule of <c>Docs/contributing/releases.md</c>: as soon as a feature, a fix or a breaking change is on top of the last release. A version in
/// <c>Engine.props</c> that has no tag yet is the next release: CI makes it (the tag, the archives, the notes) once that commit is green on <c>main</c>.
/// </summary>
public static partial class ReleaseDue
{
    /// <summary>Prints what there is to do about the version.</summary>
    /// <returns>0 when there is nothing to do, 1 when the version is to be bumped, 2 when git cannot say.</returns>
    public static int Run(string root)
    {
        string? tag = Git(root, "describe", "--tags", "--abbrev=0", "--match", "v[0-9]*")?.Trim();
        if (tag is null)
        {
            Console.Error.WriteLine("version: git finds no release tag (v0.1.0) in the history of this commit; a shallow clone has none: git fetch --unshallow --tags");
            return 2;
        }

        string version = EngineProps.Load(root).Text;
        if (tag != "v" + version)
        {
            Console.WriteLine($"{version} is the next release: CI makes it when the commit is green on main. The last one is {tag}.");
            return 0;
        }

        string[] commits = Git(root, "log", "--format=%B%x00", tag + "..HEAD")!.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? next = Next(version, commits);
        Console.WriteLine(next is null
            ? $"No release is due: nothing that a game sees has changed since {tag}."
            : $"A release is due: features or fixes have come since {tag}. Set {EngineProps.FileName} to {next} and commit it as \"chore(release): {next}\" (Docs/contributing/releases.md).");
        return next is null ? 0 : 1;
    }

    /// <summary>
    /// The version that follows <paramref name="version"/>, or null when none of the commits since is a feature, a fix or a breaking change. Before 1.0 a breaking change is a minor version and the rest a patch; from 1.0 a
    /// breaking change is a major version, a feature a minor one and a fix a patch. The status stays.
    /// </summary>
    /// <param name="version">The version of the last release, as <c>Engine.props</c> has it.</param>
    /// <param name="commits">The messages of the commits since.</param>
    public static string? Next(string version, IReadOnlyCollection<string> commits)
    {
        bool breaking = commits.Any(c => Breaking().IsMatch(c));
        bool feature = commits.Any(c => c.StartsWith("feat", StringComparison.Ordinal));
        if (!breaking && !feature && !commits.Any(c => c.StartsWith("fix", StringComparison.Ordinal) || c.StartsWith("perf", StringComparison.Ordinal)))
        {
            return null;
        }

        string[] text = version.Split('-', 2);
        int[] parts = [.. text[0].Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture))];
        bool stable = parts[0] > 0;
        string number = breaking && stable ? $"{parts[0] + 1}.0.0" : breaking || (feature && stable) ? $"{parts[0]}.{parts[1] + 1}.0" : $"{parts[0]}.{parts[1]}.{parts[2] + 1}";
        return text.Length == 1 ? number : number + "-" + text[1];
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
