using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Ecs.Tests;

/// <summary>
/// Inside a query or a system Flecs holds the changes back until it is done, and what is read is as it was before them. The names and the parents asked for earlier in the same callback count all the same:
/// two entities never get one name, and no order of moves makes an entity its own ancestor, which Flecs would follow without end.
/// </summary>
public sealed class HeldBackChangesTests : IDisposable
{
    private readonly World _world = new();
    private readonly Entity _mark;

    public HeldBackChangesTests()
    {
        _mark = _world.DefineComponent("Mark", []);
        _world.Add(_world.CreateEntity("holder"), _mark);
    }

    public void Dispose() => _world.Dispose();

    /// <summary>Runs the action where the changes are held back: once in a query, or in a system.</summary>
    private void Inside(bool system, Action action)
    {
        if (system)
        {
            Entity made = _world.AddSystem("Inside", [new QueryTerm(_mark)], Phase.OnUpdate, (in TableView _) => action());
            _world.Progress(0.1f);
            _world.Destroy(made);
            return;
        }

        using Query query = _world.CreateQuery([new QueryTerm(_mark)]);
        query.ForEachTable((in TableView _) => action());
    }

    private string?[] Names(IEnumerable<Entity> entities) => [.. entities.Select(_world.GetName)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoMovesThatWouldMakeACycleTogetherAreRefused(bool system)
    {
        Entity a = _world.CreateEntity("a");
        Entity b = _world.CreateEntity("b");
        Inside(system, () =>
        {
            _world.Reparent(a, b);
            Assert.Contains("cycle", Assert.Throws<InvalidOperationException>(() => _world.Reparent(b, a)).Message);
        });

        Assert.Equal(b, _world.GetParent(a));
        Assert.True(_world.GetParent(b).IsNull);
        _world.Reparent(a, null);
        Inside(system, () => _world.Reparent(b, a)); // what was asked for in another callback is done, and does not count
        Assert.Equal(a, _world.GetParent(b));
    }

    [Fact]
    public void AnEntityMadeUnderAnotherCannotBecomeItsParentInTheSameCallback()
    {
        Entity a = _world.CreateEntity("a");
        Entity child = default;
        Inside(false, () =>
        {
            child = _world.CreateEntity("child", a);
            Assert.Throws<InvalidOperationException>(() => _world.Reparent(a, child));
        });

        Assert.Equal(a, _world.GetParent(child));
        Assert.True(_world.GetParent(a).IsNull);
    }

    [Fact]
    public void AParentThatIsBeingLeftStillCountsForTheCycle()
    {
        // Flecs does the changes entity by entity, all of one entity at its first: b would be under a while a is still under b.
        Entity b = _world.CreateEntity("b");
        Entity a = _world.CreateEntity("a", b);
        Entity other = _world.CreateEntity("other");
        Inside(false, () =>
        {
            _world.Reparent(b, other);
            _world.Reparent(a, null);
            Assert.Throws<InvalidOperationException>(() => _world.Reparent(b, a));
        });

        Assert.Equal(other, _world.GetParent(b));
        Assert.True(_world.GetParent(a).IsNull);
    }

    [Fact]
    public void TheLastOfSeveralMovesIsTheOneThatIsDone()
    {
        Entity first = _world.CreateEntity("first");
        Entity second = _world.CreateEntity("second");
        Entity a = _world.CreateEntity("a", first);
        Inside(false, () =>
        {
            _world.Reparent(a, second);
            _world.Reparent(a, first);
        });
        Assert.Equal(first, _world.GetParent(a));
        Assert.Equal("a", _world.GetName(a));

        Inside(false, () =>
        {
            _world.Reparent(a, second);
            _world.Reparent(a, null);
            _world.Reparent(a, second);
        });
        Assert.Equal(second, _world.GetParent(a));
        Assert.Equal([a], _world.Children(second));
        Assert.Equal("a", _world.GetName(a));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEntityOfTheNameIsFoundOrMadeOnceInOneCallback(bool system)
    {
        Entity parent = _world.CreateEntity("parent");
        Entity one = default, two = default, under = default, underAgain = default;
        Inside(system, () =>
        {
            one = _world.CreateEntity("bullet");
            two = _world.CreateEntity("bullet");
            under = _world.CreateEntity("bullet", parent);
            underAgain = _world.CreateEntity("bullet", parent);
        });

        Assert.Equal(one, two);
        Assert.Equal(under, underAgain);
        Assert.NotEqual(one, under);
        Assert.Equal(["holder", "parent", "bullet"], Names(_world.Roots()));
        Assert.Equal(["bullet"], Names(_world.Children(parent)));
        Assert.Equal(one, _world.CreateEntity("bullet"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamesGivenInOneCallbackAreUnique(bool system)
    {
        Entity parent = _world.CreateEntity("parent");
        var made = new List<Entity>();
        Inside(system, () =>
        {
            made.Add(_world.CreateUniqueEntity("bullet"));
            made.Add(_world.CreateUniqueEntity("bullet"));
            Entity renamed = _world.CreateEntity("shell");
            _world.SetName(renamed, "bullet");
            made.Add(renamed);
            made.Add(_world.CreateUniqueEntity("bullet", parent));
            Entity moved = _world.CreateUniqueEntity("bullet");
            _world.Reparent(moved, parent);
            made.Add(moved);
        });

        Assert.Equal(["bullet", "bullet 2", "bullet 3", "bullet", "bullet 4"], Names(made));
        foreach (Entity entity in made)
        {
            Assert.Equal(entity, _world.FindChild(_world.GetParent(entity), _world.GetName(entity)!));
        }
    }

    [Fact]
    public void AnEntityThatIsBeingDestroyedIsNotGivenBack()
    {
        Entity old = _world.CreateEntity("bullet");
        Entity made = default;
        Inside(false, () =>
        {
            _world.Destroy(old);
            made = _world.CreateEntity("bullet");
        });

        Assert.False(_world.IsAlive(old));
        Assert.True(_world.IsAlive(made));
        Assert.Equal(made, _world.FindChild(null, _world.GetName(made)!));
    }

    [Fact]
    public void AnEntityRenamedOrMovedInTheCallbackIsNotGivenBackForItsOldName()
    {
        Entity parent = _world.CreateEntity("parent");
        Entity renamed = _world.CreateEntity("lamp");
        Entity moved = _world.CreateEntity("box");
        Entity lamp = default, box = default;
        Inside(false, () =>
        {
            _world.SetName(renamed, "torch");
            lamp = _world.CreateEntity("lamp");
            _world.Reparent(moved, parent);
            box = _world.CreateEntity("box");
        });

        Assert.NotEqual(renamed, lamp);
        Assert.NotEqual(moved, box);
        Assert.Equal("torch", _world.GetName(renamed));
        Assert.Equal(moved, _world.FindChild(parent, "box"));
        foreach (Entity entity in (Entity[])[lamp, box, renamed])
        {
            Assert.Equal(entity, _world.FindChild(null, _world.GetName(entity)!));
        }
    }
}
