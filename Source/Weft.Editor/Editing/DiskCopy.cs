using System;
using System.IO;
using System.Text;
using Weft.Content.FileSystem;

namespace Weft.Editor.Editing;

/// <summary>
/// What a file held when an editor read or wrote it last, for the editors that keep a document in memory and write all of it back (a material, a graph): they ask <see cref="IsStale"/> before they write, so that a change made
/// meanwhile by another program, by version control or by the editor itself (a move rewrites references) is never overwritten unseen.
/// </summary>
public sealed class DiskCopy
{
    private byte[]? _bytes;

    /// <summary>Remembers what the file holds now. Call it before the document is read, so that a change between the two is seen as one.</summary>
    public void Read(VirtualFileSystem files, string path) => _bytes = Bytes(files, path);

    /// <summary>Whether the file holds something else than it did, or was made or deleted. A file that cannot be read now has not been seen to change.</summary>
    public bool IsStale(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            byte[]? now = files.FileExists(path) ? files.ReadAllBytes(path) : null;
            return now is null ? _bytes is not null : _bytes is null || !now.AsSpan().SequenceEqual(_bytes);
        }
        catch (Exception e) when (e is IOException or VfsException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>What the file held, or null when there was none.</summary>
    public ReadOnlyMemory<byte>? Contents => _bytes;

    /// <summary>Writes <paramref name="text"/> to the file, and remembers it.</summary>
    public void Write(VirtualFileSystem files, string path, string text)
    {
        ArgumentNullException.ThrowIfNull(files);
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        files.WriteAllBytes(path, bytes);
        _bytes = bytes;
    }

    private static byte[]? Bytes(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            return files.FileExists(path) ? files.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or VfsException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
