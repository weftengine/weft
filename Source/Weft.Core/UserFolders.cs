using System;
using System.IO;

namespace Weft.Core;

/// <summary>
/// Where the files that belong to the person at the machine go. <see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/> answers with an empty text for a folder that does not exist yet (a fresh account, or
/// <c>XDG_DATA_HOME</c> naming a folder nobody made), and a path built on it is relative to whatever folder the program was started in. Ask here instead: the answer is always a full path, whether or not the
/// folder exists (what writes there makes it).
/// </summary>
public static class UserFolders
{
    /// <summary>The local application data folder (<c>~/.local/share</c> or <c>XDG_DATA_HOME</c> on Linux, <c>AppData/Local</c> on Windows, <c>~/Library/Application Support</c> on macOS).</summary>
    /// <exception cref="IOException">The system names no such folder (there is no home folder, or it is not a full path).</exception>
    public static string LocalApplicationData => TryGetLocalApplicationData(out string folder)
        ? folder
        : throw new IOException("There is no folder for the user's files: the system names no local application data folder (check HOME and XDG_DATA_HOME).");

    /// <summary><see cref="LocalApplicationData"/> for what can do without it (a cache, a report): false when the system names no such folder, and then nothing is to be written.</summary>
    public static bool TryGetLocalApplicationData(out string folder)
    {
        folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return IsUsable(folder);
    }

    /// <summary>A folder that a path can be built on without depending on the current folder: not empty, and a full path.</summary>
    internal static bool IsUsable(string folder) => Path.IsPathFullyQualified(folder);
}
