using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Saves;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Host.Tests;

public class SaveSystemTests
{
    [Fact]
    public void SaveLoadListDeleteAndWorldRoundTrip()
    {
        string dir = Path.Combine(Path.GetTempPath(), "weft-saves-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var files = new VirtualFileSystem();
            files.Mount("user://", new DirectorySource(dir, writable: true));
            using var world = new World();
            var saves = new SaveSystem(files, world, ["core"]);

            Entity player = world.CreateEntity("Player");
            saves.Set("coins", "99");

            string? savedSlot = null;
            string? loadedSlot = null;
            saves.Saved.Connect(s => savedSlot = s);
            saves.Loaded.Connect(s => loadedSlot = s);

            Assert.True(saves.Save("slot_1", "Forest", schemaVersion: 3, playTimeSeconds: 42.5));
            Assert.Equal("slot_1", savedSlot);
            Assert.True(saves.Exists("slot_1"));
            Assert.Equal(1, saves.SlotCount());
            Assert.Equal("slot_1", saves.SlotAt(0));
            Assert.Equal("Forest", saves.SlotTitle("slot_1"));
            Assert.Equal(42.5, saves.SlotPlayTime("slot_1"));
            Assert.Equal(3, saves.SlotSchemaVersion("slot_1"));

            // Mutate world & staged values, then load.
            world.Destroy(player);
            world.CreateEntity("Temporary");
            saves.Set("coins", "0");

            Assert.True(saves.Load("slot_1"));
            Assert.Equal("slot_1", loadedSlot);
            Assert.Equal("99", saves.Get("coins"));
            Assert.Single(world.Roots());
            Assert.Equal("Player", world.GetName(world.Roots()[0]));

            // Invalid slot names rejected.
            Assert.False(saves.Save("../escape"));
            Assert.False(saves.Save("a/b"));
            Assert.False(saves.Save(""));

            Assert.True(saves.Delete("slot_1"));
            Assert.False(saves.Exists("slot_1"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // It threw: the menu that lists the saves showed none of them.
    [Fact]
    public void ADamagedSlotIsListedWithoutItsDetails()
    {
        string dir = Directory.CreateTempSubdirectory("weft-saves").FullName;
        try
        {
            var files = new VirtualFileSystem();
            files.Mount("user://", new DirectorySource(dir, writable: true));
            using var world = new World();
            var saves = new SaveSystem(files, world, ["core"]);
            Assert.True(saves.Save("good", "Forest"));
            files.WriteAllBytes("user://saves/bad.wsav", files.ReadAllBytes("user://saves/good.wsav").AsSpan(0, 20));

            Assert.Equal(["bad", "good"], [saves.SlotAt(0), saves.SlotAt(1)]);
            Assert.Equal(["", "Forest"], [saves.SlotTitle("bad"), saves.SlotTitle("good")]);
            Assert.Equal(0, saves.SlotPlayTime("bad"));
            Assert.Equal(0, saves.SlotSchemaVersion("bad"));
            Assert.Throws<ContentException>(() => saves.Load("bad"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AWorldThatCannotBeReadBackIsNotSaved()
    {
        string dir = Directory.CreateTempSubdirectory("weft-saves").FullName;
        try
        {
            var files = new VirtualFileSystem();
            files.Mount("user://", new DirectorySource(dir, writable: true));
            using var world = new World();
            var saves = new SaveSystem(files, world);
            Entity at = world.CreateEntity("Root");
            for (int i = 1; i < 127; i++)
            {
                Entity child = world.CreateEntity("Link");
                world.SetParent(child, at);
                at = child;
            }

            Assert.True(saves.Save("deep"));   // as deep as a scene can be
            Assert.True(saves.Load("deep"));
            Assert.Single(world.Roots());

            at = world.Roots()[0];
            while (world.Children(at) is [Entity next])
            {
                at = next;
            }

            Entity tooDeep = world.CreateEntity("Link");
            world.SetParent(tooDeep, at);
            Entity leaf = world.CreateEntity("Leaf");
            world.SetParent(leaf, tooDeep);

            Assert.Throws<ContentException>(() => saves.Save("deep"));
            Assert.True(saves.Load("deep"));   // the slot still has the save before
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ASaveWhoseSceneCannotBeReadLeavesTheGameAsItIs()
    {
        string dir = Directory.CreateTempSubdirectory("weft-saves").FullName;
        try
        {
            var files = new VirtualFileSystem();
            files.Mount("user://", new DirectorySource(dir, writable: true));
            using var world = new World();
            var saves = new SaveSystem(files, world);
            Entity player = world.CreateEntity("Player");
            saves.Set("coins", "5");
            foreach ((string slot, string scene) in new[] { ("notxml", "<Scene"), ("newer", "<Scene version=\"99\"/>") })
            {
                var data = new SaveData(new SaveMetadata(1, "", 0, 0, []), scene, new Dictionary<string, string> { ["coins"] = "9" });
                files.WriteAllBytes($"user://saves/{slot}.wsav", SaveFile.Write(data));

                Assert.IsType<FormatException>(Record.Exception(() => saves.Load(slot)), exactMatch: false);

                Assert.True(world.IsAlive(player));
                Assert.Equal("5", saves.Get("coins"));
                Assert.Null(saves.LastMetadata);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AModReadsTheSavesOfTheGameAndStagesOnlyItsOwnValues()
    {
        string dir = Directory.CreateTempSubdirectory("weft-saves").FullName;
        try
        {
            var files = new VirtualFileSystem();
            files.Mount("user://", new DirectorySource(dir, writable: true));
            using var world = new World();
            world.CreateEntity("Player");
            var saves = new SaveSystem(files, world);
            saves.Set("coins", "99");
            Assert.True(saves.Save("slot_1", "Forest"));
            using var vm = new LuauVm();

            using (ScriptCaller.Enter(vm.CreateOwner("coolmod", isMod: true)))
            {
                Assert.Equal("99", saves.Get("coins"));
                Assert.Equal("Forest", saves.SlotTitle("slot_1"));
                saves.Set("mod.coolmod.seen", "1");
                saves.Set("mod.coolmod.old", "1");
                Assert.True(saves.Remove("mod.coolmod.old"));

                foreach (Action refused in new Action[]
                {
                    () => saves.Set("coins", "0"), () => saves.Set("mod.other.seen", "0"), () => saves.Remove("coins"), saves.ClearValues,
                    () => saves.Save("slot_1"), () => saves.Save("slot_2"), () => saves.Load("slot_1"), () => saves.Delete("slot_1"),
                })
                {
                    Assert.Contains("coolmod", Assert.Throws<ValueException>(refused).Message, StringComparison.Ordinal);
                }
            }

            using (ScriptCaller.Enter(vm.BaseOwner))
            {
                Assert.True(saves.Save("slot_1", "Forest"));
                saves.ClearValues();
                Assert.True(saves.Load("slot_1"));
            }

            Assert.Equal(("99", "1"), (saves.Get("coins"), saves.Get("mod.coolmod.seen")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OneMoreValueThanASaveHoldsIsRefusedWhenItIsSet()
    {
        using var world = new World();
        var saves = new SaveSystem(new VirtualFileSystem(), world);
        for (int i = 0; i < Weft.Content.Saves.SaveFile.MaxValues; i++)
        {
            saves.Set($"k{i}", "1");
        }

        Assert.Contains("16384", Assert.Throws<ValueException>(() => saves.Set("one more", "1")).Message, StringComparison.Ordinal);
        saves.Set("k0", "2");           // one it has can still change
        Assert.True(saves.Remove("k1"));
        saves.Set("one more", "1");
        Assert.Equal(("2", "1"), (saves.Get("k0"), saves.Get("one more")));
    }
}
