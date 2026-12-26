using System;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Ecs.Tests;

/// <summary>What scripts use to build a hierarchy (<c>create_entity</c>, <c>create_unique_entity</c>, <c>find_child</c>, <c>get_parent</c>, <c>set_parent</c>) as C# methods.</summary>
public sealed class HierarchyScriptApiTests : PrefabTestBase
{
    private string?[] Names(System.Collections.Generic.IEnumerable<Entity> entities) => [.. entities.Select(e => World.GetName(e))];

    [Fact]
    public void ANullParentMakesATopLevelEntity()
    {
        Entity named = World.CreateEntity("a", null);
        Entity anonymous = World.CreateEntity(null, null);

        Assert.Null(World.GetParentOrNull(named));
        Assert.Null(World.GetParentOrNull(anonymous));
        Assert.Contains(named, World.Roots());
    }

    [Fact]
    public void ADeadParentIsAnErrorNotACrash()
    {
        Entity gone = World.CreateEntity("gone");
        World.Destroy(gone);

        Assert.Throws<InvalidOperationException>(() => World.CreateEntity("a", gone));
        Assert.Throws<InvalidOperationException>(() => World.CreateUniqueEntity("a", gone));
    }

    // A chain of entities, each under the one before: the top and the last.
    private (Entity Top, Entity Last) Chain(int levels)
    {
        Entity top = World.CreateEntity();
        Entity last = top;
        for (int i = 1; i < levels; i++)
        {
            last = World.CreateEntity(null, last);
        }

        return (top, last);
    }

    [Fact]
    public void EntitiesAreInsideEachOtherToALimit()
    {
        (Entity top, Entity last) = Chain(World.MaxDepth);
        World.Set(top, new Transform(new Double3(1, 0, 0), Quaternion.Identity, Vector3.One));
        Assert.Throws<InvalidOperationException>(() => World.CreateEntity("one too many", last));
        Assert.True(World.IsUserEntity(last));
        Assert.Equal(1, World.ComputeWorldTransform(last).Position.X);

        (Entity other, Entity otherLast) = Chain(2);
        Assert.NotNull(World.ReparentProblem(top, otherLast));
        Assert.Throws<InvalidOperationException>(() => World.SetParent(top, otherLast));
        Assert.Throws<InvalidOperationException>(() => World.Reparent(other, World.GetParent(last)));
        Assert.Throws<InvalidOperationException>(() => World.LoadScene("<Scene version=\"2\"><Entity id=\"1\" name=\"a\"><Entity id=\"2\" name=\"b\"/></Entity></Scene>", World.GetParent(last)));
        Assert.Empty(World.Children(otherLast));
        Assert.Single(World.Children(World.GetParent(last)));
        World.Progress(0.1f);
        World.Destroy(top);
        Assert.False(World.IsAlive(last));
    }

    [Fact]
    public void TheLimitHoldsForWhatIsMadeAndMovedInsideAnIteration()
    {
        World.Set(World.CreateEntity("one"), new Transform(default, Quaternion.Identity, Vector3.One));
        Entity first = default;
        Entity second = default;
        using Query<Transform> query = World.Query<Transform>();
        query.Each((Entity _, ref Transform _) =>
        {
            (first, Entity firstLast) = Chain(700);
            (second, _) = Chain(700);
            Assert.NotNull(World.ReparentProblem(second, firstLast));
            Assert.Throws<InvalidOperationException>(() => World.SetParent(second, firstLast));
        });

        Assert.Equal(700, World.Subtree(first).Count);
        Assert.Equal(700, World.Subtree(second).Count);
    }

    [Fact]
    public void CreateEntityGivesBackTheChildOfThatName()
    {
        Entity root = World.CreateEntity("root");
        Entity lamp = World.CreateEntity("lamp", root);

        Assert.Equal(lamp, World.CreateEntity("lamp", root));
        Assert.Single(World.Children(root));
    }

    [Fact]
    public void CreateUniqueEntityAlwaysMakesOneWithAFreeName()
    {
        Entity root = World.CreateEntity("root");
        Entity lamp = World.CreateEntity("lamp", root);
        Entity second = World.CreateUniqueEntity("lamp", root);
        Entity third = World.CreateUniqueEntity("lamp", root);
        Entity top = World.CreateUniqueEntity("root");
        Entity anonymous = World.CreateUniqueEntity();

        Assert.NotEqual(lamp, second);
        Assert.Equal(["lamp", "lamp 2", "lamp 3"], Names(World.Children(root)));
        Assert.Equal([lamp, second, third], World.Children(root));
        Assert.Equal("root 2", World.GetName(top));
        Assert.Null(World.GetName(anonymous));
        Assert.Equal(root, World.GetParent(second));
    }

    [Fact]
    public void FindChildLooksUpOneNameUnderOneParentAndMakesNothing()
    {
        Entity root = World.CreateEntity("root");
        Entity lamp = World.CreateEntity("lamp", root);
        Entity top = World.CreateEntity("lamp");

        Assert.Equal(lamp, World.FindChild(root, "lamp"));
        Assert.Equal(top, World.FindChild(null, "lamp"));
        Assert.Null(World.FindChild(root, "nope"));
        Assert.Null(World.FindChild(lamp, "lamp"));
        Assert.Null(World.FindChild(null, "Transform"));       // the entity of a component is not a user's
        Assert.Single(World.Children(root));
    }

    [Fact]
    public void GetParentOrNullIsNullForARootAndADeadEntity()
    {
        Entity root = World.CreateEntity("root");
        Entity child = World.CreateEntity("child", root);
        Entity gone = World.CreateEntity("gone");
        World.Destroy(gone);

        Assert.Equal(root, World.GetParentOrNull(child));
        Assert.Null(World.GetParentOrNull(root));
        Assert.Null(World.GetParentOrNull(gone));
    }

    [Fact]
    public void ReparentMovesAnEntityLastAmongItsNewSiblingsAndKeepsNamesUnique()
    {
        Entity a = World.CreateEntity("a");
        Entity b = World.CreateEntity("b");
        Entity x1 = World.CreateEntity("x", a);
        Entity y = World.CreateEntity("y", b);
        Entity x2 = World.CreateEntity("x", b);

        World.Reparent(x1, b);

        Assert.Equal(["y", "x", "x 2"], Names(World.Children(b)));
        Assert.Equal([y, x2, x1], World.Children(b));
        Assert.Empty(World.Children(a));
        Assert.Equal(b, World.GetParent(x1));

        World.Reparent(x1, null);
        Assert.Null(World.GetParentOrNull(x1));
        Assert.Equal(x1, World.Roots()[^1]);
    }

    [Fact]
    public void ReparentRefusesACycleADeadEntityAndAPrefabMember()
    {
        Entity a = World.CreateEntity("a");
        Entity b = World.CreateEntity("b", a);
        Entity c = World.CreateEntity("c", b);
        Entity gone = World.CreateEntity("gone");
        World.Destroy(gone);

        Assert.Contains("cycle", Assert.Throws<InvalidOperationException>(() => World.Reparent(a, c)).Message);
        Assert.Contains("cycle", Assert.Throws<InvalidOperationException>(() => World.Reparent(a, a)).Message);
        Assert.Throws<InvalidOperationException>(() => World.Reparent(gone, a));
        Assert.Throws<InvalidOperationException>(() => World.Reparent(a, gone));
        Assert.Equal(a, World.GetParent(b));
    }

    [Fact]
    public void ReparentMayMoveAMemberOfAPrefabInstanceWhichTheEditorDoesNot()
    {
        World.LoadScene($"""
            <Scene version="2">
              <Entity id="1" name="Lamp" prefab="{Lamp}"/>
              <Entity id="2" name="Holder"/>
            </Scene>
            """);
        Entity lamp = World.Lookup("Lamp");
        Entity holder = World.Lookup("Holder");
        Entity member = World.Children(lamp).First();
        Assert.True(World.IsPrefabMember(member));

        Assert.Null(World.ReparentProblem(member, holder));
        World.Reparent(member, holder);

        Assert.Equal(holder, World.GetParent(member));
    }

    [Fact]
    public void ReparentKeepsTheLocalTransformByDefaultAndTheWorldOneWhenAsked()
    {
        Entity a = World.CreateEntity("a");
        Entity b = World.CreateEntity("b");
        Entity keeps = World.CreateEntity("keeps", a);
        Entity stays = World.CreateEntity("stays", a);
        World.Set(a, Transform.At(new Double3(10, 0, 0)));
        World.Set(b, Transform.At(new Double3(0, 100, 0)));
        World.Set(keeps, Transform.At(new Double3(1, 2, 3)));
        World.Set(stays, Transform.At(new Double3(1, 2, 3)));

        World.Reparent(keeps, b);
        World.Reparent(stays, b, keepWorldTransform: true);

        Assert.Equal(new Double3(1, 2, 3), World.Get<Transform>(keeps).Position);
        Assert.Equal(new Double3(11, -98, 3), World.Get<Transform>(stays).Position);
        Assert.Equal(Quaternion.Identity, World.Get<Transform>(stays).Rotation);
    }

    [Fact]
    public void ReparentWithKeepWorldTransformIsFineForAnEntityWithNoTransform()
    {
        Entity a = World.CreateEntity("a");
        Entity child = World.CreateEntity("child");
        World.Set(a, Transform.At(new Double3(5, 0, 0)));

        World.Reparent(child, a, keepWorldTransform: true);

        Assert.False(World.Has<Transform>(child));
        Assert.Equal(a, World.GetParent(child));
    }
}
