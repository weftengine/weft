using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Assets;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Host.Tests;

/// <summary>An undo history outlives the world it was made in (Play and Stop make new ones, a reloaded script gives its component other fields): its steps still find their component and their assets.</summary>
public sealed class UndoInAnotherWorldTests : IDisposable
{
    private readonly EditHistory _history = new();
    private readonly WorldRef _ref;
    private World _world;
    private List<string> _models = ["res://box.glb", "res://ball.glb"];

    public UndoInAnotherWorldTests()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        _world = NewWorld(_models);
        _ref = new WorldRef(() => _world);
    }

    public void Dispose() => _world.Dispose();

    // A model's handle is its place in the list of the world, as each session's library numbers what it loads.
    private static World NewWorld(List<string> models)
    {
        var world = new World();
        world.RegisterAssetType("model", handle => handle >= 1 && handle <= models.Count ? AssetRef.FromPath(models[(int)handle - 1]) : null, reference =>
        {
            if (!models.Contains(reference.Path))
            {
                models.Add(reference.Path);
            }

            return (uint)models.IndexOf(reference.Path) + 1;
        });
        return world;
    }

    private static Entity Prop(World world) => world.DefineComponent("Prop", [("Count", FieldKind.Int32), ("Model", FieldKind.AssetRef)], assetTypes: new Dictionary<string, string> { ["Model"] = "model" });

    private static byte[] PropOf(int count, uint model) => [.. BitConverter.GetBytes(count), .. BitConverter.GetBytes(model)];

    // What Stop does: a new world with a new library, whose components got their ids in another order, and the entities back under theirs.
    private void Replace()
    {
        WorldSnapshot snapshot = _world.Snapshot();
        _models = [];
        World next = NewWorld(_models);
        foreach (string filler in new[] { "Filler1", "Filler2", "Filler3" })
        {
            next.DefineComponent(filler, [("Value", FieldKind.Float64)]);
        }

        next.Restore(snapshot);
        _world.Dispose();
        _world = next;
    }

    private unsafe (int Count, string? Model) Read(Entity entity)
    {
        byte* data = _world.GetPointer(entity, _world.FindComponent("Prop"));
        if (data is null)
        {
            return (-1, null);
        }

        uint model = BitConverter.ToUInt32(new ReadOnlySpan<byte>(data + 4, 4));
        return (BitConverter.ToInt32(new ReadOnlySpan<byte>(data, 4)), model == 0 ? null : _models[(int)model - 1]);
    }

    [Fact]
    public void AnEditIsUndoneWithTheComponentAndTheAssetsOfTheNewWorld()
    {
        Entity e = _world.CreateEntity("e");
        Entity prop = Prop(_world);
        _history.Execute(new AddComponentCommand(_ref, e, prop, PropOf(1, 1)));
        _history.Execute(SetComponentCommand.Create(_ref, e, prop, PropOf(2, 2), "Pick ball")!);
        Assert.Equal((2, "res://ball.glb"), Read(e));

        Replace();
        Assert.NotEqual(prop, _world.FindComponent("Prop"));
        Assert.Equal((2, "res://ball.glb"), Read(e));

        _history.Undo();
        Assert.Equal((1, "res://box.glb"), Read(e));
        _history.Undo();
        Assert.Equal((-1, null), Read(e));
        _history.Redo();
        _history.Redo();
        Assert.Equal((2, "res://ball.glb"), Read(e));
        Assert.DoesNotContain(_world.ComponentsOf(e), c => c.Info.Name.StartsWith("Filler", StringComparison.Ordinal));
    }

    [Fact]
    public void ARemovedComponentComesBackInTheNewWorldAlsoWhenNothingThereHasIt()
    {
        Entity e = _world.CreateEntity("e");
        Entity prop = Prop(_world);
        _history.Execute(new AddComponentCommand(_ref, e, prop, PropOf(7, 1)));
        _history.Execute(new RemoveComponentCommand(_ref, e, prop));

        Replace();
        Assert.True(_world.FindComponent("Prop").IsNull);
        _history.Undo();

        Assert.Equal((7, "res://box.glb"), Read(e));
    }

    [Fact]
    public unsafe void AnEditOfABehaviourIsUndoneAfterItsScriptGotAnotherField()
    {
        const string Module = "mod://doors/door";
        (string, FieldKind)[] narrow = [("speed", FieldKind.Float32)];
        (string, FieldKind)[] wide = [("angle", FieldKind.Float32), ("speed", FieldKind.Float32)];     // the fields are in the order of their names: speed moves
        Entity door = _world.UpdateBehaviourComponent("DoorsDoor", narrow, null, null, Module, BitConverter.GetBytes(1f));
        Entity e = _world.CreateEntity("e");
        Entity gone = _world.CreateEntity("gone");
        _history.Execute(new AddComponentCommand(_ref, e, door, BitConverter.GetBytes(2f)));
        _history.Execute(SetComponentCommand.Create(_ref, e, door, BitConverter.GetBytes(3f), "Edit")!);
        _history.Execute(new AddComponentCommand(_ref, gone, door, BitConverter.GetBytes(4f)));
        _history.Execute(new DestroyEntityCommand(_ref, gone));

        Entity wider = _world.UpdateBehaviourComponent("DoorsDoor", wide, null, null, Module, [.. BitConverter.GetBytes(90f), .. BitConverter.GetBytes(1f)]);
        Assert.NotEqual(door, wider);

        float[] Values(Entity entity) => _world.GetPointer(entity, wider) is var p && p is null ? [] : new ReadOnlySpan<float>(p, 2).ToArray();
        _history.Undo();
        Assert.Equal([90f, 4f], Values(gone));      // the new field has the script's default
        _history.Undo();
        Assert.Empty(Values(gone));
        _history.Undo();
        Assert.Equal([90f, 2f], Values(e));
        _history.Redo();
        Assert.Equal([90f, 3f], Values(e));
    }
}
