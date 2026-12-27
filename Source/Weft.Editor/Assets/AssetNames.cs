using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;

namespace Weft.Editor.Assets;

/// <summary>What the editor checks about the name a file or folder is given, beyond what the file system of this machine checks.</summary>
public static class AssetNames
{
    /// <summary>The longest name one file may have on the file systems games are made on, in bytes of UTF-8 (a name that is longer is refused by NTFS, ext4 and APFS).</summary>
    public const int MaxNameBytes = 255;

    /// <summary>The longest full path Windows accepts without the long-path opt-in, in characters.</summary>
    public const int MaxWindowsPath = 259;

    /// <summary>
    /// A sibling of <paramref name="name"/> in <paramref name="directory"/> that a file system which ignores case, or the Unicode form of an accent, would take for the same name: its spelling, or null when there is none.
    /// The names are compared in Unicode normalization form C and without regard to case, so that a project that is made on Linux (where <c>a.png</c> and <c>A.png</c> are two files) can be checked out on
    /// Windows and macOS (where they are one). The entry <paramref name="except"/> (the file being renamed, with its <c>.wimp</c>) is not a sibling of itself. A <c>.wimp</c> next to the name counts too.
    /// </summary>
    /// <param name="files">The game's files.</param>
    /// <param name="directory">The folder the name would be in.</param>
    /// <param name="name">The name.</param>
    /// <param name="except">The path of the file that is being renamed or moved, or null.</param>
    public static string? SiblingClash(VirtualFileSystem files, string directory, string name, string? except = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(name);
        string wanted = Fold(name);
        string wantedSidecar = Fold(name + ImportSidecar.Suffix);
        string? own = except is null ? null : except + ImportSidecar.Suffix;
        try
        {
            foreach (string entry in files.EnumerateFiles(directory).Concat(files.EnumerateDirectories(directory)))
            {
                string path = entry.TrimEnd('/');
                if (path == except || path == own)
                {
                    continue;
                }

                string listed = VfsPath.FileName(path);
                string folded = Fold(listed);
                if (folded == wanted || folded == wantedSidecar)
                {
                    return listed;
                }
            }
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or VfsException)
        {
            return null;
        }

        return null;
    }

    /// <summary>The sentence that says why <paramref name="listed"/> and <paramref name="name"/> cannot both be in a folder.</summary>
    public static string ClashMessage(string name, string listed, string directory) =>
        listed == name
            ? $"{name} is already in {directory}: choose another name, or move or delete that one first."
            : $"{name} is too close to {listed}, which is in {directory}: a file system that ignores case or accents (Windows, macOS) would take them for one file, and a project that holds both could not be checked out there.";

    /// <summary>What is wrong with the length of <paramref name="name"/> as a file name (its <c>.wimp</c> settings need five characters more), or null.</summary>
    public static string? LengthProblem(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Encoding.UTF8.GetByteCount(name + ImportSidecar.Suffix) > MaxNameBytes
            ? $"The name is too long: with its {ImportSidecar.Suffix} settings it must stay under {MaxNameBytes} bytes."
            : null;
    }

    /// <summary>What is wrong with the length of the full path of the file that <paramref name="virtualPath"/> becomes under <paramref name="gameFolder"/> on Windows (260 characters, with the <c>.wimp</c>), or null; nothing is checked elsewhere.</summary>
    public static string? PathLengthProblem(string gameFolder, string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);
        ArgumentNullException.ThrowIfNull(virtualPath);
        if (!OperatingSystem.IsWindows() || !virtualPath.StartsWith("res://", StringComparison.Ordinal))
        {
            return null;
        }

        string physical = Path.Combine(gameFolder, virtualPath["res://".Length..].Replace('/', Path.DirectorySeparatorChar)) + ImportSidecar.Suffix;
        return physical.Length > MaxWindowsPath ? $"The path would be {physical.Length} characters long: Windows refuses more than {MaxWindowsPath + 1}. Use a shorter name or a shallower folder." : null;
    }

    /// <summary>The form two names have in common when a file system may take them for one (see <see cref="SiblingClash"/>).</summary>
    internal static string Fold(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();
}
