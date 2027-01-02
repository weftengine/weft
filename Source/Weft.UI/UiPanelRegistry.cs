using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content.FileSystem;
using Weft.Content.Import;

namespace Weft.UI;

internal sealed class UiPanelRegistry(UiSystem ui, VirtualFileSystem files, ContentLoader content)
{
    private readonly Dictionary<string, uint> _panelIds = new(StringComparer.Ordinal);
    private readonly List<string> _panelPaths = [];

    public uint LoadPanel(string path)
    {
        string canonical = VfsPath.Normalize(content.ResolveAssetPath(path));
        ui.EnsureCallerCanRead(canonical);
        if (_panelIds.TryGetValue(canonical, out uint id))
        {
            return id;
        }

        if (!files.FileExists(canonical))
        {
            throw new FileNotFoundException($"There is no document at {path}.");
        }

        _panelPaths.Add(canonical);
        id = (uint)_panelPaths.Count;
        _panelIds[canonical] = id;
        return id;
    }

    public string? PanelPathOf(uint id) => id > 0 && id <= _panelPaths.Count ? _panelPaths[(int)id - 1] : null;
}
