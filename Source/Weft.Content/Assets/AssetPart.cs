using System;
using System.Collections.Generic;
using Weft.Content.FileSystem;

namespace Weft.Content.Assets;

/// <summary>
/// The name of something inside an asset's file, written after a <c>#</c>: <c>res://anims/walk.glb#Walk</c> is the clip <c>Walk</c> of that model file. The file ends at the first <c>#</c> that comes right after the
/// extension of a format that has parts (the models: <c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>, <c>.obj</c>, <c>.dae</c>), so a folder and a clip may have a <c>#</c> in their names; what follows it is the part's name as the file has it, with any character in it
/// (<c>Armature|mixamo.com|Layer0</c>). The UID of a reference to a part is the file's.
/// </summary>
public static class AssetPart
{
    /// <summary>The character between the file and the part.</summary>
    public const char Separator = '#';

    // The table of formats is fixed for the models: they are registered with it.
    private static readonly IReadOnlyList<string> s_extensions = AssetFormats.ExtensionsOfType("model");

    /// <summary>Takes a path apart. False, with the whole path as <paramref name="file"/> and no part, for one that names a file and nothing in it.</summary>
    /// <param name="path">The path.</param>
    /// <param name="file">The path of the file.</param>
    /// <param name="part">The name of the part; it may be empty (<c>walk.glb#</c>).</param>
    public static bool TrySplit(string path, out string file, out string part)
    {
        ArgumentNullException.ThrowIfNull(path);
        for (int at = path.IndexOf(Separator, StringComparison.Ordinal); at >= 0; at = path.IndexOf(Separator, at + 1))
        {
            ReadOnlySpan<char> before = path.AsSpan(0, at);
            foreach (string extension in s_extensions)
            {
                if (before.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    file = path[..at];
                    part = path[(at + 1)..];
                    return true;
                }
            }
        }

        file = path;
        part = "";
        return false;
    }

    /// <summary>The path of the file that <paramref name="path"/> names, or names a part of.</summary>
    public static string FileOf(string path)
    {
        _ = TrySplit(path, out string file, out _);
        return file;
    }

    /// <summary>The path of the part <paramref name="part"/> of <paramref name="file"/>.</summary>
    public static string Join(string file, string part) => file + Separator + part;

    /// <summary><paramref name="path"/> with another file: the same part of it, when it names one.</summary>
    internal static string WithFile(string path, string file) => TrySplit(path, out _, out string part) ? Join(file, part) : file;

    /// <summary>The canonical spelling of <paramref name="path"/> (<see cref="VfsPath.Normalize"/>), the name of a part left as it is.</summary>
    public static string Normalize(string path) => WithFile(path, VfsPath.Normalize(FileOf(path)));
}
