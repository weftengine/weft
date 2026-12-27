using System.Diagnostics;
using System.IO;

namespace Weft.Build;

/// <summary>Runs another program for a command.</summary>
internal static class Tool
{
    /// <summary>Runs <paramref name="program"/> in the folder <paramref name="root"/>, its output going where ours does, and waits for it.</summary>
    /// <exception cref="IOException">It could not be started, or it failed.</exception>
    public static void Run(string root, string program, params string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(program, arguments) { WorkingDirectory = root }) ?? throw new IOException($"Could not start {program}");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException($"{Path.GetFileName(program)} {string.Join(' ', arguments)} failed");
        }
    }

    /// <summary>Runs <paramref name="program"/> as <see cref="Run"/> does, and returns the one line it writes.</summary>
    /// <exception cref="IOException">It could not be started, or it failed.</exception>
    public static string Read(string root, string program, params string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(program, arguments) { WorkingDirectory = root, RedirectStandardOutput = true }) ?? throw new IOException($"Could not start {program}");
        string output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new IOException($"{Path.GetFileName(program)} {string.Join(' ', arguments)} failed: {output}");
    }
}
