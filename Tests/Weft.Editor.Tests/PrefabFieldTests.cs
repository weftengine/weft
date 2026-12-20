using System;
using System.Linq;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Inspector;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A component with a field of the <c>prefab</c> asset type that a person can edit (the ones the engine has are read-only).</summary>
[Component]
public struct PrefabSlot
{
    /// <summary>The prefab, a handle of the world's prefab library.</summary>
    [Property(Asset = "prefab")]
    public uint Prefab;
}

/// <summary>An asset field of the <c>prefab</c> type: it gets the picker like any other asset field, takes a prefab file and refuses a file of another kind.</summary>
[Collection("editor")]
public sealed class PrefabFieldTests
{
    private static readonly ComponentInfo s_info = Info();

    private static ComponentInfo Info()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(PrefabSlot).Module.ModuleHandle);
        return TypeRegistry.GetComponent<PrefabSlot>();
    }

    private static string MakePrefab(InspectorRig rig)
    {
        AssetBrowserModel browser = rig.Project.Browser;
        browser.Navigate("res://");
        Assert.True(browser.BeginNew(AssetTemplates.Find("prefab")!), browser.Notice);
        string? path = browser.AcceptPrompt();
        Assert.NotNull(path);
        return path;
    }

    [Fact]
    public void ThePrefabFieldHasTheAssetPickerAndTheKindOfItsFiles()
    {
        var field = s_info.FindField("Prefab")!;
        Assert.Equal("prefab", field.AssetType);
        FieldDrawer picker = BuiltInDrawers.AssetReference;
        Assert.True(DrawerTable.CreateDefault().Find(s_info, field).Field == picker);
    }

    [Fact]
    public void APrefabFileCanBePickedOrDroppedAndASceneIsRefused()
    {
        using var rig = new InspectorRig();
        Entity id = rig.World.Component<PrefabSlot>();
        string prefab = MakePrefab(rig);
        rig.Write("game/scenes/level.wscn", "<Scene version=\"1\"/>");
        Entity e = rig.World.CreateEntity("slot");
        rig.World.Set(e, new PrefabSlot());
        rig.Select([e]);
        rig.Project.Catalog.Refresh();
        rig.ForgetHistory();

        rig.Ui.AssetDropTo["Prefab"] = "res://scenes/level.wscn";
        rig.Draw(e, info: s_info, id: id);
        Assert.Equal(0u, rig.World.Get<PrefabSlot>(e).Prefab);
        Assert.Empty(rig.Project.History.Steps);
        rig.DrawKeeping(e, info: s_info, id: id);
        Assert.Equal("level.wscn is not a prefab.", rig.Ui.Single("asset", "Prefab").Asset!.Value.Problem);

        rig.Ui.AssetDropTo.Clear();
        rig.Ui.AssetPickTo["Prefab"] = prefab;
        rig.Draw(e, info: s_info, id: id);
        uint handle = rig.World.Get<PrefabSlot>(e).Prefab;
        Assert.NotEqual(0u, handle);
        Assert.Equal(prefab, rig.World.AssetRefOf("prefab", handle)!.Value.Path);
        Assert.Single(rig.Project.History.Steps);
        rig.Project.History.Undo();
        Assert.Equal(0u, rig.World.Get<PrefabSlot>(e).Prefab);
    }

    [Fact]
    public void ThePickerOfAPrefabFieldListsThePrefabsOfTheGame()
    {
        using var rig = new InspectorRig();
        string prefab = MakePrefab(rig);
        rig.Write("game/scenes/level.wscn", "<Scene version=\"1\"/>");
        rig.Project.Catalog.Refresh();

        Assert.Equal([prefab], rig.Project.Catalog.PickerFor("prefab").Results.Select(e => e.Path));
    }
}
