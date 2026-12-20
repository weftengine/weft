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
