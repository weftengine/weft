using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Ecs.Tests;

/// <summary>
/// Instances follow their prefab: a file that changes (edited by hand, saved by an editor, hot reloaded) makes the instances in the open worlds follow it in place, keeping the entities, what the
/// instance changed and what it could not apply, and an instance that cannot follow is left exactly as it was.
/// </summary>
public sealed class PrefabRefreshTests : PrefabTestBase
{
    private const string BaseLamp = "<Entity id=\"3\" name=\"Base\"><Transform Position=\"0 0 0\" Rotation=\"0 0 0 1\" Scale=\"1 1 1\"/></Entity>";
    private const string BulbHealth = "<Health Current=\"5\" Max=\"9\" Regen=\"0.5\"/>";

    private string TwoLamps(string body = "") => $"""
        <Scene version="2">
          <Entity id="1" name="Player"><Transform Position="1 2 3" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
          <Entity id="2" name="Lamp" prefab="{Lamp}">{body}</Entity>
          <Entity id="3" name="Lamp 2" prefab="{Lamp}"/>
          <Entity id="4" name="Switch"><Marks Target="2"/></Entity>
        </Scene>
        """;

    // Writes a prefab file as `edit` changes it, reads it again and applies the update: what a hot reload does.
    private PrefabUpdate Change(World world, string path, Func<string, string> edit)
    {
        Write(path, edit(Read(path)));
        PrefabReload reload = world.Prefabs.Reload("res://" + path);
        Assert.Equal(PrefabReloadStatus.Reloaded, reload.Status);
        return world.ApplyPrefabUpdates() ?? throw new InvalidOperationException("nothing to apply");
    }

    private PrefabUpdate ChangeLamp(Func<string, string> edit) => Change(World, "prefabs/lamp.wprf", edit);

    private static string Replace(string text, string from, string to)
    {
        Assert.Contains(from, text, StringComparison.Ordinal);
        return text.Replace(from, to, StringComparison.Ordinal);
    }

    private static string Names(World world, Entity root) => string.Join(",", world.Subtree(root).Select(e => world.GetName(e) ?? "-"));

    [Fact]
    public void EditingAPrefabUpdatesItsInstances()
    {
        World.LoadScene(TwoLamps());
        Entity lamp = World.Lookup("Lamp");
        Entity lamp2 = World.Lookup("Lamp 2");

        PrefabUpdate update = ChangeLamp(text => Replace(Replace(Replace(text, BulbHealth, "<Health Current=\"8\" Max=\"9\" Regen=\"4\"/>"), BaseLamp, ""),
            "<Entity id=\"2\" name=\"Bulb\">", "<Entity id=\"4\" name=\"Shade\"><Transform Position=\"0 2 0\" Rotation=\"0 0 0 1\" Scale=\"1 1 1\"/></Entity><Entity id=\"2\" name=\"Bulb\">"));

        Assert.Equal([lamp, lamp2], update.Updated);
        foreach (Entity instance in new[] { lamp, lamp2 })
        {
            Assert.Equal(["Shade", "Bulb"], NamesBelow(World, instance));                                           // Base is gone, Shade is new
            Entity bulb = Child(instance, "Bulb");
            Assert.Equal(8, World.Get<Health>(bulb).Current);
            Assert.Equal(4f, World.Get<Health>(bulb).Regen);
        }

        Assert.Equal(2, update.Created.Count);                       // a Shade each
        Assert.Equal(2, update.Destroyed.Count);                     // a Base each
        Assert.Equal([LampPath], update.Prefabs);
    }

    [Fact]
    public void AnOverrideSurvivesAPrefabChange()
    {
        // The scene changes the lamp's Max to 40; the prefab moves Max to 90 and Regen to 2: the instance keeps its 40 and follows the rest.
        World.LoadScene(TwoLamps("<Override entity=\"2\"><Health Max=\"40\"/></Override>"));
        Entity bulb = Child(World.Lookup("Lamp"), "Bulb");
        Assert.Equal(40, World.Get<Health>(bulb).Max);

        ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"5\" Max=\"90\" Regen=\"2\"/>"));

        Assert.Equal(40, World.Get<Health>(bulb).Max);
        Assert.Equal(2f, World.Get<Health>(bulb).Regen);
        Assert.Equal(90, World.Get<Health>(Child(World.Lookup("Lamp 2"), "Bulb")).Max);       // the one that changed nothing follows
        Assert.Equal([("Max", "40")], XmlNode.Parse(World.SaveScene()).Children.Single(c => c.Attribute("name") == "Lamp").Child("Override")!.Child("Health")!.Attributes.Select(a => (a.Name, a.Value)));
    }

    [Fact]
    public void InstancesKeepTheirEntityIdsWhenThePrefabChanges()
    {
        World.LoadScene(TwoLamps());
        Entity lamp = World.Lookup("Lamp");
        Entity bulb = Child(lamp, "Bulb");
        Entity switchEntity = World.Lookup("Switch");
        Assert.Equal(lamp, World.Get<Marks>(switchEntity).Target);
        Entity before = bulb;

        ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"1\" Max=\"2\" Regen=\"3\"/>"));

        Assert.Equal(before, Child(lamp, "Bulb"));
        Assert.True(World.IsAlive(lamp));
        Assert.Equal(lamp, World.Get<Marks>(switchEntity).Target);                              // what pointed at the instance still does
        Assert.Equal(1, World.Get<Health>(bulb).Current);
        Assert.Equal(lamp, World.InstanceOf(bulb));
        Assert.True(World.IsPrefabMember(bulb));
    }

    [Fact]
    public void AnEntityAddedToThePrefabAppearsInEveryInstance()
    {
        World.LoadScene(TwoLamps());

        PrefabUpdate update = ChangeLamp(text => Replace(text, BaseLamp, BaseLamp + "<Entity id=\"4\" name=\"Cord\"><Transform Position=\"0 0 1\" Rotation=\"0 0 0 1\" Scale=\"1 1 1\"/><Marks Target=\"3\"/></Entity>"));

        Assert.Equal(2, update.Created.Count);
        foreach (string name in new[] { "Lamp", "Lamp 2" })
        {
            Entity instance = World.Lookup(name);
            Entity cord = Child(instance, "Cord");
            Assert.Equal(["Bulb", "Base", "Cord"], NamesBelow(World, instance));
            Assert.Equal(Child(instance, "Base"), World.Get<Marks>(cord).Target);             // the new entity's reference is to the instance's own Base
            Assert.True(World.IsPrefabMember(cord));
            Assert.Equal(4u, World.Get<PrefabMember>(cord).Id);
        }
    }

    [Fact]
    public void AnEntityTheInstanceRemovedStaysRemoved()
    {
        World.LoadScene(TwoLamps("<Override entity=\"3\" remove=\"true\"/>"));
        Assert.Equal(["Bulb"], NamesBelow(World, World.Lookup("Lamp")));

        ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"6\" Max=\"9\" Regen=\"0.5\"/>"));

        Assert.Equal(["Bulb"], NamesBelow(World, World.Lookup("Lamp")));
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, World.Lookup("Lamp 2")));
        Assert.Contains("remove=\"true\"", World.SaveScene(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnEntityThePrefabDeletedKeepsItsAddedChildrenUnapplied()
    {
        World.LoadScene(TwoLamps("<Override entity=\"3\"><Marks Level=\"4\" append=\"true\"/><Entity id=\"7\" name=\"Sign\"><Transform Position=\"0 1 0\" Rotation=\"0 0 0 1\" Scale=\"1 1 1\"/></Entity></Override>"));
        Entity lamp = World.Lookup("Lamp");
        Assert.Equal(["Sign"], NamesBelow(World, Child(lamp, "Base")));
        string mended = Read("prefabs/lamp.wprf");

        PrefabUpdate update = ChangeLamp(text => Replace(text, BaseLamp, ""));

        Assert.Equal(["Bulb"], NamesBelow(World, lamp));
        Assert.Equal(3, update.Destroyed.Count);                                              // the Base of each lamp and the Sign
        Assert.Contains("Sign", World.SaveScene(), StringComparison.Ordinal);               // not lost: it is in the instance's element, kept aside
        string whileGone = World.SaveScene();
        using World reloaded = OtherWorld();
        reloaded.LoadScene(whileGone);
        Assert.Equal(whileGone, reloaded.SaveScene());

        // The prefab gets its Base back (a version control merge): what was added to it comes back with it.
        Write("prefabs/lamp.wprf", mended);
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        World.ApplyPrefabUpdates();

        Entity back = Child(lamp, "Base");
        Assert.Equal(["Sign"], NamesBelow(World, back));
        Assert.Equal(4, World.Get<Marks>(back).Level);
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, lamp));
    }

    [Fact]
    public void ANestedPrefabChangeReachesOuterInstances()
    {
        World.LoadScene($"<Scene version=\"2\"><Entity id=\"1\" name=\"Corner\" prefab=\"{Corner}\"/></Scene>");
        Entity corner = World.Lookup("Corner");
        Entity lamp = Child(corner, "Lamp");
        Entity bulb = Child(lamp, "Bulb");
        Assert.Equal(9, World.Get<Health>(bulb).Current);                                       // the corner's own override of its lamp

        PrefabUpdate update = ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"5\" Max=\"77\" Regen=\"0.5\"/>"));

        Assert.Equal([corner], update.Updated);                                                  // the instance of corner, not its inner lamps
        Assert.Equal(bulb, Child(Child(corner, "Lamp"), "Bulb"));
        Assert.Equal(77, World.Get<Health>(bulb).Max);
        Assert.Equal(9, World.Get<Health>(bulb).Current);                                       // the inner override is applied over the new lamp
        Assert.Equal(77, World.Get<Health>(Child(Child(corner, "Lamp 2"), "Bulb")).Max);

        // An edit of the corner itself works the same way.
        PrefabUpdate again = Change(World, "prefabs/corner.wprf", text => Replace(text, "<Entity id=\"4\" name=\"Bench\">", "<Entity id=\"5\" name=\"Stool\"/><Entity id=\"4\" name=\"Bench\">"));
        Assert.Equal([corner], again.Updated);
        Assert.Equal(["Lamp", "Lamp 2", "Stool", "Bench"], NamesBelow(World, corner));
    }

    [Fact]
    public void IgnoredComponentsAreNotTouchedByARefresh()
    {
        World.IgnoreInScenes("Furnished");
        World.LoadScene(TwoLamps());
        Entity bulb = Child(World.Lookup("Lamp"), "Bulb");
        World.Set(bulb, new Furnished { Count = 3 });                                           // like a physics body: only this run has it

        ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"6\" Max=\"9\" Regen=\"0.5\"/>"));

        Assert.Equal(3, World.Get<Furnished>(bulb).Count);
        Assert.Equal(6, World.Get<Health>(bulb).Current);
    }

    [Fact]
    public void ABrokenPrefabFileKeepsTheOldVersion()
    {
        World.LoadScene(TwoLamps());
        string good = Read("prefabs/lamp.wprf");
        string before = World.SaveScene();

        Write("prefabs/lamp.wprf", "<Prefab version=\"1\"><Entity id=\"1\" name=\"Lamp\">");     // cut off in the middle of a save
        PrefabReload reload = World.Prefabs.Reload(LampPath);

        Assert.Equal(PrefabReloadStatus.Failed, reload.Status);
        Assert.NotNull(reload.Error);
        Assert.Null(World.ApplyPrefabUpdates());                                                 // nothing was announced
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, World.Lookup("Lamp")));
        Assert.Equal(before, World.SaveScene());

        // Not a prefab at all, or a prefab whose entities are numbered twice: the same.
        Write("prefabs/lamp.wprf", "<Scene version=\"1\"/>");
        Assert.Equal(PrefabReloadStatus.Failed, World.Prefabs.Reload(LampPath).Status);
        Write("prefabs/lamp.wprf", Replace(good, "<Entity id=\"3\" name=\"Base\">", "<Entity id=\"2\" name=\"Base\">"));
        Assert.Equal(PrefabReloadStatus.Failed, World.Prefabs.Reload(LampPath).Status);

        // Mended, it is read again.
        Write("prefabs/lamp.wprf", Replace(good, BulbHealth, "<Health Current=\"5\" Max=\"11\" Regen=\"0.5\"/>"));
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        World.ApplyPrefabUpdates();
        Assert.Equal(11, World.Get<Health>(Child(World.Lookup("Lamp"), "Bulb")).Max);
    }

    [Fact]
    public void APrefabThatContainsItselfIsNotAdopted()
    {
        World.LoadScene(TwoLamps());
        string before = World.SaveScene();
        string good = Read("prefabs/lamp.wprf");

        Write("prefabs/lamp.wprf", Replace(good, BaseLamp, $"<Entity id=\"4\" name=\"Again\" prefab=\"{LampPath}\"/>"));
        PrefabReload direct = World.Prefabs.Reload(LampPath);

        Assert.Equal(PrefabReloadStatus.Failed, direct.Status);
        Assert.Contains("contains itself", direct.Error, StringComparison.Ordinal);
        Assert.Null(World.ApplyPrefabUpdates());
        Assert.Equal(before, World.SaveScene());

        // Through another prefab: the corner holds lamps, so a lamp that holds a corner is a loop too.
        Write("prefabs/lamp.wprf", Replace(good, BaseLamp, $"<Entity id=\"4\" name=\"Loop\" prefab=\"{CornerPath}\"/>"));
        PrefabReload indirect = World.Prefabs.Reload(LampPath);
        Assert.Equal(PrefabReloadStatus.Failed, indirect.Status);
        Assert.Contains("contains itself", indirect.Error, StringComparison.Ordinal);
        Assert.Equal(before, World.SaveScene());
    }

    [Fact]
    public void APrefabThatDisappearsKeepsItsInstances()
    {
        World.LoadScene(TwoLamps("<Override entity=\"2\"><Health Max=\"40\"/></Override>"));
        string before = World.SaveScene();
        string text = Read("prefabs/lamp.wprf");

        Delete("prefabs/lamp.wprf");
        PrefabReload reload = World.Prefabs.Reload(LampPath);

        Assert.Equal(PrefabReloadStatus.Failed, reload.Status);
        Assert.Null(World.ApplyPrefabUpdates());
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, World.Lookup("Lamp")));
        Assert.Equal(before, World.SaveScene());                                                  // nothing about the instances was lost

        // It comes back (a branch is switched back): the same file is not a change.
        Write("prefabs/lamp.wprf", text);
        Assert.Equal(PrefabReloadStatus.Unchanged, World.Prefabs.Reload(LampPath).Status);
    }

    [Fact]
    public void AMissingPrefabThatAppearsMakesItsInstancesWhole()
    {
        const string Later = "res://prefabs/later.wprf";
        string scene = $"""
            <Scene version="2">
              <Entity id="1" name="Thing" prefab="{Later}">
                <Transform Position="3 0 0"/>
                <Override entity="2"><Health Max="40"/></Override>
              </Entity>
            </Scene>
            """;
        World.LoadScene(scene);
        Entity thing = World.Lookup("Thing");
        Assert.Empty(World.Children(thing));

        Write("prefabs/later.wprf", """
            <Prefab version="1" nextId="3">
              <Entity id="1" name="Thing"><Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <Entity id="2" name="Part"><Health Current="1" Max="2" Regen="0"/></Entity>
              </Entity>
            </Prefab>
            """);
        PrefabReload reload = World.Prefabs.Reload(Later);
        Assert.Equal(PrefabReloadStatus.Reloaded, reload.Status);
        PrefabUpdate update = World.ApplyPrefabUpdates()!;

        Assert.Equal([thing], update.Updated);
        Entity part = Child(thing, "Part");
        Assert.Equal(40, World.Get<Health>(part).Max);                                           // what the scene said about it all along
        Assert.Equal(3.0, World.Get<Transform>(thing).Position.X);
    }

    [Fact]
    public void AFileSavedByAnEditorUpdatesInstancesInEveryWorldThatFollowsTheLibrary()
    {
        using World other = OtherWorld();
        other.Prefabs = World.Prefabs;                                                          // one library for two worlds
        World.LoadScene(TwoLamps());
        other.LoadScene(TwoLamps());

        // A third world makes a lamp, changes it and saves it as the prefab.
        using World editing = OtherWorld();
        editing.Prefabs = World.Prefabs;
        Entity made = editing.Instantiate(LampPath);
        editing.Set(Child(editing, made, "Bulb"), new Health { Current = 12, Max = 13, Regen = 0 });
        editing.SavePrefabFile(LampPath, made);

        foreach (World world in new[] { World, other, editing })
        {
            PrefabUpdate update = world.ApplyPrefabUpdates()!;
            Assert.NotNull(update);
        }

        Assert.Equal(12, World.Get<Health>(Child(World.Lookup("Lamp"), "Bulb")).Current);
        Assert.Equal(12, other.Get<Health>(Child(other, other.Lookup("Lamp 2"), "Bulb")).Current);
        Assert.Equal(12, editing.Get<Health>(Child(editing, made, "Bulb")).Current);                       // the instance it was saved from has what it was saved with
        Assert.Equal(PrefabReloadStatus.Unchanged, World.Prefabs.Reload(LampPath).Status);         // the watcher reporting the same save again is no change
    }

    [Fact]
    public void MembersFollowTheOrderOfThePrefabAndAddedEntitiesComeAfterThem()
    {
        World.LoadScene(TwoLamps("<Entity id=\"5\" name=\"Cord\"/><Entity id=\"6\" name=\"Plug\"/>"));
        Entity lamp = World.Lookup("Lamp");
        World.SetChildOrder(lamp, [Child(lamp, "Bulb"), Child(lamp, "Base"), Child(lamp, "Plug"), Child(lamp, "Cord")]);

        // Base before Bulb, and a new one at the front.
        ChangeLamp(text => Replace(Replace(text, BaseLamp, ""), "<Entity id=\"2\" name=\"Bulb\">", "<Entity id=\"4\" name=\"Plate\"/>" + BaseLamp + "<Entity id=\"2\" name=\"Bulb\">"));

        Assert.Equal(["Plate", "Base", "Bulb", "Plug", "Cord"], NamesBelow(World, lamp));
        using World loaded = OtherWorld();
        loaded.LoadScene(World.SaveScene());
        Assert.Equal(NamesBelow(World, lamp), NamesBelow(loaded, loaded.Lookup("Lamp")));
    }

    [Fact]
    public void SeveralChangesAreOneUpdate()
    {
        World.LoadScene($"<Scene version=\"2\"><Entity id=\"1\" name=\"Corner\" prefab=\"{Corner}\"/><Entity id=\"2\" name=\"Lamp\" prefab=\"{Lamp}\"/></Scene>");
        var seen = new List<PrefabUpdate>();
        var signalled = new List<string>();
        World.PrefabsChanged += seen.Add;
        _ = World.PrefabChanged.Connect(signalled.Add);

        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), BulbHealth, "<Health Current=\"5\" Max=\"31\" Regen=\"0.5\"/>"));
        Write("prefabs/corner.wprf", Replace(Read("prefabs/corner.wprf"), "<Entity id=\"4\" name=\"Bench\">", "<Entity id=\"5\" name=\"Stool\"/><Entity id=\"4\" name=\"Bench\">"));
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(CornerPath).Status);
        Assert.True(World.HasPendingPrefabUpdates);
        Assert.Empty(seen);                                                                       // nothing changes until the host says it is safe

        PrefabUpdate update = World.ApplyPrefabUpdates()!;

        Assert.False(World.HasPendingPrefabUpdates);
        Assert.Same(update, Assert.Single(seen));
        Assert.Equal([LampPath, CornerPath], update.Prefabs);
        Assert.Equal(2, update.Updated.Count);                                                    // the corner once, though two files changed under it
        Assert.Equal([LampPath, CornerPath], signalled);
        Assert.Equal(31, World.Get<Health>(Child(Child(World.Lookup("Corner"), "Lamp 2"), "Bulb")).Max);
        Assert.Equal(["Lamp", "Lamp 2", "Stool", "Bench"], NamesBelow(World, World.Lookup("Corner")));
        Assert.Null(World.ApplyPrefabUpdates());
    }

    [Fact]
    public void TheUpdateSaysWhatItMadeAndDestroyed()
    {
        World.LoadScene(TwoLamps());
        Entity lamp = World.Lookup("Lamp");
        Entity oldBase = Child(lamp, "Base");

        PrefabUpdate update = ChangeLamp(text => Replace(text, BaseLamp, "<Entity id=\"5\" name=\"Cap\"/>"));

        Assert.Contains(oldBase, update.Destroyed);
        Assert.False(World.IsAlive(oldBase));
        Assert.Contains(Child(lamp, "Cap"), update.Created);
        Assert.Contains(lamp, update.Updated);
        Assert.Empty(update.Failed);
        Assert.True(update.Touched);
    }

    [Fact]
    public void AnInstanceMadeWhileAChangeWaitsIsMadeFromTheOldFileAndFollowsIt()
    {
        World.LoadScene(TwoLamps());
        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), BaseLamp, BaseLamp + "<Entity id=\"4\" name=\"Cord\"/>"));
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);

        // Everything is made from what the instances were made from until the update: a new lamp, a copy of one, one under a lamp's member.
        Entity fresh = World.Instantiate(LampPath);
        Entity copy = World.Clone(World.Lookup("Lamp"));
        Entity under = World.Instantiate(LampPath, Child(World.Lookup("Lamp 2"), "Base"));
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, fresh));
        PrefabUpdate update = World.ApplyPrefabUpdates()!;

        Assert.Contains(fresh, update.Updated);
        Assert.Contains(copy, update.Updated);
        Assert.Equal(["Bulb", "Base", "Cord"], NamesBelow(World, fresh));                       // one Cord, not two
        Assert.Equal(["Bulb (copy)", "Base (copy)", "Cord"], NamesBelow(World, copy));              // the copy's own names are its changes, the new member is the prefab's
        Assert.Equal(["Bulb", "Base", "Cord"], NamesBelow(World, under));
        Assert.Equal(["Bulb", "Base", "Cord"], NamesBelow(World, World.Lookup("Lamp")));
    }

    [Fact]
    public void AnInstanceThatCannotBeUpdatedIsLeftAsItWas()
    {
        World.LoadScene(TwoLamps("<Override entity=\"2\"><Health Max=\"40\"/></Override>"));
        World.MaxLoadEntities = 4;                                                               // the lamp is three entities
        Entity lamp = World.Lookup("Lamp");
        Entity bulb = Child(lamp, "Bulb");

        // The new lamp is eight: too many to expand, so no instance of it can be updated.
        string many = string.Concat(Enumerable.Range(10, 5).Select(n => $"<Entity id=\"{n}\" name=\"Extra{n}\"/>"));
        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), BaseLamp, BaseLamp + many));
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        PrefabUpdate update = WithWarnings(() => World.ApplyPrefabUpdates()!, out _);

        Assert.Empty(update.Updated);
        Assert.Equal([lamp, World.Lookup("Lamp 2")], update.Failed.Select(f => f.Instance));
        Assert.Contains("more than", update.Failed[0].Message, StringComparison.Ordinal);
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, lamp));
        Assert.Equal(bulb, Child(lamp, "Bulb"));
        Assert.Equal(40, World.Get<Health>(bulb).Max);
        Assert.Empty(update.Created);
        Assert.Empty(update.Destroyed);
        Assert.False(World.HasPendingPrefabUpdates);                                             // it is not tried again and again

        // It is saved as an instance of the prefab it was made from: what the new one has is no change that this instance made.
        XmlNode saved = XmlNode.Parse(World.SaveScene()).Children.Single(e => e.Attribute("name") == "Lamp");
        XmlNode patch = Assert.Single(saved.Children);
        Assert.Equal(("2", "40"), (patch.Attribute("entity"), Assert.Single(patch.Children).Attribute("Max")));

        // So is a copy, and one that an undo brings back.
        Entity copy = World.Clone(lamp);
        WorldSnapshot gone = World.SnapshotTree(World.Lookup("Lamp 2"));
        World.Destroy(World.Lookup("Lamp 2"));
        World.RestoreEntities(gone);
        Assert.Empty(World.PrefabOverrides(World.Lookup("Lamp 2")));
        Assert.Single(World.PrefabOverrides(copy), o => o.Component == "Health");

        // The next version that fits is followed by all of them, from the version each was made from.
        World.MaxLoadEntities = 100;
        update = ChangeLamp(text => Replace(text, "<Entity id=\"14\" name=\"Extra14\"/>", ""));
        Assert.Empty(update.Failed);
        Assert.Equal([lamp, World.Lookup("Lamp 2"), copy], update.Updated);
        Assert.Equal(["Bulb", "Base", "Extra10", "Extra11", "Extra12", "Extra13"], NamesBelow(World, lamp));
        Assert.Equal(["Bulb (copy)", "Base (copy)", "Extra10", "Extra11", "Extra12", "Extra13"], NamesBelow(World, copy));
        Assert.Equal(40, World.Get<Health>(bulb).Max);
        Assert.Single(World.PrefabOverrides(lamp));
        Assert.Empty(World.PrefabOverrides(World.Lookup("Lamp 2")));
    }

    [Fact]
    public void AnInstanceThatComesBackIsBroughtUpToDateBesideOnesThatAre()
    {
        World.LoadScene(TwoLamps("<Override entity=\"2\"><Health Max=\"40\"/></Override>"));
        Entity lamp = World.Lookup("Lamp");
        Entity second = World.Lookup("Lamp 2");
        WorldSnapshot gone = World.SnapshotTree(second);
        World.Destroy(second);
        ChangeLamp(text => Replace(Replace(text, BulbHealth, "<Health Current=\"8\" Max=\"9\" Regen=\"4\"/>"), BaseLamp, ""));

        World.RestoreEntities(gone);
        Assert.True(World.HasPendingPrefabUpdates);
        Assert.Empty(World.PrefabOverrides(second));

        PrefabUpdate update = World.ApplyPrefabUpdates()!;

        Assert.Equal([LampPath], update.Prefabs);
        Assert.Equal([second], update.Updated);                                                  // the other one has been already
        Assert.Equal(["Bulb"], NamesBelow(World, second));
        Assert.Equal(8, World.Get<Health>(Child(second, "Bulb")).Current);
        Assert.Empty(World.PrefabOverrides(second));
        Assert.Single(World.PrefabOverrides(lamp));
        Assert.Null(World.ApplyPrefabUpdates());
    }

    [Fact]
    public void ANameThePrefabChangesIsFollowedAndANameTheInstanceChangedIsKept()
    {
        World.LoadScene(TwoLamps("<Override entity=\"2\" name=\"Filament\"/>"));
        Entity lamp = World.Lookup("Lamp");
        Entity lamp2 = World.Lookup("Lamp 2");

        // The prefab swaps the names of its two children.
        ChangeLamp(text => Replace(Replace(Replace(text, "name=\"Bulb\"", "name=\"Tmp\""), "name=\"Base\"", "name=\"Bulb\""), "name=\"Tmp\"", "name=\"Base\""));

        Assert.Equal(["Filament", "Bulb"], NamesBelow(World, lamp));                             // the renamed one kept its own name; the other took "Bulb" without becoming "Bulb 2"
        Assert.Equal(["Base", "Bulb"], NamesBelow(World, lamp2));
        Assert.Equal(5, World.Get<Health>(Child(lamp2, "Base")).Current);                        // the entity with the health is still the first one
    }

    [Fact]
    public void WhatTheInstanceHoldsOutsideItselfIsNotLostByAnUpdate()
    {
        World.LoadScene(TwoLamps());
        Entity lamp = World.Lookup("Lamp");
        Entity bulb = Child(lamp, "Bulb");
        Entity player = World.Lookup("Player");
        Entity switchEntity = World.Lookup("Switch");
        World.Set(bulb, World.Get<Marks>(bulb) with { Target = player });                        // a member points at an entity outside the instance
        Assert.Equal(player, World.Get<Marks>(bulb).Target);

        ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"1\" Max=\"2\" Regen=\"0\"/>"));

        Assert.Equal(player, World.Get<Marks>(Child(lamp, "Bulb")).Target);
        Assert.Equal(lamp, World.Get<Marks>(switchEntity).Target);
        Assert.Equal(lamp, World.Get<Marks>(World.Lookup("Switch")).Target);
        _ = bulb;
    }

    [Fact]
    public void AReferenceToAMemberThePrefabDroppedIsKeptAndComesBackWithIt()
    {
        World.LoadScene(TwoLamps());
        Entity switchEntity = World.Lookup("Switch");
        World.Set(switchEntity, World.Get<Marks>(switchEntity) with { Target = Child(World.Lookup("Lamp"), "Base") });
        string mended = Read("prefabs/lamp.wprf");

        ChangeLamp(text => Replace(text, BaseLamp, ""));

        Assert.Equal(default, World.Get<Marks>(switchEntity).Target);                            // the entity is gone, so the field is empty...
        string saved = World.SaveScene();
        Assert.Contains("Target=\"2/3\"", saved, StringComparison.Ordinal);                      // ...but it remembers where it pointed

        Write("prefabs/lamp.wprf", mended);
        using World again = OtherWorld();
        again.LoadScene(saved);
        Assert.Equal(Child(again, again.Lookup("Lamp"), "Base"), again.Get<Marks>(again.Lookup("Switch")).Target);
    }

    [Fact]
    public void AWorldThatChangesLibraryForgetsWhatItWasWaitingFor()
    {
        // A world that has been told its library changed, then moved to another one, forgets what it was waiting for: the handles mean nothing in the new one.
        World.LoadScene(TwoLamps());
        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), BulbHealth, "<Health Current=\"5\" Max=\"12\" Regen=\"0.5\"/>"));
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        Assert.True(World.HasPendingPrefabUpdates);

        World.Prefabs = new PrefabLibrary(Files, Assets);

        Assert.False(World.HasPendingPrefabUpdates);
        Assert.Null(World.ApplyPrefabUpdates());
    }

    [Fact]
    public void ADisposedWorldStopsFollowingItsLibrary()
    {
        var library = new PrefabLibrary(Files, Assets);
        uint changes = 0;
        library.Changed += _ => changes++;
        World doomed = OtherWorld();
        doomed.Prefabs = library;
        doomed.Dispose();

        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), BulbHealth, "<Health Current=\"5\" Max=\"12\" Regen=\"0.5\"/>"));
        _ = library.Load(LampPath);
        Assert.Equal(PrefabReloadStatus.Reloaded, library.Reload(LampPath).Status);               // first read of it: nothing was held, so it is a change

        Assert.Equal(1u, changes);
    }

    [Fact]
    public void HeldUpdatesWaitAndAreNotLost()
    {
        World.LoadScene(TwoLamps());
        World.HoldPrefabUpdates = true;
        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), BulbHealth, "<Health Current=\"5\" Max=\"12\" Regen=\"0.5\"/>"));
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);

        Assert.True(World.HoldPrefabUpdates);
        Assert.True(World.HasPendingPrefabUpdates);
        Assert.Equal(9, World.Get<Health>(Child(World.Lookup("Lamp"), "Bulb")).Max);              // the flag is for the host: the world applies when asked
        World.HoldPrefabUpdates = false;
        World.ApplyPrefabUpdates();
        Assert.Equal(12, World.Get<Health>(Child(World.Lookup("Lamp"), "Bulb")).Max);
    }

    [Fact]
    public void ASavedSceneAfterAnUpdateIsWhatSavingBeforeAndLoadingAfterGives()
    {
        string scene = TwoLamps("<Override entity=\"2\" name=\"Filament\"><Health Max=\"40\"/><Frozen append=\"true\"/></Override><Override entity=\"3\"><Entity id=\"7\" name=\"Sign\"/></Override><Entity id=\"8\" name=\"Cable\"/>");
        World.LoadScene(scene);
        string saved = World.SaveScene();

        PrefabUpdate update = ChangeLamp(text => Replace(Replace(text, BaseLamp, ""), BulbHealth, "<Health Current=\"7\" Max=\"90\" Regen=\"0.5\"/>"));
        Assert.NotEmpty(update.Updated);

        using World loaded = OtherWorld();
        loaded.LoadScene(saved);
        Assert.Equal(loaded.SaveScene(), World.SaveScene());
    }

    [Fact]
    public void ARootThatTakesAnOldMembersIdIsStillTheRoot()
    {
        World.LoadScene(TwoLamps());
        Entity lamp = World.Lookup("Lamp");
        Entity bulb = Child(lamp, "Bulb");
        Entity oldBase = Child(lamp, "Base");

        // The author renumbers the lamp: the root is 3 now (what the Base was), and the Base is 9.
        PrefabUpdate update = ChangeLamp(text => Replace(Replace(Replace(Replace(Replace(text, "<Entity id=\"3\" name=\"Base\">", "<Entity id=\"9\" name=\"Base\">"),
            "<Entity id=\"1\" name=\"Lamp\">", "<Entity id=\"3\" name=\"Lamp\">"), "<Flicker speed=\"2\" lamp=\"1\"/>", "<Flicker speed=\"2\" lamp=\"3\"/>"), "Target=\"1\"", "Target=\"3\""), "nextId=\"4\"", "nextId=\"10\""));

        Assert.True(World.IsAlive(lamp));
        Assert.Empty(update.Failed);
        Assert.Equal([lamp, World.Lookup("Lamp 2")], update.Updated);
        Assert.Equal(bulb, Child(lamp, "Bulb"));                                                // what kept its place keeps its entity
        Assert.False(World.IsAlive(oldBase));                                                   // the Base is another entity of the prefab now
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, lamp));
        Assert.Equal(lamp, World.Get<Marks>(bulb).Target);
        Assert.Equal(2, update.Destroyed.Count);                                                // the old Base of each lamp, and nothing else
        Assert.Equal(3u, World.Get<PrefabMember>(lamp).Id);
    }

    [Fact]
    public void ANestedInstanceWhosePrefabIsSwappedKeepsItsRoot()
    {
        Write("prefabs/lantern.wprf", "<Prefab version=\"1\" nextId=\"4\"><Entity id=\"2\" name=\"Lantern\"><Entity id=\"1\" name=\"Glass\"/><Entity id=\"3\" name=\"Frame\"/></Entity></Prefab>");
        World.LoadScene($"<Scene version=\"2\"><Entity id=\"1\" name=\"Corner\" prefab=\"{Corner}\"/></Scene>");
        Entity corner = World.Lookup("Corner");
        Entity inner = Child(corner, "Lamp");

        // The corner's first lamp becomes a lantern, whose root has the id of the lamp's Bulb.
        PrefabUpdate update = Change(World, "prefabs/corner.wprf", text => Replace(text, $"<Entity id=\"2\" name=\"Lamp\" prefab=\"{LampPath}|{LampUid}\">", "<Entity id=\"2\" name=\"Lamp\" prefab=\"res://prefabs/lantern.wprf\">"));

        Assert.True(World.IsAlive(corner));
        Assert.Empty(update.Failed);
        Assert.Equal(inner, Child(corner, "Lamp"));                                              // the entity at that place is the same one, now an instance of the lantern
        Assert.Equal(["Frame", "Glass"], NamesBelow(World, inner).Order(StringComparer.Ordinal));
        Assert.Equal(["Lamp", "Lamp 2", "Bench"], NamesBelow(World, corner));
        Assert.DoesNotContain("remove=\"true\"", World.SaveScene(), StringComparison.Ordinal); // the lamp was not taken away from the corner
    }

    [Fact]
    public void AnInstanceSavedOverItsOwnPrefabIsNotUpdatedAgain()
    {
        Entity made = World.Instantiate(LampPath);
        Entity cord = World.CreateEntity("Cord", made);
        World.Set(cord, Transform.At(new Double3(0, 0, 1)));

        World.SavePrefabFile(LampPath, made);                                                   // what was added to the instance is the prefab's now
        PrefabUpdate? update = World.ApplyPrefabUpdates();

        Assert.NotNull(update);
        Assert.Empty(update.Updated);
        Assert.Equal(["Bulb", "Base", "Cord"], NamesBelow(World, made));                          // once, not "Cord" and "Cord 2"
        using World other = OtherWorld();
        Assert.Equal(["Bulb", "Base", "Cord"], NamesBelow(other, other.Instantiate(LampPath)));
    }

    [Fact]
    public void ARestoredSnapshotOfOlderInstancesIsUpdated()
    {
        World.LoadScene(TwoLamps());
        WorldSnapshot before = World.Snapshot();
        ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"5\" Max=\"77\" Regen=\"0.5\"/>"));

        // Into another world (a new session after Play), which reads the file as it is now.
        using World other = OtherWorld();
        other.Restore(before);
        Assert.True(other.HasPendingPrefabUpdates);
        Assert.Equal(9, other.Get<Health>(Child(other, other.Lookup("Lamp"), "Bulb")).Max);
        other.ApplyPrefabUpdates();
        Assert.Equal(77, other.Get<Health>(Child(other, other.Lookup("Lamp"), "Bulb")).Max);

        // Into the world it came from, after the instances have followed the file: they are the old ones again, and follow it again.
        Assert.False(World.HasPendingPrefabUpdates);
        World.Restore(before);
        Assert.True(World.HasPendingPrefabUpdates);
        Assert.Equal(9, World.Get<Health>(Child(World.Lookup("Lamp"), "Bulb")).Max);
        World.ApplyPrefabUpdates();
        Assert.Equal(77, World.Get<Health>(Child(World.Lookup("Lamp"), "Bulb")).Max);

        // A snapshot of what is up to date asks for nothing.
        WorldSnapshot now = World.Snapshot();
        World.Restore(now);
        Assert.False(World.HasPendingPrefabUpdates);
    }

    [Fact]
    public void AFieldThatWaitsForAMemberIsTiedWhenTheUpdateMakesIt()
    {
        World.LoadScene(TwoLamps());
        Entity switchEntity = World.Lookup("Switch");
        World.Set(switchEntity, World.Get<Marks>(switchEntity) with { Target = Child(World.Lookup("Lamp"), "Base") });
        string mended = Read("prefabs/lamp.wprf");
        ChangeLamp(text => Replace(text, BaseLamp, ""));
        Assert.Equal(default, World.Get<Marks>(switchEntity).Target);

        Write("prefabs/lamp.wprf", mended);
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        World.ApplyPrefabUpdates();

        Assert.Equal(Child(World.Lookup("Lamp"), "Base"), World.Get<Marks>(switchEntity).Target);   // the same as a load of the saved scene gives
    }

    [Fact]
    public void AReferenceToAnEntityKeptAsideSurvivesAnUpdate()
    {
        string scene = $"""
            <Scene version="2">
              <Entity id="1" name="Lamp" prefab="{Lamp}"><Override entity="5"><Entity id="7" name="Sign"><Transform Position="0 1 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity></Override></Entity>
              <Entity id="2" name="Switch"><Marks Target="7"/></Entity>
            </Scene>
            """;
        World.LoadScene(scene);                                                                 // the lamp has no entity 5: the Sign is kept aside, and the Switch waits for it

        ChangeLamp(text => Replace(text, BulbHealth, "<Health Current=\"5\" Max=\"31\" Regen=\"0.5\"/>"));
        string saved = World.SaveScene();

        Assert.Contains("name=\"Sign\"", saved, StringComparison.Ordinal);
        Assert.NotEmpty(XmlNode.Parse(saved).Children.Single(c => c.Attribute("name") == "Switch").Child("Marks")!.Attribute("Target") ?? "");   // what it waited for is still written

        // The lamp gets an entity 5 (a Hook): the Sign comes back under it, and what waited names it.
        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), BaseLamp, BaseLamp + "<Entity id=\"5\" name=\"Hook\"/>"));
        using World again = OtherWorld();
        again.LoadScene(saved);
        Entity sign = Child(again, Child(again, again.Lookup("Lamp"), "Hook"), "Sign");
        Assert.Equal(sign, again.Get<Marks>(again.Lookup("Switch")).Target);

        // And the same in the world that had it, through an update.
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        World.ApplyPrefabUpdates();
        Assert.Equal(Child(Child(World.Lookup("Lamp"), "Hook"), "Sign"), World.Get<Marks>(World.Lookup("Switch")).Target);
    }

    [Fact]
    public void AnInstanceThatThrowsWhileItIsChangedIsPutBackAndTheOthersAreUpdated()
    {
        uint next = 1;
        var thrown = false;
        World.RegisterAssetType("model", _ => AssetRef.FromPath("res://models/box.glb"), _ =>
        {
            if (!thrown)
            {
                thrown = true;
                throw new DivideByZeroException("a converter that fails in a way nobody expected");
            }

            return next++;
        });

        World.LoadScene(TwoLamps());
        Entity lamp = World.Lookup("Lamp");
        Entity bulb = Child(lamp, "Bulb");
        Entity oldBase = Child(lamp, "Base");

        // The new lamp has no Base, has a Cord, and a model on the Bulb: the first instance is changed (the Base goes, the Cord is made) before the model throws.
        PrefabUpdate update = ChangeLamp(text => Replace(Replace(text, BaseLamp, "<Entity id=\"4\" name=\"Cord\"/>"), "<Entity id=\"2\" name=\"Bulb\">", "<Entity id=\"2\" name=\"Bulb\"><Furnished Count=\"1\" Model=\"res://models/box.glb\"/>"));

        Assert.Equal([lamp], update.Failed.Select(f => f.Instance));
        Assert.Contains("nobody expected", update.Failed[0].Message, StringComparison.Ordinal);
        Assert.Equal([World.Lookup("Lamp 2")], update.Updated);                                   // the other instance was updated
        Assert.True(World.IsAlive(oldBase), "it is not back");                                                     // what was destroyed is back, with its id
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, lamp));
        Assert.Equal(bulb, Child(lamp, "Bulb"));
        Assert.Equal(oldBase, Child(lamp, "Base"));
        Assert.False(World.Has<Furnished>(bulb));
        Assert.Equal(["Bulb", "Cord"], NamesBelow(World, World.Lookup("Lamp 2")));
        Assert.True(World.IsPrefabMember(oldBase));
        Assert.Equal(lamp, World.InstanceOf(oldBase));
    }

    [Fact]
    public void AnInstanceThatIsPutBackHasItsNamesAgain()
    {
        World.RegisterAssetType("model", _ => AssetRef.FromPath("res://models/box.glb"), _ => throw new DivideByZeroException("a converter that fails in a way nobody expected"));
        Entity lamp = World.Instantiate(LampPath);
        Entity bulb = Child(lamp, "Bulb");

        // A new entity takes the name of the old one, which is renamed; then the model throws.
        PrefabUpdate update = ChangeLamp(text => Replace(text, "<Entity id=\"2\" name=\"Bulb\">", "<Entity id=\"4\" name=\"Bulb\"/><Entity id=\"2\" name=\"Glow\"><Furnished Count=\"1\" Model=\"res://models/box.glb\"/>"));

        Assert.Equal([lamp], update.Failed.Select(f => f.Instance));
        Assert.Equal(["Bulb", "Base"], NamesBelow(World, lamp));
        Assert.Equal(bulb, Child(lamp, "Bulb"));
    }

    [Fact]
    public void WhatAnEntityFieldWaitsForCanBeForgottenAndPutBack()
    {
        World.LoadScene(TwoLamps());
        Entity switchEntity = World.Lookup("Switch");
        World.Set(switchEntity, World.Get<Marks>(switchEntity) with { Target = Child(World.Lookup("Lamp"), "Base") });
        string whole = Read("prefabs/lamp.wprf");
        ChangeLamp(text => Replace(text, BaseLamp, ""));
        string? Written() => XmlNode.Parse(World.SaveScene()).Children.Single(c => c.Attribute("name") == "Switch").Child("Marks")!.Attribute("Target");
        string waiting = World.UnresolvedEntityOf(switchEntity, "Marks", "Target")!;
        string? written = Written();
        Assert.False(string.IsNullOrEmpty(written));

        Assert.True(World.SetUnresolvedEntity(switchEntity, "Marks", "Target", null));
        Assert.False(World.SetUnresolvedEntity(switchEntity, "Marks", "Target", null));
        Assert.Null(World.UnresolvedEntityOf(switchEntity, "Marks", "Target"));
        Assert.True(string.IsNullOrEmpty(Written()));

        Assert.Throws<FormatException>(() => World.SetUnresolvedEntity(switchEntity, "Marks", "Target", "2/3"));
        Assert.True(World.SetUnresolvedEntity(switchEntity, "Marks", "Target", waiting));
        Assert.Equal(written, Written());
        Change(World, "prefabs/lamp.wprf", _ => whole);
        Assert.Equal(Child(World.Lookup("Lamp"), "Base"), World.Get<Marks>(switchEntity).Target);
    }

    [Fact]
    public void SpawningAPrefabWithAMissingAssetCostsTheSameHoweverManyThereAre()
    {
        World.RegisterAssetType("model", _ => null, _ => 0);
        Write("prefabs/lamp.wprf", Replace(Read("prefabs/lamp.wprf"), "<Entity id=\"2\" name=\"Bulb\">", "<Entity id=\"2\" name=\"Bulb\"><Furnished Count=\"1\" Model=\"res://models/gone.glb\"/>"));

        long Spawn(int count)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++)
            {
                World.Instantiate(LampPath, World.CreateEntity()); // each under a parent of its own: finding a free name among thousands has a cost of its own
            }

            return (GC.GetAllocatedBytesForCurrentThread() - before) / count;
        }

        Spawn(100);
        long few = Spawn(100);
        Spawn(4000);
        long many = Spawn(100);
        Assert.True(many < few * 1.5, $"{few} bytes an instance at first, {many} with thousands in the world");

        // What is kept for entities that are gone does not pile up either.
        foreach (Entity root in World.Roots())
        {
            World.Destroy(root);
        }

        Spawn(100);
        World.SaveScene();
        Assert.Equal(100, World.KeptCount);
    }

    [Fact]
    public void FilesThatChangeTogetherAreCheckedTogether()
    {
        const string A = "res://prefabs/a.wprf";
        const string B = "res://prefabs/b.wprf";
        const string C = "res://prefabs/c.wprf";
        static string Holding(string name, string? prefab) => $"<Prefab version=\"1\" nextId=\"3\"><Entity id=\"1\" name=\"{name}\">{(prefab is null ? "" : $"<Entity id=\"2\" name=\"held\" prefab=\"{prefab}\"/>")}</Entity></Prefab>";
        Write("prefabs/a.wprf", Holding("A", B));
        Write("prefabs/b.wprf", Holding("B", null));
        Write("prefabs/c.wprf", Holding("C", null));
        Entity a = World.Instantiate(A);
        Entity b = World.Instantiate(B);
        Entity c = World.Instantiate(C);

        // "A holds B" becomes "B holds A": whatever the order they are told in, each is only wrong with the old version of the other.
        Write("prefabs/a.wprf", Holding("A", null));
        Write("prefabs/b.wprf", Holding("B", A));
        Assert.All(World.Prefabs.Reload([B, A], World.MaxLoadEntities), r => Assert.Equal((PrefabReloadStatus.Reloaded, null), (r.Status, r.Error)));
        World.ApplyPrefabUpdates();
        Assert.Empty(NamesBelow(World, a));
        Assert.Equal(["held"], NamesBelow(World, b));

        // One that is wrong whatever the others say stays as it was, and does not take the others with it: C holds the new A, which holds itself, and is fine with the old one.
        Write("prefabs/a.wprf", Holding("A", A));
        Write("prefabs/c.wprf", Holding("C", A));
        IReadOnlyList<PrefabReload> second = World.Prefabs.Reload([C, A, "res://prefabs/gone.wprf"], World.MaxLoadEntities);
        Assert.Equal([PrefabReloadStatus.Reloaded, PrefabReloadStatus.Failed, PrefabReloadStatus.Failed], second.Select(r => r.Status));
        Assert.Contains("contains itself", second[1].Error, StringComparison.Ordinal);
        World.ApplyPrefabUpdates();
        Assert.Equal(["held"], NamesBelow(World, c));
        Assert.Empty(NamesBelow(World, a));
        Assert.Equal(["held"], NamesBelow(World, b));

        // Two that hold each other are both refused.
        Write("prefabs/a.wprf", Holding("A", C));
        Assert.Equal([PrefabReloadStatus.Failed, PrefabReloadStatus.Unchanged], World.Prefabs.Reload([A, C], World.MaxLoadEntities).Select(r => r.Status));
    }

    [Fact]
    public void ManyInstancesAndReferrersAreUpdatedInOnePassOverTheWorld()
    {
        const int Count = 2000;
        var lamps = new List<Entity>();
        for (int i = 0; i < Count; i++)
        {
            lamps.Add(World.Instantiate(LampPath));
        }

        var referrers = new List<Entity>();
        foreach (Entity lamp in lamps)
        {
            Entity referrer = World.CreateEntity();
            World.Set(referrer, new Marks { Target = Child(lamp, "Base") });
            referrers.Add(referrer);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        PrefabUpdate update = ChangeLamp(text => Replace(text, BaseLamp, ""));
        watch.Stop();

        Assert.Equal(Count, update.Updated.Count);
        Assert.Equal(Count, update.Destroyed.Count);
        Assert.All(referrers, e => Assert.Equal(default, World.Get<Marks>(e).Target));           // every one let go of its Base
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"the update took {watch.Elapsed}");
    }

    [Fact]
    public void WhatASnapshotKeptAsideIsNotNumberedAgainByTheWorldItIsRestoredInto()
    {
        World.LoadScene(TwoLamps("<Override entity=\"3\"><Entity id=\"7\" name=\"Sign\"/></Override>"));
        int start = World.CaptureCounter;
        ChangeLamp(text => Replace(text, BaseLamp, ""));
        Assert.True(World.CaptureCounter > start);
        WorldSnapshot snapshot = World.Snapshot();

        using World other = OtherWorld();
        Assert.Equal(start, other.CaptureCounter);
        other.Restore(snapshot);

        Assert.True(other.CaptureCounter >= World.CaptureCounter);                               // what it keeps from the other world cannot meet a number of its own
    }

    [Fact]
    public void AFieldInsideAnInstanceThatNamedADroppedMemberNamesItAgainWhenItIsBack()
    {
        World.LoadScene($"<Scene version=\"2\"><Entity id=\"1\" name=\"CornerB\" prefab=\"{Corner}\"/></Scene>");
        Entity lamp = Child(World.Lookup("CornerB"), "Lamp");
        Entity bulb = Child(lamp, "Bulb");
        World.Set(bulb, World.Get<Marks>(bulb) with { Target = Child(lamp, "Base") });
        string mended = Read("prefabs/lamp.wprf");

        ChangeLamp(text => Replace(text, BaseLamp, ""));
        Assert.Equal(default, World.Get<Marks>(bulb).Target);
        Write("prefabs/lamp.wprf", mended);
        Assert.Equal(PrefabReloadStatus.Reloaded, World.Prefabs.Reload(LampPath).Status);
        World.ApplyPrefabUpdates();

        Assert.Equal(Child(lamp, "Base"), World.Get<Marks>(bulb).Target);
    }
}
