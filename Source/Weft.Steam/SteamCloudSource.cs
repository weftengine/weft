using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.FileSystem;
using Weft.Interop;
using SteamApi = Weft.Native.Steam.Steam;

namespace Weft.Steam;

/// <summary>
/// The player's Steam Cloud files for the game, as a file source (mounted as <c>cloud://</c>): saves written there follow the player to their other machines. Steam keeps the files flat with
/// <c>/</c> in their names, so folders exist only as far as a file's name says. Steam limits the space and the size of a file; a write that Steam refuses throws an <see cref="IOException"/>.
/// Steam keeps the names in lower case and ignores the case of what it is asked for: <c>Saves/Slot1.sav</c> and <c>saves/slot1.sav</c> are one file, and a listing gives the lower-case name.
/// Use <see cref="SteamSystem.CreateCloudSource"/>: when Steam is not running or the player switched the cloud off, it gives a plain folder instead, so a game saves the same way.
/// </summary>
internal sealed unsafe class SteamCloudSource : IFileSource
{
    private readonly SteamSystem _steam;

    internal SteamCloudSource(SteamSystem steam) => _steam = steam;

    public string Description => "Steam Cloud";

    public bool CanWrite => true;

    private Native.Steam.ISteamRemoteStorage* Storage => _steam.Storage;

    /// <summary>The files of a folder and of the folders in it, of all the cloud's files.</summary>
    internal static IEnumerable<string> Under(IEnumerable<string> files, string directory) =>
        directory.Length == 0 ? files : files.Where(name => name.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>What is directly in a folder, of all the cloud's files.</summary>
    internal static void List(IEnumerable<string> files, string directory, List<(string Name, FileKind Kind)> into)
    {
        int start = directory.Length == 0 ? 0 : directory.Length + 1;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in Under(files, directory))
        {
            string rest = name[start..];
            int slash = rest.IndexOf('/', StringComparison.Ordinal);
            string entry = slash < 0 ? rest : rest[..slash];
            if (entry.Length > 0 && seen.Add(entry))
            {
                into.Add((entry, slash < 0 ? FileKind.File : FileKind.Directory));
            }
        }
    }

    private List<string> Files()
    {
        int count = SteamApi.RemoteStorageGetFileCount(Storage);
        var files = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int size;
            string? name = Utf8.FromPointer(SteamApi.RemoteStorageGetFileNameAndSize(Storage, i, &size));
            if (name is not null)
            {
                files.Add(name);
            }
        }

        return files;
    }

    private bool Exists(string path)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(path))
        {
            return path.Length > 0 && SteamApi.RemoteStorageFileExists(Storage, name);
        }
    }

    public FileKind Kind(string path)
    {
        if (path.Length == 0)
        {
            return FileKind.Directory;
        }

        if (Exists(path))
        {
            return FileKind.File;
        }

        return Under(Files(), path).Any() ? FileKind.Directory : FileKind.None;
    }

    public byte[] ReadAllBytes(string path)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(path))
        {
            if (path.Length == 0 || !SteamApi.RemoteStorageFileExists(Storage, name))
            {
                throw new FileNotFoundException($"There is no cloud file '{path}'.", path);
            }

            byte[] bytes = new byte[SteamApi.RemoteStorageGetFileSize(Storage, name)];
            fixed (byte* data = bytes)
            {
                int read = SteamApi.RemoteStorageFileRead(Storage, name, data, bytes.Length);
                if (read != bytes.Length)
                {
                    throw new IOException($"Steam Cloud gave {read} of the {bytes.Length} bytes of '{path}'.");
                }
            }

            return bytes;
        }
    }

    public Stream OpenRead(string path) => new MemoryStream(ReadAllBytes(path), writable: false);

    public void List(string directory, List<(string Name, FileKind Kind)> into) => List(Files(), directory, into);

    public void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(path))
        fixed (byte* data = bytes)
        {
            if (path.Length == 0 || !SteamApi.RemoteStorageFileWrite(Storage, name, data, bytes.Length))
            {
                throw new IOException($"Steam Cloud did not take '{path}' ({bytes.Length} bytes): the file is too big, the name is not allowed, or the space is used up.");
            }
        }
    }

    public void Delete(string path)
    {
        if (Exists(path))
        {
            Remove(path);
            return;
        }

        foreach (string name in Under(Files(), path))
        {
            Remove(name);
        }
    }

    private void Remove(string name)
    {
        fixed (byte* file = Utf8.ToZeroTerminated(name))
        {
            SteamApi.RemoteStorageFileDelete(Storage, file);
        }
    }

    public void CreateDirectory(string path)
    {
        // A cloud folder exists as far as a file in it does: nothing to make.
    }
}
