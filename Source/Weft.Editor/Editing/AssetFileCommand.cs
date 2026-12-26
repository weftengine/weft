using System;
using System.IO;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Host.Editing;

namespace Weft.Editor.Editing;

/// <summary>
/// An edit of an asset file that was written at once (a material in the inspector): the whole file before and after it. Undo and redo write the file only while it still holds what the edit left there: a change made since by
/// something else stays, and the step does nothing but say so in the log.
/// </summary>
/// <param name="project">The project the file belongs to.</param>
/// <param name="path">The file (a virtual path).</param>
/// <param name="before">What the file held before the edit.</param>
/// <param name="after">What the edit wrote; the file holds it already when the command is executed the first time.</param>
public sealed class AssetFileCommand(EditorProject project, string path, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after) : IEditCommand
{
    private bool _written = true;

    /// <inheritdoc />
    public string Name => $"Edit {VfsPath.FileName(path)}";

    /// <inheritdoc />
    public void Apply()
    {
        if (_written)
        {
            _written = false;
            return;
        }

        Replace(before, after);
    }

    /// <inheritdoc />
    public void Undo() => Replace(after, before);

    /// <inheritdoc />
    public bool TryMerge(IEditCommand following) => false;

    private void Replace(ReadOnlyMemory<byte> expected, ReadOnlyMemory<byte> bytes)
    {
        VirtualFileSystem files = project.Session.World.Files!;
        try
        {
            if (!files.FileExists(path) || !files.ReadAllBytes(path).AsSpan().SequenceEqual(expected.Span))
            {
                Log.Warn("Editor", $"{Name}: the file changed since, so it was left as it is.");
                return;
            }

            files.WriteAllBytes(path, bytes.Span);
            project.NotifyAssetsChanged();
            if (AssetFormats.Material.Matches(path))
            {
                project.Session.Materials.Reload(path);
            }
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            Log.Error("Editor", $"{Name}: {e.Message}");
        }
    }
}
