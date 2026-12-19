using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Ecs.Tests;

/// <summary>The order of siblings: how it is kept (in memory, in a scene, by a snapshot) and the rule for the children of a prefab instance.</summary>
public sealed class SiblingOrderTests : PrefabTestBase
{
    private string[] Names(IEnumerable<Entity> entities) => [.. entities.Select(e => World.GetName(e) ?? "-")];

    private Entity Make(string name, Entity parent = default) => World.CreateEntity(name, parent);

    private static string[] Names(World world, IEnumerable<Entity> entities) => [.. entities.Select(e => world.GetName(e) ?? "-")];

    [Fact]
    public void AnUntouchedWorldListsSiblingsInCreationOrderAndNewOnesGoLast()
    {
        Entity parent = Make("parent");
        Make("a", parent);
        Make("b", parent);
        Make("c", parent);

        Assert.Equal(["a", "b", "c"], Names(World.Children(parent)));
        Assert.Equal(["parent"], Names(World.Roots()));

        World.SetSiblingIndex(World.Lookup("parent.c"), 0);
        Entity d = Make("d", parent);

        Assert.Equal(["c", "a", "b", "d"], Names(World.Children(parent)));
        Assert.Equal(3, World.GetSiblingIndex(d));
    }

    [Fact]
    public void SetSiblingIndexMovesOneAndKeepsTheOthersInOrder()
    {
        Entity parent = Make("parent");
        Entity a = Make("a", parent);
        Entity b = Make("b", parent);
        Entity c = Make("c", parent);
        Entity d = Make("d", parent);

        World.SetSiblingIndex(d, 1);
        Assert.Equal(["a", "d", "b", "c"], Names(World.Children(parent)));
        World.SetSiblingIndex(a, 99);                                      // past the end: last
        Assert.Equal(["d", "b", "c", "a"], Names(World.Children(parent)));
        World.SetSiblingIndex(c, -5);                                      // before the start: first
        Assert.Equal(["c", "d", "b", "a"], Names(World.Children(parent)));
        Assert.Equal([2, 0, 1, 3], [World.GetSiblingIndex(b), World.GetSiblingIndex(c), World.GetSiblingIndex(d), World.GetSiblingIndex(a)]);
    }

    [Fact]
    public void TheTopLevelEntitiesCanBeOrderedToo()
    {
        Entity a = Make("a");
        Make("b");
        Make("c");

        World.SetSiblingIndex(a, 2);

        Assert.Equal(["b", "c", "a"], Names(World.Roots()));
        World.SetChildOrder(default, [World.Lookup("c")]);
        Assert.Equal(["c", "b", "a"], Names(World.Roots()));                // the ones not listed follow in the order they had
    }

    [Fact]
    public void ASetOfChildrenThatIsNotAllChildrenIsRefused()
    {
        Entity p = Make("p");
        Entity q = Make("q");
        Entity x = Make("x", p);

        Assert.Throws<ArgumentException>(() => World.SetChildOrder(q, [x]));
    }

    [Fact]
    public void MovingAnEntityToAnotherParentPutsItLastThereAndKeepsTheOthersOrder()
    {
        Entity p = Make("p");
        Entity q = Make("q");
        Make("a", p);
        Entity b = Make("b", p);
        Make("c", p);
        Make("x", q);
        Make("y", q);
        World.SetSiblingIndex(World.Lookup("p.c"), 0);                      // p: c a b
        World.SetSiblingIndex(World.Lookup("q.y"), 0);                      // q: y x

        World.SetParent(b, q);

        Assert.Equal(["c", "a"], Names(World.Children(p)));
        Assert.Equal(["y", "x", "b"], Names(World.Children(q)));
    }

    [Fact]
    public void ACopyGoesLastAndItsChildrenKeepTheirOrder()
    {
        Entity p = Make("p");
        Entity a = Make("a", p);
        Make("m", a);
        Make("n", a);
        Make("b", p);
        World.SetSiblingIndex(World.Lookup("p.a.n"), 0);
        World.SetSiblingIndex(a, 1);                                        // p: b a ; a: n m

        Entity copy = World.Clone(a);

        Assert.Equal(["b", "a", "a (copy)"], Names(World.Children(p)));
        Assert.Equal(["n (copy)", "m (copy)"], Names(World.Children(copy)));
    }

    [Fact]
    public void ASnapshotBringsTheOrderBack()
    {
        Entity p = Make("p");
        Make("a", p);
        Make("b", p);
        Make("c", p);
        WorldSnapshot before = World.Snapshot();

        World.SetSiblingIndex(World.Lookup("p.c"), 0);
        Assert.Equal(["c", "a", "b"], Names(World.Children(p)));
        WorldSnapshot after = World.Snapshot();

        World.Restore(before);
        Assert.Equal(["a", "b", "c"], Names(World.Children(p)));
        World.Restore(after);
        Assert.Equal(["c", "a", "b"], Names(World.Children(p)));
    }

    [Fact]
    public void ADeletedBranchComesBackInItsPlace()
    {
        Entity p = Make("p");
        Make("a", p);
        Entity b = Make("b", p);
        Make("c", p);
        World.SetSiblingIndex(b, 0);                                        // b a c
        WorldSnapshot branch = World.SnapshotTree(b);

        World.Destroy(b);
        Assert.Equal(["a", "c"], Names(World.Children(p)));
        World.RestoreEntities(branch);

        Assert.Equal(["b", "a", "c"], Names(World.Children(p)));
    }

    [Fact]
    public void ASceneWritesItsEntitiesInTheirOrderAndReadsThemBackInIt()
    {
        Entity p = Make("p");
        Make("a", p);
        Make("b", p);
        Make("c", p);
        Make("last");
        World.SetSiblingIndex(World.Lookup("p.c"), 0);
        World.SetSiblingIndex(World.Lookup("last"), 0);                     // top level: last p

        string text = World.SaveScene();

        Assert.DoesNotContain("SiblingOrder", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("name=\"last\"", StringComparison.Ordinal) < text.IndexOf("name=\"p\"", StringComparison.Ordinal));
        Assert.True(text.IndexOf("name=\"c\"", StringComparison.Ordinal) < text.IndexOf("name=\"a\"", StringComparison.Ordinal));
        using World again = OtherWorld();
        again.LoadScene(text);
        Assert.Equal(["last", "p"], Names(again, again.Roots()));
        Assert.Equal(["c", "a", "b"], Names(again, again.Children(again.Lookup("p"))));
        Assert.Equal(text, again.SaveScene());                              // and the next save writes the same
    }

    [Fact]
    public void ReusedEntityIdsDoNotChangeTheOrder()
    {
        // Flecs gives the numbers of deleted entities to the next ones made, last deleted first: the order of ids is not the order of creation.
        Entity[] spare = [Make("s1"), Make("s2"), Make("s3"), Make("s4")];
        foreach (Entity entity in spare)
        {
            World.Destroy(entity);
        }

        Entity p = Make("p");
        Make("a", p);
        Make("b", p);
        Make("c", p);
        Assert.Equal(["a", "b", "c"], Names(World.Children(p)));

        World.LoadScene("""
            <Scene version="2">
              <Entity id="1" name="one"><Entity id="2" name="x"/><Entity id="3" name="y"/><Entity id="4" name="z"/></Entity>
              <Entity id="5" name="two"/>
            </Scene>
            """);

        Assert.Equal(["p", "one", "two"], Names(World.Roots()));
        Assert.Equal(["x", "y", "z"], Names(World.Children(World.Lookup("one"))));
        WorldSnapshot snapshot = World.Snapshot();
        World.Restore(snapshot);
        Assert.Equal(["x", "y", "z"], Names(World.Children(World.Lookup("one"))));
    }

    [Fact]
    public void ASceneWrittenBeforeOrderingKeepsItsDocumentOrder()
    {
        World.LoadScene("""
            <Scene version="2">
              <Entity id="1" name="zebra"><Entity id="2" name="y"/><Entity id="3" name="b"/><Entity id="4" name="x"/></Entity>
              <Entity id="5" name="apple"/>
            </Scene>
            """);

        Assert.Equal(["zebra", "apple"], Names(World.Roots()));
        Assert.Equal(["y", "b", "x"], Names(World.Children(World.Lookup("zebra"))));
    }

    [Fact]
    public void AnEntityMadeByAScriptGoesLastAfterAReorder()
    {
        Entity p = Make("p");
        Entity a = Make("a", p);
        Make("b", p);
        World.SetSiblingIndex(a, 1);

        Make("c", p);
        Make("d", p);

        Assert.Equal(["b", "a", "c", "d"], Names(World.Children(p)));
    }

    // ---- Prefab instances ----

    private Entity LoadCorner(string extra = "")
    {
        World.LoadScene($"""
            <Scene version="2">
              <Entity id="1" name="Scene root">
                <Entity id="2" name="Corner" prefab="{Corner}">
                  {extra}
                </Entity>
                <Entity id="3" name="Switch"/>
              </Entity>
            </Scene>
            """);
        return World.Lookup("Scene root.Corner");
    }

    [Fact]
    public void AnInstanceMovesAmongItsSceneSiblings()
    {
        Entity corner = LoadCorner();
        Entity root = World.Lookup("Scene root");
        Assert.Equal(["Corner", "Switch"], Names(World.Children(root)));

        World.SetSiblingIndex(corner, 1);
        string text = World.SaveScene();
        using World again = OtherWorld();
        again.LoadScene(text);

        Assert.Equal(["Switch", "Corner"], Names(again, again.Children(again.Lookup("Scene root"))));
        Assert.True(again.IsPrefabInstance(again.Lookup("Scene root.Corner")));
        Assert.Equal(text, again.SaveScene());
    }

    [Fact]
    public void TheRuleKeepsPrefabMembersFirstAndInTheirOrder()
    {
        Entity corner = LoadCorner("""
            <Entity id="10" name="Sign"/>
            <Entity id="11" name="Cord"/>
            """);
        List<Entity> kids = World.Children(corner);
        Assert.Equal(["Lamp", "Lamp 2", "Bench", "Sign", "Cord"], Names(kids));
        Entity lamp = kids[0], lamp2 = kids[1], bench = kids[2], sign = kids[3], cord = kids[4];
        Assert.True(World.IsPrefabMember(lamp));
        Assert.False(World.IsPrefabMember(sign));

        Assert.True(World.IsOrderAllowed(corner, [lamp, lamp2, bench, cord, sign]));    // what was added can change places
        Assert.False(World.IsOrderAllowed(corner, [lamp2, lamp, bench, sign, cord]));   // a member cannot
        Assert.False(World.IsOrderAllowed(corner, [lamp, lamp2, sign, bench, cord]));   // nor can what was added go before one
        Assert.True(World.IsOrderAllowed(World.Lookup("Scene root"), [World.Lookup("Scene root.Switch"), corner]));
    }

    [Fact]
    public void WhatWasAddedToAnInstanceKeepsItsOrderThroughSavingAndLoading()
    {
        Entity corner = LoadCorner("""
            <Entity id="10" name="Sign"/>
            <Entity id="11" name="Cord"/>
            <Entity id="12" name="Mat"/>
            """);
        World.SetSiblingIndex(World.Children(corner).Single(c => World.GetName(c) == "Mat"), 3);   // Lamp, Lamp 2, Bench, Mat, Sign, Cord
        Assert.Equal(["Lamp", "Lamp 2", "Bench", "Mat", "Sign", "Cord"], Names(World.Children(corner)));

        string text = World.SaveScene();
        using World again = OtherWorld();
        again.LoadScene(text);

        Assert.Equal(["Lamp", "Lamp 2", "Bench", "Mat", "Sign", "Cord"], Names(again, again.Children(again.Lookup("Scene root.Corner"))));
        Assert.Equal(text, again.SaveScene());
    }

    [Fact]
    public void ReorderingAddedEntitiesIsNotAnOverrideAndRevertingRemovesThemAsBefore()
    {
        Entity corner = LoadCorner("""
            <Entity id="10" name="Sign"/>
            <Entity id="11" name="Cord"/>
            """);
        int before = World.PrefabOverrides(corner).Count;

        World.SetSiblingIndex(World.Children(corner).Single(c => World.GetName(c) == "Cord"), 3);
        Assert.Equal(before, World.PrefabOverrides(corner).Count);

        World.RevertAllOverrides(corner);

        Assert.Equal(["Lamp", "Lamp 2", "Bench"], Names(World.Children(corner)));
    }

    [Fact]
    public void ApplyingAddedEntitiesToThePrefabKeepsWhatTheSceneHeld()
    {
        Entity corner = LoadCorner("""
            <Entity id="10" name="Sign"/>
            <Entity id="11" name="Cord"/>
            """);
        World.SetSiblingIndex(World.Children(corner).Single(c => World.GetName(c) == "Cord"), 3);   // Lamp, Lamp 2, Bench, Cord, Sign

        World.ApplyAllOverrides(corner);

        Assert.Equal(["Lamp", "Lamp 2", "Bench", "Cord", "Sign"], Names(World.Children(corner)));
        string saved = World.SaveScene();
        using World again = OtherWorld();
        again.LoadScene(saved);
        Assert.Equal(["Lamp", "Lamp 2", "Bench", "Cord", "Sign"], Names(again, again.Children(again.Lookup("Scene root.Corner"))));
    }
}
