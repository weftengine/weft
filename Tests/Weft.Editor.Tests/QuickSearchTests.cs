using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Editor.Icons;
using Weft.Editor.Search;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What the quick search finds and in which order, without a window.</summary>
public sealed class QuickSearchTests
{
    private readonly List<string> _run = [];
    private readonly List<SearchItem> _items = [];
    private int _asked;

    private QuickSearch Search(params (SearchKind Kind, string Title, string Detail)[] items)
    {
        _items.AddRange(items.Select(i => new SearchItem(i.Kind, i.Title, i.Detail, IconId.Search, () => _run.Add(i.Title))));
        return new QuickSearch(kind =>
        {
            _asked++;
            return _items.Where(i => i.Kind == kind);
        });
    }

    private static string[] Titles(QuickSearch search) => [.. search.Results.Select(r => r.Title)];

    [Theory]
    [InlineData("fox", "Fox", 100)]
    [InlineData("fo", "Fox", 80)]
    [InlineData("run", "fox_run.glb", 60)]
    [InlineData("run", "FoxRun", 60)]
    [InlineData("2", "Lamp2", 60)]
    [InlineData("run", "Prune and run", 60)]
    [InlineData("un", "FoxRun", 40)]
    [InlineData("wa", "arms.wagh", 5)]
    [InlineData("wa", "swan.wagh", 40)]
    [InlineData(".wagh", "arms.wagh", 5)]
    [InlineData("cat", "Fox", -1)]
    public void AWordFitsBestAtTheStartOfATitleOrOfAWordInIt(string word, string title, int score) => Assert.Equal(score, QuickSearch.Score(word, title));

    [Fact]
    public void TheBestFitIsFirstAndOfEqualOnesTheShorter()
    {
        QuickSearch search = Search((SearchKind.Asset, "red_fox.glb", "res://models"), (SearchKind.Asset, "fox_run.glb", "res://anims"), (SearchKind.Entity, "Fox", ""), (SearchKind.Command, "Frame", "View"), (SearchKind.Asset, "fox.glb", "res://models"));
        search.Query = "fox";
        Assert.Equal(["Fox", "fox.glb", "fox_run.glb", "red_fox.glb"], Titles(search));
        Assert.Equal(4, search.Found);
        Assert.Equal(0, search.Highlight);
    }

    [Fact]
    public void EveryWordMustBeInTheTitleOrInWhereItIs()
    {
        QuickSearch search = Search((SearchKind.Asset, "fox.glb", "res://models"), (SearchKind.Asset, "fox.png", "res://textures"), (SearchKind.Asset, "crow.glb", "res://models"));
        search.Query = "fox models";
        Assert.Equal(["fox.glb"], Titles(search));
        search.Query = "models fox";
        Assert.Equal(["fox.glb"], Titles(search));
        search.Query = "fox sounds";
        Assert.Empty(search.Results);
        Assert.Equal(0, search.Found);
    }

    [Fact]
    public void WithNothingTypedTheCommandsComeFirstAndAKindNarrowsIt()
    {
        QuickSearch search = Search((SearchKind.Asset, "fox.glb", ""), (SearchKind.Entity, "Fox", ""), (SearchKind.Command, "Save", "File"));
        search.Refresh();
        Assert.Equal(["Save", "Fox", "fox.glb"], Titles(search));

        search.Kind = SearchKind.Asset;
        Assert.Equal(["fox.glb"], Titles(search));
        search.Query = "fox";
        search.Reset();
        Assert.Equal("", search.Query);
        Assert.Null(search.Kind);
        Assert.Equal(3, search.Results.Count);
    }

    [Fact]
    public void TheHighlightGoesRoundAndStartsAtTheFirstForAnotherText()
    {
        QuickSearch search = Search((SearchKind.Entity, "a1", ""), (SearchKind.Entity, "a2", ""), (SearchKind.Entity, "a3", ""));
        search.Move(1);   // nothing was looked for yet
        Assert.Equal(0, search.Highlight);

        search.Query = "a";
        search.Move(-1);
        Assert.Equal(2, search.Highlight);
        search.Move(1);
        Assert.Equal(0, search.Highlight);
        search.Move(1);
        search.Results[search.Highlight].Run();
        Assert.Equal(["a2"], _run);
        search.Query = "a3";
        Assert.Equal(0, search.Highlight);
    }

    [Fact]
    public void ALongListIsCutAndSaysHowManyThereAre()
    {
        QuickSearch search = Search([.. Enumerable.Range(0, 500).Select(i => (SearchKind.Entity, $"tree {i}", ""))]);
        search.Query = "tree";
        Assert.Equal(QuickSearch.MaxResults, search.Results.Count);
        Assert.Equal(500, search.Found);
    }

    [Fact]
    public void WhatIsListedLateIsFoundWithoutTypingAgain()
    {
        var items = new List<SearchItem> { Item("fox_a"), Item("fox_b") };
        int version = 1;
        var search = new QuickSearch(kind => kind == SearchKind.Asset ? items : [], () => version) { Query = "fox" };
        search.Move(1);
        items.Insert(0, Item("fox"));
        search.Update();
        Assert.Equal(2, search.Results.Count);   // nothing says that there is more

        version++;
        search.Update();
        Assert.Equal(["fox", "fox_a", "fox_b"], Titles(search));
        Assert.Equal("fox_b", search.Results[search.Highlight].Title);

        static SearchItem Item(string title) => new(SearchKind.Asset, title, "", IconId.Search, () => { });
    }

    [Fact]
    public void TheListsAreReadOnlyWhenTheTextOrTheKindChanges()
    {
        QuickSearch search = Search((SearchKind.Entity, "Fox", ""));
        search.Query = "f";
        int asked = _asked;
        search.Query = "f";
        search.Kind = null;
        search.Move(1);
        Assert.Equal(asked, _asked);
    }
}
