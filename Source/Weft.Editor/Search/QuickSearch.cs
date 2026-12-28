using System;
using System.Collections.Generic;
using Weft.Editor.Icons;

namespace Weft.Editor.Search;

/// <summary>What a <see cref="SearchItem"/> is.</summary>
public enum SearchKind
{
    /// <summary>An entity of the scene: selected and framed.</summary>
    Entity,

    /// <summary>A file of the project: shown in the asset browser and opened.</summary>
    Asset,

    /// <summary>Something the editor does.</summary>
    Command,
}

/// <summary>One thing the quick search can find.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Title">Its name, which is what is searched first.</param>
/// <param name="Detail">Where it is: the folder of a file, the menu of a command. Searched too, for less.</param>
/// <param name="Icon">Its icon.</param>
/// <param name="Run">What choosing it does.</param>
/// <param name="Shortcut">The keys that do the same, or null.</param>
public sealed record SearchItem(SearchKind Kind, string Title, string Detail, IconId Icon, Action Run, string? Shortcut = null);

/// <summary>
/// The quick search over the entities of the scene, the files of the project and the commands of the editor: what is searched for, what was found, best first, and which result is highlighted. It has no interface of its own
/// (<see cref="Panels.QuickSearchWindow"/> draws it) and looks for results only when the text or the kind changes.
/// </summary>
/// <param name="source">Lists the things of a kind there are now.</param>
/// <param name="version">A number that changes when there may be other things (the files of a project are listed beside the editor, which takes a moment); null when they stay as they are while a person searches.</param>
public sealed class QuickSearch(Func<SearchKind, IEnumerable<SearchItem>> source, Func<int>? version = null)
{
    /// <summary>How many results are kept: a list longer than that is not read, the text is made longer.</summary>
    public const int MaxResults = 200;

    private readonly List<SearchItem> _results = [];
    private string _query = "";
    private SearchKind? _kind;
    private int _version;

    /// <summary>The results, best first, at most <see cref="MaxResults"/>.</summary>
    public IReadOnlyList<SearchItem> Results => _results;

    /// <summary>How many there are, with those that were not kept.</summary>
    public int Found { get; private set; }

    /// <summary>The highlighted result: what Enter chooses. 0 when there is none.</summary>
    public int Highlight { get; private set; }

    /// <summary>What is searched for: words that must all be in the title or the detail. Setting another text searches again.</summary>
    public string Query
    {
        get => _query;
        set
        {
            if (_query != value)
            {
                _query = value;
                Refresh();
            }
        }
    }

    /// <summary>The kind that is looked for; null for all of them.</summary>
    public SearchKind? Kind
    {
        get => _kind;
        set
        {
            if (_kind != value)
            {
                _kind = value;
                Refresh();
            }
        }
    }

    /// <summary>Starts afresh: no text, every kind.</summary>
    public void Reset()
    {
        _query = "";
        _kind = null;
        Refresh();
    }

    /// <summary>Moves the highlight by <paramref name="by"/> results, from the last to the first and back.</summary>
    public void Move(int by)
    {
        if (_results.Count > 0)
        {
            Highlight = (((Highlight + by) % _results.Count) + _results.Count) % _results.Count;
        }
    }

    /// <summary>Searches again when there may be other things than before; what was highlighted stays so. Call it every frame while the search is shown.</summary>
    public void Update()
    {
        if (version is null || version() == _version)
        {
            return;
        }

        SearchItem? lit = Highlight < _results.Count ? _results[Highlight] : null;
        bool moved = Highlight > 0;
        Refresh();
        if (moved && lit is not null)
        {
            Highlight = Math.Max(0, _results.FindIndex(r => r.Kind == lit.Kind && r.Title == lit.Title && r.Detail == lit.Detail));
        }
    }

    /// <summary>Searches again.</summary>
    public void Refresh()
    {
        _version = version?.Invoke() ?? 0;
        string[] words = _query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var found = new List<(int Score, int Order, SearchItem Item)>();
        // With nothing typed the commands come first: they are few, and the way to learn what there is.
        ReadOnlySpan<SearchKind> kinds = words.Length == 0 ? [SearchKind.Command, SearchKind.Entity, SearchKind.Asset] : [SearchKind.Entity, SearchKind.Asset, SearchKind.Command];
        int order = 0;
        foreach (SearchKind kind in kinds)
        {
            if (_kind is { } only && only != kind)
            {
                continue;
            }

            foreach (SearchItem item in source(kind))
            {
                int score = Score(words, item);
                if (score >= 0)
                {
                    found.Add((score, order++, item));
                }
            }
        }

        if (words.Length > 0)
        {
            found.Sort(static (a, b) =>
            {
                int by = b.Score.CompareTo(a.Score);
                by = by != 0 ? by : a.Item.Title.Length.CompareTo(b.Item.Title.Length);
                return by != 0 ? by : a.Order.CompareTo(b.Order);
            });
        }

        _results.Clear();
        foreach ((int _, int _, SearchItem item) in found)
        {
            if (_results.Count == MaxResults)
            {
                break;
            }

            _results.Add(item);
        }

        Found = found.Count;
        Highlight = 0;
    }

    /// <summary>How well <paramref name="item"/> fits: the sum over the words, or -1 when one of them is nowhere in it.</summary>
    internal static int Score(ReadOnlySpan<string> words, SearchItem item)
    {
        int total = 0;
        foreach (string word in words)
        {
            int score = Score(word, item.Title);
            if (score < 0)
            {
                score = item.Detail.Contains(word, StringComparison.OrdinalIgnoreCase) ? 10 : -1;
            }

            if (score < 0)
            {
                return -1;
            }

            total += score;
        }

        return total;
    }

    /// <summary>How well a word fits a title: the whole of it, its start, the start of a word in it (<c>run</c> in <c>fox_run</c> and <c>FoxRun</c>), anywhere in it, only its extension; -1 when it is not there.</summary>
    internal static int Score(string word, string title)
    {
        int at = title.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return -1;
        }

        if (at == 0)
        {
            return title.Length == word.Length ? 100 : 80;
        }

        int dot = title.LastIndexOf('.');
        if (dot > 0 && at >= dot)
        {
            return 5;
        }

        for (; at >= 0; at = at + 1 < title.Length ? title.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase) : -1)
        {
            char before = title[at - 1];
            if ((dot <= 0 || at < dot) && (!char.IsLetterOrDigit(before) || (char.IsUpper(title[at]) && !char.IsUpper(before)) || (char.IsDigit(title[at]) && !char.IsDigit(before))))
            {
                return 60;
            }
        }

        return 40;
    }
}
