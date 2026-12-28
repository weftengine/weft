using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Panels;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Editor.Tests;

/// <summary>What the editor's window decides without being drawn: where the panels go, which entities the hierarchy finds, which files a kind has, which components the inspector's filter shows.</summary>
[Collection("editor")]
public sealed class EditorFrameTests
{
    // ---- Layouts ----

    [Fact]
    public void EveryLayoutHasAPlaceForEveryPanelOnce()
    {
        Assert.Same(PanelLayouts.Default, PanelLayouts.All[0]);
        Assert.Equal(PanelLayouts.All.Count, PanelLayouts.All.Select(l => l.Name).Distinct().Count());
        foreach (PanelLayout layout in PanelLayouts.All)
        {
            string[] placed = [.. layout.Cuts.SelectMany(c => c.Panels.Concat(c.Below ?? [])), "Viewport"];
            Assert.Equal(PanelLayouts.Panels.Order(StringComparer.Ordinal), placed.Order(StringComparer.Ordinal));
            Assert.All(layout.Cuts, cut => Assert.InRange(cut.Share, 0.1f, 0.5f));
        }
    }

    // ---- The hierarchy's filter ----

    private static World SmallScene(out Entity house, out Entity lamp, out Entity fox)
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        var world = new World();
        house = world.CreateEntity("House");
        lamp = world.CreateEntity("Kitchen lamp");
        world.SetParent(lamp, house);
        world.Set(lamp, new Light { Kind = (byte)LightKind.Point });
        fox = world.CreateEntity("Fox");
        world.Set(fox, new ModelRenderer { Model = 1 });
        return world;
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("t:")]
    public void NothingTypedIsNoFilter(string text) => Assert.Null(HierarchyFilter.Parse(text));

    [Fact]
    public void TheHierarchyFindsByNameAndByComponentAndKeepsWhatIsAbove()
    {
        using World world = SmallScene(out Entity house, out Entity lamp, out Entity fox);

        Assert.Equal([lamp], HierarchyFilter.Parse("LAMP kit")!.Find(world, out HashSet<Entity> shown));
        Assert.Equal([house, lamp], shown.OrderBy(e => e.Id));
        Assert.Equal([lamp], HierarchyFilter.Parse("t:light")!.Find(world, out _));
        Assert.Equal([fox], HierarchyFilter.Parse("t:modelr")!.Find(world, out _));
        Assert.Empty(HierarchyFilter.Parse("t:light fox")!.Find(world, out shown));
        Assert.Empty(shown);
    }

    // ---- The kinds of the asset browser ----

    [Fact]
    public void EveryFileThatIsMadeByHandIsOfOneKindAndEveryKindIsInTheMenu()
    {
        Assert.Equal(Enum.GetValues<BrowserKind>(), BrowserKinds.All.Select(k => k.Kind));
        Assert.All(BrowserKinds.All, k => Assert.True(BrowserKinds.Has(k.Kind, k.Icon)));
        foreach (BrowserIcon icon in Enum.GetValues<BrowserIcon>().Where(i => i is not (BrowserIcon.Folder or BrowserIcon.Other or BrowserIcon.Pack or BrowserIcon.Imported)))
        {
            Assert.True(BrowserKinds.All.Count(k => BrowserKinds.Has(k.Kind, icon)) == 1, icon.ToString());
        }
    }

    [Fact]
    public void AKindNarrowsAFolderToItsFilesAndLeavesTheFolders()
    {
        using var rig = new ProjectRig();
        foreach (string file in new[] { "game/a.wscn", "game/fox.glb", "game/fox.png", "game/models/x.glb" })
        {
            rig.Write(file, "x");
        }

        AssetBrowserModel browser = rig.Project.Browser;
        browser.Kind = BrowserKind.Models;
        Assert.Equal(["models", "packages", "fox.glb"], browser.Entries.Select(e => e.Name));
        browser.Filter = "png";
        Assert.Empty(browser.Entries);
        browser.Kind = null;
        Assert.Equal(["fox.png"], browser.Entries.Select(e => e.Name));
    }

    // ---- The inspector's filter ----

    [Theory]
    [InlineData("", true)]
    [InlineData("ligh", true)]
    [InlineData("intens", true)]
    [InlineData("inner cone", true)]
    [InlineData("lamp", true)]
    [InlineData("mass", false)]
    public void AComponentIsFoundByItsNameAndItsFields(string filter, bool found) =>
        Assert.Equal(found, InspectorPanel.Matches(TypeRegistry.GetComponent<Light>(), "Lamp", filter));
}
