using System;
using System.IO;
using Weft.Content.FileSystem;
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
}
