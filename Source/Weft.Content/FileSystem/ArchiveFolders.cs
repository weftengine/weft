using System;
using System.Collections.Generic;

namespace Weft.Content.FileSystem;

/// <summary>The folders of an archive (a zip, a pack), made from the paths of its entries: what is in each, and that the ones above an entry are there, which an archive need not list.</summary>
internal sealed class ArchiveFolders
{
    private readonly Dictionary<string, Dictionary<string, FileKind>> _folders = new(StringComparer.Ordinal) { [""] = new(StringComparer.Ordinal) };

    /// <summary>Records <paramref name="path"/> in its folder, and the folders above it. A later entry of the same path replaces an earlier one, except that a folder does not replace a file.</summary>
    public void Add(string path, FileKind kind)
    {
        while (path.Length > 0)
        {
            if (kind == FileKind.Directory)
            {
                _folders.TryAdd(path, new Dictionary<string, FileKind>(StringComparer.Ordinal));
            }

            int slash = path.LastIndexOf('/');
            string parent = slash < 0 ? "" : path[..slash];
            string name = path[(slash + 1)..];
            bool isNewFolder = !_folders.TryGetValue(parent, out Dictionary<string, FileKind>? children);
            if (isNewFolder)
            {
                _folders[parent] = children = new Dictionary<string, FileKind>(StringComparer.Ordinal);
            }

            if (kind == FileKind.Directory)
            {
                children!.TryAdd(name, kind);
            }
            else
            {
                children![name] = kind;
            }

            if (!isNewFolder)
            {
                return; // it is in its own folder already
            }

            path = parent;
            kind = FileKind.Directory;
        }
    }

    public bool Contains(string folder) => _folders.ContainsKey(folder);

    /// <summary>Adds what is directly in <paramref name="folder"/> to <paramref name="into"/>.</summary>
    public void List(string folder, List<(string Name, FileKind Kind)> into)
    {
        if (_folders.TryGetValue(folder, out Dictionary<string, FileKind>? children))
        {
            foreach ((string name, FileKind kind) in children)
            {
                into.Add((name, kind));
            }
        }
    }
}
