using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Assets;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Ecs.Tests;

/// <summary>
/// What the ECS gives a behaviour (a script module attached to entities): a component per module that scenes and prefabs save with the module's name, that prefab instances override field by field, and that
/// can change its layout while entities hold it. The runtime that calls the scripts is tested with the scripting library.
/// </summary>
public sealed class BehaviourComponentTests : PrefabTestBase
{
    private const string Module = "mod://doors/door.luau";

    private static readonly (string Name, FieldKind Kind)[] s_fields = [("enabled", FieldKind.Bool), ("speed", FieldKind.Float32), ("open", FieldKind.Bool)];

    private readonly AssetUid _doorUid = AssetUid.New();

    private void WriteDoorPrefab() => Write("prefabs/door.wprf", $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Prefab version="1" uid="{_doorUid}" nextId="2">
          <Components>
            <Component name="DoorsDoor" module="mod://doors/door.luau"><Field name="enabled" kind="Bool"/><Field name="speed" kind="Float32"/><Field name="open" kind="Bool"/></Component>
          </Components>
          <Entity id="1" name="Door">
            <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <DoorsDoor enabled="true" speed="2" open="false"/>
          </Entity>
        </Prefab>
        """);

    [Fact]
    public void ABehaviourOfAPrefabKeepsItsModuleAndAnInstanceOverridesAPropertyLikeAnyField()
    {
        WriteDoorPrefab();
        string door = $"res://prefabs/door.wprf|{_doorUid}";
        World.LoadScene($"""
            <Scene version="2">
              <Entity id="1" name="Plain" prefab="{door}"/>
              <Entity id="2" name="Fast" prefab="{door}"><DoorsDoor speed="9"/></Entity>
            </Scene>
            """);

        ComponentInfo info = World.GetComponentInfo(World.FindComponent("DoorsDoor"))!;
        Assert.True(info.IsBehaviour);
        Assert.Equal(Module, info.Module);

        Entity plain = World.Lookup("Plain");
        Entity fast = World.Lookup("Fast");
        Entity component = World.FindComponent("DoorsDoor");
        Assert.Equal(2f, ReadSpeed(plain, component, info));
        Assert.Equal(9f, ReadSpeed(fast, component, info));
        Assert.Empty(World.PrefabOverrides(plain));
        Assert.Contains(World.PrefabOverrides(fast), o => o.Component == "DoorsDoor" && o.Field == "speed");

        // Saved again: the override is the only thing written on the instance (the prefab holds the rest and the module).
        string saved = World.SaveScene();
        Assert.Contains("speed=\"9\"", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("enabled=", saved, StringComparison.Ordinal);

        // A behaviour on an entity of the scene itself is saved with its module: a fresh world reads the component back as a behaviour.
        Entity free = World.CreateEntity("Free");
        Add(free, component, info, speed: 3f, open: true);
        string withFree = World.SaveScene();
        Assert.True(withFree.Contains("module=\"" + Module + "\"", StringComparison.Ordinal), withFree);
        using World other = OtherWorld();
        other.LoadScene(withFree);
        Assert.Equal(Module, other.GetComponentInfo(other.FindComponent("DoorsDoor"))!.Module);

        World.RevertOverrides(fast, World.PrefabOverrides(fast));
        Assert.Equal(2f, ReadSpeed(fast, component, info));
    }

    [Fact]
    public void ALayoutChangeMovesTheEntitiesToANewComponentKeepingTheValuesTheyHad()
    {
        Entity old = World.UpdateBehaviourComponent("DoorsDoor", s_fields, null, null, Module, Defaults(2f, false));
        ComponentInfo oldInfo = World.GetComponentInfo(old)!;
        Entity a = World.CreateEntity("a");
        Entity b = World.CreateEntity("b");
        Add(a, old, oldInfo, speed: 5f, open: true);
        Add(b, old, oldInfo, speed: 7f, open: false);
        var seen = new List<string>();
        World.BehaviourComponentReplacing += (_, info) => seen.Add("replacing " + info.Fields.Count);
        World.BehaviourComponentReplaced += (from, to) => seen.Add($"replaced {(from == old ? "old" : "?")} {(to != old ? "new" : "?")}");

        // The module gained a property.
        (string Name, FieldKind Kind)[] wider = [.. s_fields, ("delay", FieldKind.Float32)];
        Entity fresh = World.UpdateBehaviourComponent("DoorsDoor", wider, null, null, Module, WithDefaults(wider));
        ComponentInfo freshInfo = World.GetComponentInfo(fresh)!;

        Assert.NotEqual(old, fresh);
        Assert.Equal(["replacing 3", "replaced old new"], seen);
        Assert.Equal(fresh, World.FindComponent("DoorsDoor"));
        Assert.False(World.Has(a, old));
        Assert.Equal(5f, ReadSpeed(a, fresh, freshInfo));
        Assert.Equal(7f, ReadSpeed(b, fresh, freshInfo));
        Assert.Equal(1.5f, ReadField(a, fresh, freshInfo, "delay"));   // what the module gave the new property
    }

    [Fact]
    public void ABehaviourKeepsItsEntitiesWhenItGetsItsFirstPropertyAndLosesItsLast()
    {
        Entity bare = World.UpdateBehaviourComponent("DoorsDoor", [], null, null, Module, []);
        Entity a = World.CreateEntity("a");
        World.Add(a, bare);

        Entity wider = World.UpdateBehaviourComponent("DoorsDoor", s_fields, null, null, Module, Defaults(2f, false));
        Assert.True(World.Has(a, wider));
        Assert.Equal(2f, ReadSpeed(a, wider, World.GetComponentInfo(wider)!));

        Entity bareAgain = World.UpdateBehaviourComponent("DoorsDoor", [], null, null, Module, []);
        Assert.True(World.Has(a, bareAgain));
        Assert.Equal(["DoorsDoor"], World.ComponentsOf(a).Select(c => c.Info.Name).Where(name => name != nameof(SiblingOrder)));
    }

    [Fact]
    public void AnUnchangedLayoutKeepsTheComponentAndOnlyTakesTheNewHints()
    {
        Entity first = World.UpdateBehaviourComponent("DoorsDoor", s_fields, null, null, Module, Defaults(2f, false));
        var hints = new Dictionary<string, InspectorMeta> { ["speed"] = new InspectorMeta(Max: 10f) };
        Entity again = World.UpdateBehaviourComponent("DoorsDoor", s_fields, hints, null, Module, Defaults(2f, false));

        Assert.Equal(first, again);
        Assert.Equal(10f, World.GetComponentInfo(again)!.FindField("speed")!.Meta!.Max);
    }

    [Fact]
    public void ATaskRunsOnceInEveryFrameInItsPhaseWithTheTimeStep()
    {
        var steps = new List<string>();
        _ = World.AddTask("TaskLate", Phase.PostUpdate, dt => steps.Add($"late {dt:0.###}"));
        _ = World.AddTask("TaskUpdate", Phase.OnUpdate, dt => steps.Add($"update {dt:0.###}"));

        World.Progress(0.5f);
        World.Progress(0.25f);

        Assert.Equal(["update 0.5", "late 0.5", "update 0.25", "late 0.25"], steps);
    }

    private static byte[] Defaults(float speed, bool open)
    {
        byte[] bytes = new byte[12];
        bytes[0] = 1;                                  // enabled
        BitConverter.TryWriteBytes(bytes.AsSpan(4), speed);
        bytes[8] = open ? (byte)1 : (byte)0;
        return bytes;
    }

    private static byte[] WithDefaults((string Name, FieldKind Kind)[] fields)
    {
        ComponentInfo layout = World.LayOut("Probe", fields, null, null, null);
        byte[] bytes = new byte[layout.Size];
        bytes[layout.FindField("enabled")!.Offset] = 1;
        BitConverter.TryWriteBytes(bytes.AsSpan(layout.FindField("speed")!.Offset), 2f);
        BitConverter.TryWriteBytes(bytes.AsSpan(layout.FindField("delay")!.Offset), 1.5f);
        return bytes;
    }

    private unsafe void Add(Entity entity, Entity component, ComponentInfo info, float speed, bool open)
    {
        byte[] bytes = new byte[info.Size];
        bytes[info.FindField("enabled")!.Offset] = 1;
        BitConverter.TryWriteBytes(bytes.AsSpan(info.FindField("speed")!.Offset), speed);
        bytes[info.FindField("open")!.Offset] = open ? (byte)1 : (byte)0;
        fixed (byte* data = bytes)
        {
            World.SetPointer(entity, component, bytes.Length, data);
        }
    }

    private float ReadSpeed(Entity entity, Entity component, ComponentInfo info) => ReadField(entity, component, info, "speed");

    private unsafe float ReadField(Entity entity, Entity component, ComponentInfo info, string field) =>
        BitConverter.ToSingle(new ReadOnlySpan<byte>(World.GetPointer(entity, component) + info.FindField(field)!.Offset, 4));
}
