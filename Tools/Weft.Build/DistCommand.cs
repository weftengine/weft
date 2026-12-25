using System;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Weft.Build;

/// <summary>
/// <c>./build.sh dist</c>: what a release of the engine has for this platform, <c>Bin/dist/weft-&lt;version&gt;-&lt;rid&gt;.tar.gz</c> (<c>.zip</c> on Windows). It holds the editor with .NET beside it, so .NET does not have to be
/// installed; the NativeAOT runtime that <c>./build.sh aot</c> published, which games are exported with; and the licenses.
/// </summary>
public static class DistCommand
{
    private static readonly string[] s_debugFiles = [".pdb", ".dbg", ".lib", ".exp"];

    /// <summary>Makes the archive.</summary>
    /// <returns>0 when it is made, 1 when it could not be.</returns>
    public static int Run(string root, string[] args)
    {
        if (args.Length != 0)
        {
            Console.Error.WriteLine("Usage: ./build.sh dist");
            return 1;
        }

        try
        {
            Console.WriteLine(Path.GetRelativePath(root, Make(root)));
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("dist: " + e.Message);
            return 1;
        }
    }

    private static string Make(string root)
    {
        string rid = (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "-arm64" : "-x64");
        string runtime = Path.Combine(root, "Bin", "publish", "runtime");
        if (!Directory.Exists(Path.Combine(runtime, "Shaders", "imported")))
        {
            throw new IOException("There is no published runtime with compiled shaders in Bin/publish/runtime: run ./build.sh aot first.");
        }

        string dist = Path.Combine(root, "Bin", "dist");
        if (Directory.Exists(dist))
        {
            Directory.Delete(dist, recursive: true);
        }

        string name = $"weft-{EngineProps.Load(root).Text}-{rid}";
        string folder = Path.Combine(dist, name);
        string editor = Path.Combine(folder, "editor");
        Directory.CreateDirectory(folder);
        Dotnet(root, "publish", "Source/Weft.Editor", "-c", "Release", "-r", rid, "--self-contained", "-o", editor);

        // The same shaders, compiled: the editor starts without compiling them.
        Copy(Path.Combine(runtime, "Shaders"), Path.Combine(editor, "Shaders"), static _ => true);
        Copy(runtime, Path.Combine(folder, "runtime"), static path => !s_debugFiles.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) && !path.Contains(".dSYM", StringComparison.Ordinal));
        Licenses(root, folder, editor, rid);
        File.WriteAllText(Path.Combine(folder, "README.txt"), Readme(name, OperatingSystem.IsWindows()));

        string archive = folder + (OperatingSystem.IsWindows() ? ".zip" : ".tar.gz");
        if (OperatingSystem.IsWindows())
        {
            ZipFile.CreateFromDirectory(folder, archive, CompressionLevel.SmallestSize, includeBaseDirectory: true);
        }
        else
        {
            // tar keeps what may be executed.
            using FileStream file = File.Create(archive);
            using var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
            TarFile.CreateFromDirectory(folder, gzip, includeBaseDirectory: true);
        }

        return archive;
    }

    private static string Readme(string name, bool windows)
    {
        string exe = windows ? ".exe" : "";
        return $"""
            {name}

            editor/Weft.Editor{exe}     the editor: start it, or give it the folder of a game
            runtime/Weft.Runtime{exe}   runs a game (--game <folder>), and is what the editor exports games with
            licenses/                the notices of the libraries that come with the engine

            What your system needs: https://weftengine.github.io/docs/getting-started/download/
            Documentation: https://weftengine.github.io/docs/
            Source: https://github.com/weftengine/weft

            """;
    }

    /// <summary>The engine's license, the notices, the license files of every vendored library, and those of the .NET that is beside the editor.</summary>
    private static void Licenses(string root, string folder, string editor, string rid)
    {
        string licenses = Path.Combine(folder, "licenses");
        Directory.CreateDirectory(licenses);
        File.Copy(Path.Combine(root, "LICENSE"), Path.Combine(folder, "LICENSE"));
        File.Copy(Path.Combine(root, "Legal", "THIRD_PARTY_NOTICES.md"), Path.Combine(licenses, "THIRD_PARTY_NOTICES.md"));
        foreach (string library in Directory.EnumerateDirectories(Path.Combine(root, "ThirdParty")))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(library).Where(IsLicense))
            {
                string target = Path.Combine(licenses, Path.GetFileName(library), Path.GetFileName(entry));
                if (Directory.Exists(entry))
                {
                    Copy(entry, target, static _ => true);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(entry, target);
                }
            }
        }

        using JsonDocument config = JsonDocument.Parse(File.ReadAllText(Path.Combine(editor, "Weft.Editor.runtimeconfig.json")));
        string version = config.RootElement.GetProperty("runtimeOptions").GetProperty("includedFrameworks")[0].GetProperty("version").GetString()!;
        string packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        string pack = Path.Combine(packages, "microsoft.netcore.app.runtime." + rid, version);
        Directory.CreateDirectory(Path.Combine(licenses, "dotnet"));
        foreach (string file in new[] { "LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT" })
        {
            File.Copy(Path.Combine(pack, file), Path.Combine(licenses, "dotnet", file));
        }
    }

    private static bool IsLicense(string path)
    {
        string name = Path.GetFileName(path);
        return name.Contains("license", StringComparison.OrdinalIgnoreCase) || name.StartsWith("COPYING", StringComparison.Ordinal);
    }

    private static void Copy(string from, string to, Func<string, bool> wanted)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(from, file);
            if (wanted(relative))
            {
                string target = Path.Combine(to, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
    }

    private static void Dotnet(string root, params string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = root }) ?? throw new IOException("Could not start dotnet");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException($"dotnet {string.Join(' ', arguments)} failed");
        }
    }
}
