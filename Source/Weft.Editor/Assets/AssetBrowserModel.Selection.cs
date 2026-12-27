using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.FileSystem;

namespace Weft.Editor.Assets;

public sealed partial class AssetBrowserModel
{
    private readonly PathSelection _selected = new();
    private string? _active;
    private string? _anchor;

    /// <summary>The selected rows (paths), in the order they were selected. A row that is no longer listed (deleted, filtered out) is not in it.</summary>
    public IReadOnlyList<string> Selected
    {
        get
        {
            Refresh();
            return _selected.InOrder;
        }
    }

    /// <summary>The row that was clicked last, or the last one selected: the one the inspector will show; null when nothing is selected.</summary>
    public string? Active
    {
        get
        {
            Refresh();
            return _active;
        }
    }

    /// <summary>Whether the row at <paramref name="path"/> is selected.</summary>
    public bool IsSelected(string path)
    {
        Refresh();
        return _selected.Contains(path);
    }

    /// <summary>
    /// A click on a row, the way a file manager does it: a plain click selects only that row, Ctrl toggles it, Shift selects from the row clicked before (the anchor) to this one in the order shown, and Ctrl+Shift adds that
    /// range to what is selected. A click on a row that is not listed does nothing.
    /// </summary>
    public void Click(string path, bool ctrl = false, bool shift = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        IReadOnlyList<BrowserEntry> rows = Entries;
        int at = IndexOf(rows, path);
        if (at < 0)
        {
            return;
        }

        int anchor = _anchor is null ? -1 : IndexOf(rows, _anchor);
        if (shift && anchor >= 0)
        {
            IEnumerable<string> range = rows.Skip(Math.Min(anchor, at)).Take(Math.Abs(at - anchor) + 1).Select(r => r.Path);
            if (!ctrl)
            {
                _selected.Clear();
            }

            foreach (string item in range)
            {
                _selected.Add(item);
            }

            _active = path;      // the anchor stays: another Shift click extends from the same place
        }
        else if (ctrl)
        {
            if (!_selected.Remove(path))
            {
                _selected.Add(path);
                _active = path;
            }
            else if (_active == path)
            {
                _active = _selected.Last;
            }

            _anchor = path;
        }
        else
        {
            _selected.Clear();
            _selected.Add(path);
            _active = _anchor = path;
        }

        Version++;
        SelectionChanged?.Invoke();
    }

    /// <summary>Selects exactly <paramref name="paths"/> (the ones that are listed), the last of them active.</summary>
    public void Select(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        HashSet<string> listed = [.. Entries.Select(e => e.Path)];
        _selected.Clear();
        foreach (string path in paths.Where(listed.Contains))
        {
            _selected.Add(path);
        }

        _active = _anchor = _selected.Last;
        Version++;
        SelectionChanged?.Invoke();
    }

    /// <summary>Selects every row that is listed.</summary>
    public void SelectAll() => Select(Entries.Select(e => e.Path));

    /// <summary>Selects nothing.</summary>
    public void ClearSelection()
    {
        if (_selected.Count == 0 && _active is null)
        {
            return;
        }

        _selected.Clear();
        _active = _anchor = null;
        Version++;
        SelectionChanged?.Invoke();
    }

    /// <summary>The selected paths without the ones inside another selected folder: what an operation on a selection acts on.</summary>
    public IReadOnlyList<string> TopLevel() => TopLevelOf(Selected);

    /// <summary><paramref name="paths"/> without duplicates and without the ones inside another of them (a folder), in the order given.</summary>
    public static IReadOnlyList<string> TopLevelOf(IEnumerable<string> paths)
    {
        var distinct = new PathSelection();
        foreach (string path in paths)
        {
            distinct.Add(path.TrimEnd('/') is { Length: > 0 } trimmed && !path.EndsWith("://", StringComparison.Ordinal) ? trimmed : path);
        }

        return [.. distinct.InOrder.Where(p => !IsInsideOne(p, distinct))];
    }

    // Asked of the folders above the path, of which there are few, and not of every path there is.
    private static bool IsInsideOne(string path, PathSelection folders)
    {
        for (string? folder = VfsPath.ParentOf(path); folder is not null; folder = VfsPath.ParentOf(folder))
        {
            if (folders.Contains(folder))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Paths in the order they were added, each once, that can also be asked whether one is among them.</summary>
    private sealed class PathSelection
    {
        private readonly List<string> _order = [];
        private readonly HashSet<string> _set = new(StringComparer.Ordinal);

        public IReadOnlyList<string> InOrder => _order;

        public int Count => _order.Count;

        public string? Last => _order.Count > 0 ? _order[^1] : null;

        public bool Contains(string path) => _set.Contains(path);

        public void Add(string path)
        {
            if (_set.Add(path))
            {
                _order.Add(path);
            }
        }

        public bool Remove(string path) => _set.Remove(path) && _order.Remove(path);

        /// <summary>Leaves only the paths in <paramref name="present"/>; true when one went.</summary>
        public bool Keep(HashSet<string> present)
        {
            _set.IntersectWith(present);
            return _order.RemoveAll(p => !_set.Contains(p)) > 0;
        }

        public void Clear()
        {
            _order.Clear();
            _set.Clear();
        }
    }

    private static int IndexOf(IReadOnlyList<BrowserEntry> rows, string path)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Path == path)
            {
                return i;
            }
        }

        return -1;
    }
}
