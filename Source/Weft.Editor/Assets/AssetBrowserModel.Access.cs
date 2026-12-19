using System;
using System.IO;
using Weft.Content.FileSystem;
using Weft.Content.Packs;

namespace Weft.Editor.Assets;

/// <summary>
/// Which files the browser can write, and where. The game's own packages (<c>res://packages/id</c>, <c>res://dev_mods/id</c>) are also mounted at <c>mod://id</c>, a read-only view of the folder. A row seen through that
/// view is the same file as the one under <c>res://</c>, which is writable, so the browser writes through that: renaming, moving, deleting and making files work on <c>mod://base_game/main.luau</c> as on
/// <c>res://packages/base_game/main.luau</c>. What stays read-only is what has no writable path: a pack, and the mods the player installs (a zip, a folder under <c>user://</c>), which are not the project's to edit.
/// </summary>
public sealed partial class AssetBrowserModel
{
    /// <summary>
    /// The path under <c>res://</c> of the same file as <paramref name="path"/> (<c>mod://base_game/main.luau</c> is <c>res://packages/base_game/main.luau</c>), when <paramref name="path"/> is in a package that is a folder of
    /// the game and that folder is writable; null otherwise.
    /// </summary>
    public string? WritableAlias(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (Files is not { } files || !path.StartsWith("mod://", StringComparison.Ordinal) || MountOf(files, path) is not { } mount || mount.Source is not VfsSubtreeSource subtree
            || !subtree.Root.StartsWith("res://", StringComparison.Ordinal))
        {
            return null;
        }

        string mapped = Join(subtree.Root, RestOf(mount, path));
        return files.CanWrite(mapped) ? mapped : null;
    }

    /// <summary>The path <paramref name="path"/> is written through: itself when it is writable, its <see cref="WritableAlias"/> when only that is, and itself again when neither is (the write is then refused with the reason) and for a root, which is never renamed or deleted.</summary>
    public string ResolveWritable(string path) => !IsRoot(path) && Files is { } files && !files.CanWrite(path) && WritableAlias(path) is { } alias ? alias : path;

    /// <summary>The path a file at <paramref name="resPath"/> has in a package's view (<c>res://packages/base_game/a.luau</c> is <c>mod://base_game/a.luau</c>), or null when no package is mounted over a folder holding it. The inverse of <see cref="WritableAlias"/>.</summary>
    public string? ViewAlias(string resPath)
    {
        ArgumentNullException.ThrowIfNull(resPath);
        if (Files is not { } files)
        {
            return null;
        }

        for (int i = files.Mounts.Count - 1; i >= 0; i--)
        {
            Mount mount = files.Mounts[i];
            if (mount.Prefix.StartsWith("mod://", StringComparison.Ordinal) && mount.Source is VfsSubtreeSource { Root: var root } && root.StartsWith("res://", StringComparison.Ordinal) && VfsPath.IsUnder(resPath, root) && resPath != root)
            {
                return Join(mount.Prefix, resPath[root.Length..].TrimStart('/'));
            }
        }

        return null;
    }

    /// <summary>Whether the file or folder at <paramref name="path"/> can be written by the browser: its file system takes writes there, or it has a <see cref="WritableAlias"/>.</summary>
    public bool CanWriteAt(string path) => Files is { } files && (files.CanWrite(path) || WritableAlias(path) is not null);

    /// <summary>Why the browser cannot write at <paramref name="path"/> (a sentence for a tooltip), or null when it can.</summary>
    public string? ReadOnlyReason(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (Files is not { } files)
        {
            return "The game has no file system.";
        }

        if (CanWriteAt(path))
        {
            return null;
        }

        if (OwnerOf(path) is { } owner)
        {
            return $"It was made from {VfsPath.FileName(owner)} by the import: it is renamed and deleted with that asset.";
        }

        Mount? mount = MountOf(files, path);
        return mount?.Source switch
        {
            PackSource pack => $"It is read-only: it is in a pack ({pack.Description}). Change the files the pack was made from and pack the game again.",
            VfsSubtreeSource { Root: var root } when !root.StartsWith("res://", StringComparison.Ordinal) =>
                $"It is read-only: it belongs to a mod installed outside the game folder ({root}), and the player's mods are not edited from the project. Copy it into the game's packages to change it.",
            ZipSource zip => $"It is read-only: it is in a zipped mod ({zip.Description}). Unpack it into the game's packages to change it.",
            not null => $"It is read-only: it is in {mount.Source.Description}.",
            null => "It is not in any part of the game that takes writes.",
        };
    }

    /// <summary>
    /// The path in the real file system of the file or folder at <paramref name="path"/> (for the system's file manager), or null when it is not an ordinary folder or file (it is in a pack or an archive, or does not exist).
    /// </summary>
    public string? PhysicalPathOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Files is { } files ? Physical(files, path, 0) : null;
    }

    private static string? Physical(VirtualFileSystem files, string path, int depth)
    {
        if (depth > 8 || !VfsPath.TryParse(path, out string canonical, out _))
        {
            return null;
        }

        if (files.TryGetPhysicalPath(canonical) is { } file)
        {
            return file;
        }

        for (int i = files.Mounts.Count - 1; i >= 0; i--)
        {
            Mount mount = files.Mounts[i];
            if (!IsInMount(mount, canonical))
            {
                continue;
            }

            string rest = RestOf(mount, canonical);
            switch (mount.Source)
            {
                case DirectorySource directory when Directory.Exists(Path.Combine(directory.Root, rest)):
                    return Path.GetFullPath(Path.Combine(directory.Root, rest));
                case VfsSubtreeSource subtree when Physical(files, Join(subtree.Root, rest), depth + 1) is { } inner:
                    return inner;
            }
        }

        return null;
    }

    // The mount that holds the file (the last one that has it), or, for a path that is not there yet, the last one it would be in.
    private static Mount? MountOf(VirtualFileSystem files, string path)
    {
        Mount? fallback = null;
        for (int i = files.Mounts.Count - 1; i >= 0; i--)
        {
            Mount mount = files.Mounts[i];
            if (!IsInMount(mount, path))
            {
                continue;
            }

            if (RestOf(mount, path).Length == 0 || mount.Source.Kind(RestOf(mount, path)) != FileKind.None)
            {
                return mount;
            }

            fallback ??= mount;
        }

        return fallback;
    }

    private static bool IsInMount(Mount mount, string path) => VfsPath.IsUnder(path, mount.Prefix);

    private static string RestOf(Mount mount, string path) => path.Length <= mount.Prefix.Length ? "" : path[mount.Prefix.Length..].TrimStart('/');

    private static string Join(string root, string rest) => rest.Length == 0 ? root : root.EndsWith('/') ? root + rest : root + "/" + rest;
}
