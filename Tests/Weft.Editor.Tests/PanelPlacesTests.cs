using System;
using Weft.Editor.Windows;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Which window each panel is in: what the menus of the tabs change and the preferences keep.</summary>
public sealed class PanelPlacesTests
{
    private static readonly string[] s_known = ["Viewport", "Assets", "Console", "Render graph"];

    [Fact]
    public void APanelIsInTheMainWindowUntilItIsMoved()
    {
        var places = new PanelPlaces();
        Assert.Equal(PanelPlaces.Main, places.WindowOf("Assets"));

        int own = places.MoveToNew("Assets", new WindowPlace(700, 500));

        Assert.Equal(own, places.WindowOf("Assets"));
        Assert.Equal([own], places.Windows);
        Assert.Equal(["Assets"], places.PanelsIn(own));
        Assert.Equal(new WindowPlace(700, 500), places.PlaceOf(own));
        Assert.Equal(PanelPlaces.Main, places.WindowOf("Console"));
    }

    [Fact]
    public void AWindowGoesWithTheLastOfItsPanels()
    {
        var places = new PanelPlaces();
        int first = places.MoveToNew("Assets", new WindowPlace(700, 500));
        int second = places.MoveToNew("Console", new WindowPlace(400, 300));

        Assert.True(places.Move("Console", first));
        Assert.Equal([first], places.Windows);
        Assert.Equal(["Assets", "Console"], places.PanelsIn(first));
        Assert.False(places.Move("Console", first));       // it is there
        Assert.False(places.Move("Viewport", second));     // no such window any more

        Assert.True(places.Move("Assets", PanelPlaces.Main));
        Assert.Equal(["Console"], places.PanelsIn(first));
        Assert.True(places.Move("Console", PanelPlaces.Main));
        Assert.Empty(places.Windows);
    }

    [Fact]
    public void ClosingAWindowBringsItsPanelsBack()
    {
        var places = new PanelPlaces();
        int own = places.MoveToNew("Assets", new WindowPlace(700, 500));
        _ = places.Move("Console", own);

        places.Close(own);

        Assert.Equal(PanelPlaces.Main, places.WindowOf("Assets"));
        Assert.Equal(PanelPlaces.Main, places.WindowOf("Console"));
        Assert.Equal(own, places.MoveToNew("Viewport", new WindowPlace(900, 600)));   // its number is free again
    }

    [Fact]
    public void WhatIsKeptReadsBack()
    {
        var places = new PanelPlaces();
        int first = places.MoveToNew("Assets", new WindowPlace(700, 500, (2560, -40)));
        _ = places.Move("Render graph", first);
        int second = places.MoveToNew("Viewport", new WindowPlace(1200, 800, null, Maximized: true));

        string text = places.Format();
        Assert.Equal("1 700x500+2560-40: Assets, Render graph; 2 1200x800 max: Viewport", text);
        PanelPlaces read = PanelPlaces.Parse(text, s_known);

        Assert.Equal(text, read.Format());
        Assert.Equal(new WindowPlace(700, 500, (2560, -40)), read.PlaceOf(first));
        Assert.Equal(new WindowPlace(1200, 800, null, true), read.PlaceOf(second));
        Assert.Equal("", new PanelPlaces().Format());
        Assert.Empty(PanelPlaces.Parse("", s_known).Windows);
    }

    [Theory]
    [InlineData("rubbish")]
    [InlineData("1: Assets")]
    [InlineData("x 700x500: Assets")]
    [InlineData("0 700x500: Assets")]
    [InlineData("1 700: Assets")]
    [InlineData("1 7x5: Assets")]
    [InlineData("1 99999999x500: Assets")]
    [InlineData("1 700x500: A panel of another version")]
    [InlineData("1 700x500:")]
    public void WhatCannotBeReadIsLeftOut(string text)
    {
        PanelPlaces places = PanelPlaces.Parse(text + "; 2 640x480: Console", s_known);

        Assert.Equal([2], places.Windows);
        Assert.Equal(PanelPlaces.Main, places.WindowOf("Assets"));
        Assert.Equal(2, places.WindowOf("Console"));
    }

    [Fact]
    public void APanelIsReadInOneWindowOnly()
    {
        PanelPlaces places = PanelPlaces.Parse("1 700x500: Assets, Assets, Console; 2 640x480: Console; 1 640x480: Viewport", s_known);

        Assert.Equal([1], places.Windows);
        Assert.Equal(["Assets", "Console"], places.PanelsIn(1));
        Assert.Equal(PanelPlaces.Main, places.WindowOf("Viewport"));
    }
}
