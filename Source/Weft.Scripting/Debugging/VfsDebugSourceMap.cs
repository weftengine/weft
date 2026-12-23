using System.IO;
using Weft.Content.FileSystem;

namespace Weft.Scripting.Debugging;

/// <summary>The map for scripts loaded from the content file system: <c>mod://core/main.luau</c> is the file a folder source holds it in; one from a pack or an archive has no file and is read from the file system.</summary>
public sealed class VfsDebugSourceMap(VirtualFileSystem files) : IDebugSourceMap
{
    /// <inheritdoc/>
    public string? ToFilePath(string scriptPath) => files.TryGetPhysicalPath(scriptPath) is { } path ? Path.GetFullPath(path).Replace('\\', '/') : null;

    /// <inheritdoc/>
    public string? ReadText(string scriptPath)
    {
        try
        {
            return files.ReadAllText(scriptPath);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
