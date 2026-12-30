using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Weft.Build;

/// <summary>
/// The license texts that travel with the engine's binaries: <c>licenses/</c> in the published runtime (<c>./build.sh aot</c>), which an export copies into every game, and in the archive of a release. Each file is named here and
/// not looked for by its name: a library keeps its text where it likes, and one that is not found would be left out silently. A test compares the list with <c>ThirdParty/</c>.
/// </summary>
public static class LicenseFiles
{
    /// <summary>The files and folders to copy, by the folder of <c>licenses/</c> they go to and the folder of the repository they are in.</summary>
    public static IReadOnlyList<(string Name, string From, string[] Files)> All { get; } =
    [
        ("", "Legal", ["THIRD_PARTY_NOTICES.md"]),
        ("weft", "", ["LICENSE", "NOTICE"]),
        ("inter", "Source/Weft.UI/Fonts", ["Inter-LICENSE.txt"]),
        Library("cgltf", "LICENSE.txt"),
        Library("cimgui", "LICENSE.txt", "imgui/LICENSE.txt"),
        Library("dr_libs", "LICENSE.txt"),
        Library("flecs", "LICENSE.txt"),
        Library("freetype", "LICENSE.TXT", "docs/FTL.TXT"),
        Library("gns", "LICENSE"),
        Library("imguizmo", "LICENSE"),
        Library("imnodes", "LICENSE.md"),
        Library("imath", "LICENSE.md"),
        Library("implot", "LICENSE"),
        Library("jolt", "LICENSE"),
        Library("ktx", "LICENSE.md", "LICENSES", "external/dfdutils/LICENSE.adoc"),
        Library("lexbor", "LICENSE", "NOTICE"),
        Library("luau", "LICENSE.txt", "lua_LICENSE.txt"),
        Library("meshoptimizer", "LICENSE.md"),
        Library("openal-soft", "COPYING", "LICENSE-pffft"),
        Library("openexr", "LICENSE.md", "PATENTS", "external/deflate/COPYING", "external/OpenJPH/LICENSE"),
        Library("quickjs", "LICENSE"),
        Library("recastnavigation", "License.txt"),
        Library("rmlui", "LICENSE.txt", "Include/RmlUi/Core/Containers/LICENSE.txt", "Source/Debugger/LICENSE.txt"),
        Library("sdl", "LICENSE.txt"),
        Library("slang", "LICENSE", "LICENSES", "third-party-notices"),
        Library("stb", "LICENSE.txt"),
        Library("tracy", "LICENSE"),
        Library("ufbx", "LICENSE.txt"),
        Library("vhacd", "LICENSE"),
        Library("vma", "LICENSE.txt"),
        Library("vulkan", "LICENSE.md", "LICENSES"),
        Library("zstd", "LICENSE"),
    ];

    private static (string Name, string From, string[] Files) Library(string name, params string[] files) => (name, "ThirdParty/" + name, files);

    /// <summary>Writes them all into <paramref name="folder"/>, and those of .NET (<c>dotnet/</c>) from <paramref name="package"/>, the NuGet package of the .NET that is in the binaries.</summary>
    /// <exception cref="IOException">One of them is not there.</exception>
    public static void Write(string root, string folder, string package)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        foreach ((string name, string from, string[] files) in All)
        {
            foreach (string file in files)
            {
                Copy(Path.Combine(root, from, file), Path.Combine(folder, name, file));
            }
        }

        foreach (string file in new[] { "LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT" })
        {
            Copy(Path.Combine(package, file), Path.Combine(folder, "dotnet", file));
        }
    }

    /// <summary>The folder of a restored NuGet package of .NET for this platform.</summary>
    /// <param name="name">The package without its platform, such as <c>microsoft.netcore.app.runtime</c>.</param>
    /// <param name="version">Its version.</param>
    public static string DotnetPackage(string name, string version)
    {
        string packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        return Path.Combine(packages, name + "." + Rid, version);
    }

    /// <summary>The platform this program runs on, the one that <c>aot</c> and <c>dist</c> publish for.</summary>
    public static string Rid { get; } =
        (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "-arm64" : "-x64");

    private static void Copy(string from, string to)
    {
        if (!Directory.Exists(from))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
            return;
        }

        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
        }
    }
}
