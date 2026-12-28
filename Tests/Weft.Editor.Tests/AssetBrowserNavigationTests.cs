using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Import;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>
/// The redesigned Assets panel's model: the history of folders, files made at once and renamed on their tile, the date sort, the sentences the panel shows, where a file is on disk, and how a name is laid out on a tile.
/// </summary>
[Collection("editor")]
public sealed class AssetBrowserNavigationTests
{
    private static string Game(ProjectRig rig) => Path.Combine(rig.Root, "game");

    [Fact]
    public void BackAndForwardWalkTheFoldersLikeABrowser()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a/x.txt", "x");
        rig.Write("game/b/y.txt", "y");
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.False(browser.CanGoBack);
        Assert.False(browser.GoBack());

        Assert.True(browser.Navigate("res://a"));
        Assert.True(browser.Navigate("res://b"));
        Assert.True(browser.CanGoBack);
        Assert.False(browser.CanGoForward);

        Assert.True(browser.GoBack());
        Assert.Equal("res://a", browser.Folder);
        Assert.True(browser.GoBack());
        Assert.Equal("res://", browser.Folder);
        Assert.False(browser.CanGoBack);
        Assert.True(browser.GoForward());
        Assert.Equal("res://a", browser.Folder);
        Assert.True(browser.CanGoForward);

        // Going somewhere new drops what could be come forward to.
        Assert.True(browser.Navigate("res://b"));
        Assert.False(browser.CanGoForward);
        Assert.True(browser.GoBack());
        Assert.Equal("res://a", browser.Folder);
    }

    [Fact]
    public void BackSkipsAFolderThatIsGone()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a/x.txt", "x");
        rig.Write("game/b/y.txt", "y");
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.True(browser.Navigate("res://a"));
        Assert.True(browser.Navigate("res://b"));
        Directory.Delete(Path.Combine(Game(rig), "a"), true);
        browser.Invalidate();

        Assert.True(browser.GoBack());
        Assert.Equal("res://", browser.Folder);
        Assert.False(browser.GoBack());
    }

    [Fact]
    public void AFileOfAnotherFolderIsShownAndOpensWhateverTheBrowserIsNarrowedTo()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/body.wskl", "<skeleton/>");
        rig.Write("game/models/car.txt", "x");
        AssetBrowserModel browser = rig.Project.Browser;
        string opened = "";
        var handlers = new OpenHandlers { OpenSkeleton = path => opened = path };
        Assert.Equal(OpenOutcome.Nothing, browser.Open("res://models/body.wskl", handlers));     // not in the folder shown

        Assert.True(browser.Reveal("res://models/body.wskl"));
        Assert.Equal("res://models", browser.Folder);
        Assert.Equal(OpenOutcome.OpenedSkeleton, browser.Open("res://models/body.wskl", handlers));
        Assert.Equal("res://models/body.wskl", opened);

        browser.Filter = "car";
        browser.Kind = BrowserKind.Textures;
        Assert.True(browser.Reveal("res://models/body.wskl"));
        Assert.Equal("", browser.Filter);
        Assert.Null(browser.Kind);
        Assert.Equal(["res://models/body.wskl"], browser.Selected);
    }

    [Fact]
    public void ANameTypedWhileAnImportRunsIsGivenWhenItHasEnded()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.Equal("res://New Material.wmat", browser.Create(AssetTemplates.Find("material")!));
        browser.CancelPrompt();
        rig.Write("game/gone.txt", "x");
        browser.Invalidate();

        Assert.True(rig.Project.ImportGate.TryEnter());       // the editor imports what was just made
        try
        {
            Assert.True(browser.BeginRename("res://New Material.wmat"));
            browser.Prompt!.Text = "steel";
            Assert.True(browser.AcceptRename());
            Assert.Null(browser.Prompt);
            Assert.True(browser.BeginRename("res://gone.txt"));
            browser.Prompt!.Text = "other";
            Assert.True(browser.AcceptRename());
            browser.Tick(1);
            Assert.Equal(2, browser.WaitingRenames);
            Assert.Contains("when the import has ended", browser.Notice, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(Game(rig), "New Material.wmat")));
        }
        finally
        {
            rig.Project.ImportGate.Exit();
        }

        File.Delete(Path.Combine(Game(rig), "gone.txt"));
        browser.Tick(2);
        Assert.Equal(0, browser.WaitingRenames);
        Assert.True(File.Exists(Path.Combine(Game(rig), "steel.wmat")));
        Assert.False(File.Exists(Path.Combine(Game(rig), "New Material.wmat")));
        Assert.Contains("gone.txt is not there any more", browser.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewFileIsMadeAtOnceSelectedAndOpenForRenaming()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        AssetTemplate material = AssetTemplates.Find("material")!;

        string? first = browser.Create(material);
        Assert.Equal("res://New Material.wmat", first);
        Assert.True(File.Exists(Path.Combine(Game(rig), "New Material.wmat")));
        Assert.Equal([first!], browser.Selected);
        Assert.Equal(first, browser.TakeReveal());
        NamePrompt prompt = Assert.IsType<NamePrompt>(browser.Prompt);
        Assert.Equal(PromptKind.Rename, prompt.Kind);
        Assert.Equal(first, prompt.Source);
        Assert.Equal("New Material", prompt.Text);

        // Escape keeps the default name: the file is there.
        browser.CancelPrompt();
        Assert.Null(browser.Prompt);
        Assert.True(File.Exists(Path.Combine(Game(rig), "New Material.wmat")));

        // The next one gets a number, and typing a name renames it.
        string? second = browser.Create(material);
        Assert.Equal("res://New Material 2.wmat", second);
        browser.Prompt!.Text = "steel";
        Assert.True(browser.AcceptRename());
        Assert.True(File.Exists(Path.Combine(Game(rig), "steel.wmat")));
        Assert.False(File.Exists(Path.Combine(Game(rig), "New Material 2.wmat")));
    }

    [Fact]
    public void ANewFolderIsMadeAtOnceAndIsRenamedOnItsTile()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.Equal("res://New Folder", browser.CreateFolder());
        Assert.Equal("res://New Folder 2", browser.CreateFolder());
        Assert.True(Directory.Exists(Path.Combine(Game(rig), "New Folder 2")));
        Assert.Equal(PromptKind.Rename, browser.Prompt!.Kind);
        Assert.Equal(["res://New Folder 2"], browser.Selected);
    }

    [Fact]
    public void NothingIsMadeWhereNothingCanBeWritten()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        string outside = Path.Combine(rig.Root, "outside");
        Directory.CreateDirectory(outside);
        rig.Project.Session.Files!.Mount("mod://ext", new Weft.Content.FileSystem.DirectorySource(outside));
        Assert.True(browser.Navigate("mod://ext"));

        Assert.Null(browser.CreateFolder());
        Assert.Null(browser.Create(AssetTemplates.Find("material")!));
        Assert.Null(browser.Prompt);
        Assert.Contains("read-only", browser.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void ARowOfAGamePackageIsRenamedThroughItsFolder()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.True(browser.Navigate("mod://scene"));
        rig.Write("game/packages/scene/old.txt", "t");
        browser.Invalidate();

        Assert.True(browser.BeginRename("mod://scene/old.txt"));
        browser.Prompt!.Text = "new";
        Assert.True(browser.AcceptRename());
        if (browser.PendingMove is not null)
        {
            Assert.NotNull(browser.ConfirmMove());
        }

        Assert.True(File.Exists(Path.Combine(Game(rig), "packages", "scene", "new.txt")));
        Assert.False(File.Exists(Path.Combine(Game(rig), "packages", "scene", "old.txt")));
    }

    [Fact]
    public void TheDateSortPutsTheNewestFirstAndReverses()
    {
        using var rig = new ProjectRig();
        string old = rig.Write("game/old.txt", "o");
        string mid = rig.Write("game/mid.txt", "m");
        string fresh = rig.Write("game/fresh.txt", "f");
        File.SetLastWriteTimeUtc(old, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(mid, new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(fresh, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        AssetBrowserModel browser = rig.Project.Browser;

        browser.Sort = BrowserSort.Date;
        Assert.Equal(["fresh.txt", "mid.txt", "old.txt"], browser.Entries.Where(e => !e.IsFolder).Select(e => e.Name));
        Assert.Equal(2024, browser.Entries.First(e => e.Name == "fresh.txt").Modified.ToUniversalTime().Year);
        browser.Descending = true;
        Assert.Equal(["old.txt", "mid.txt", "fresh.txt"], browser.Entries.Where(e => !e.IsFolder).Select(e => e.Name));
    }

    [Fact]
    public void TheFooterAndTheStatusDotSpeakInSentences()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        rig.Write("game/b.txt", "b");
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.Equal("3 items", browser.Summary);
        browser.Select(["res://a.txt", "res://b.txt"]);
        Assert.Equal("3 items, 2 selected", browser.Summary);

        Assert.Equal("", AssetBrowserModel.StatusDescription(null));
        Assert.Contains("up to date", AssetBrowserModel.StatusDescription(AssetStatus.UpToDate), StringComparison.Ordinal);
        Assert.Contains("Re-import", AssetBrowserModel.StatusDescription(AssetStatus.Stale), StringComparison.Ordinal);
        Assert.Contains("Re-import", AssetBrowserModel.StatusDescription(AssetStatus.NotImported), StringComparison.Ordinal);
    }

    [Fact]
    public void FoldersAreNamedForThePathLinks()
    {
        Assert.Equal("Game", AssetBrowserModel.DisplayName("res://"));
        Assert.Equal("scene", AssetBrowserModel.DisplayName("mod://scene"));
        Assert.Equal("models", AssetBrowserModel.DisplayName("res://props/models"));
    }

    [Fact]
    public void AFolderIsFoundOnDiskForTheFileManager()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/car.txt", "c");
        AssetBrowserModel browser = rig.Project.Browser;

        string? folder = browser.PhysicalPathOf("res://models");
        Assert.NotNull(folder);
        Assert.True(Directory.Exists(folder));
        Assert.Equal(Path.GetFullPath(Path.Combine(Game(rig), "models")), Path.GetFullPath(folder));
        Assert.Equal(Path.GetFullPath(Path.Combine(Game(rig), "packages", "scene")), Path.GetFullPath(browser.PhysicalPathOf("mod://scene")!));
        Assert.Null(browser.PhysicalPathOf("res://nothing"));
    }

    [Fact]
    public void ANameIsWrappedOnTwoLinesAndEndsWithDotsWhenItIsTooLong()
    {
        static float Width(string text) => text.Length;

        Assert.Equal(["car"], LabelLayout.Wrap("car", 10, 2, Width));
        Assert.Equal(["big_red_", "barn"], LabelLayout.Wrap("big_red_barn", 8, 2, Width));
        Assert.Equal(["two", "words"], LabelLayout.Wrap("two words", 6, 2, Width));

        // A name with no place to break is cut where the column ends.
        Assert.Equal(["abcdefgh", "ijkl"], LabelLayout.Wrap("abcdefghijkl", 8, 2, Width));

        // Too long for two lines: the last one ends with the dots and still fits.
        IReadOnlyList<string> clipped = LabelLayout.Wrap("an_extremely_long_file_name_indeed.png", 10, 2, Width);
        Assert.Equal(2, clipped.Count);
        Assert.EndsWith(LabelLayout.Ellipsis, clipped[1], StringComparison.Ordinal);
        Assert.All(clipped, l => Assert.True(Width(l) <= 10));

        // A column narrower than a letter still gives each line a letter.
        Assert.All(LabelLayout.Wrap("abc", 0.5f, 3, Width), l => Assert.NotEmpty(l));
        Assert.Empty(LabelLayout.Wrap("   ", 10, 2, Width));
    }
}
