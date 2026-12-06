using System.Linq;
using Weft.Content.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Taking an element out of a document as text: its own line goes (its indentation and one line break), and nothing else that was there before it.</summary>
public class RootChildrenRemoveTests
{
    private static string Remove(string text, string name)
    {
        Assert.True(RootChildren.TryScan(text, out RootChildren.Layout? layout));
        return RootChildren.Remove(text, layout.Children.First(c => c.Name == name));
    }

    [Fact]
    public void TheLastMiddleAndFirstChildLeaveTheOthersOnTheirOwnLines()
    {
        const string text = "<Game a=\"1\">\n  <A/>\n  <B/>\n  <C/>\n</Game>";

        Assert.Equal("<Game a=\"1\">\n  <A/>\n  <B/>\n</Game>", Remove(text, "C"));
        Assert.Equal("<Game a=\"1\">\n  <A/>\n  <C/>\n</Game>", Remove(text, "B"));
        Assert.Equal("<Game a=\"1\">\n  <B/>\n  <C/>\n</Game>", Remove(text, "A"));
    }

    [Fact]
    public void TheOnlyChildLeavesTheRootWithItsEndTagOnALineOfItsOwn()
    {
        Assert.Equal("<Game>\n</Game>", Remove("<Game>\n  <A/>\n</Game>", "A"));
    }

    [Fact]
    public void ABlankLineBeforeTheChildIsKept()
    {
        const string text = "<Game>\n  <A/>\n\n  <B/>\n\n\n  <C/>\n</Game>";

        Assert.Equal("<Game>\n  <A/>\n\n\n\n  <C/>\n</Game>", Remove(text, "B"));
        Assert.Equal("<Game>\n  <A/>\n\n  <B/>\n\n\n</Game>", Remove(text, "C"));
        Assert.Equal("<Game>\n\n  <B/>\n\n\n  <C/>\n</Game>", Remove(text, "A"));
    }

    [Fact]
    public void WhatEndsThePreviousLineIsKept()
    {
        const string text = "<Game>\n  <A/> <!-- first -->\n  <B/>\n</Game>";

        Assert.Equal("<Game>\n  <A/> <!-- first -->\n</Game>", Remove(text, "B"));
    }

    [Fact]
    public void ACommentBeforeTheChildStaysAndOnlyTheChildGoes()
    {
        const string text = "<Game>\n  <!-- the scene -->\n  <A/>\n</Game>";

        Assert.Equal("<Game>\n  <!-- the scene -->\n</Game>", Remove(text, "A"));
    }

    [Fact]
    public void LineBreaksOfAWindowsFileAreOneUnitAndStayWindowsOnes()
    {
        const string text = "<Game>\r\n  <A/>\r\n\r\n  <B/>\r\n  <C/>\r\n</Game>\r\n";

        Assert.Equal("<Game>\r\n  <A/>\r\n\r\n  <C/>\r\n</Game>\r\n", Remove(text, "B"));
        Assert.Equal("<Game>\r\n  <A/>\r\n\r\n  <B/>\r\n</Game>\r\n", Remove(text, "C"));
        Assert.Equal("<Game>\r\n\r\n  <B/>\r\n  <C/>\r\n</Game>\r\n", Remove(text, "A"));
    }

    [Fact]
    public void ATabIndentedChildTakesItsTabsAndAChildOnTheRootsLineOnlyTheSpaceBeforeIt()
    {
        Assert.Equal("<Game>\n\t<A/>\n</Game>", Remove("<Game>\n\t<A/>\n\t<B/>\n</Game>", "B"));
        Assert.Equal("<Game><A/>\n</Game>", Remove("<Game><A/> <B/>\n</Game>", "B"));
        Assert.Equal("<Game>\n</Game>", Remove("<Game><A/>\n</Game>", "A"));
    }

    [Fact]
    public void ARemovedElementWithContentGoesWhole()
    {
        Assert.Equal("<Game>\n  <A/>\n</Game>", Remove("<Game>\n  <A/>\n  <B>\n    <C/>\n  </B>\n</Game>", "B"));
    }
}
