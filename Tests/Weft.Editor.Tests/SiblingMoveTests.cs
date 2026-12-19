using System.Linq;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Moving entities among their siblings in the hierarchy: before or after one, to another parent at a place, the keyboard step, one undo step each, and the prefab instance rule.</summary>
[Collection("editor")]
public sealed class SiblingMoveTests
{
    private const string LampPath = "res://prefabs/lamp.wprf";
    private const string LampUid = "uid://3c5v7b9n1m2kx";

    private static string[] Names(World world, System.Collections.Generic.IEnumerable<Entity> entities) => [.. entities.Select(e => world.GetName(e) ?? "-")];

    private static Entity Named(EditorProject project, string name, Entity parent = default)
    {
        Entity e = project.CreateEmpty(parent);
        project.Rename(e, name);
        return e;
    }

    [Fact]
    public void AnEntityMovesBeforeASiblingInOneUndoableStep()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        World world = rig.World;
        Entity a = Named(project, "a");
        Named(project, "b");
        Entity c = Named(project, "c");
        int steps = project.History.Steps.Count;

        Assert.True(project.Move([c], default, a, out string? refusal));

        Assert.Null(refusal);
        Assert.Equal(["c", "a", "b"], Names(world, world.Roots()));
        Assert.Equal(steps + 1, project.History.Steps.Count);
        Assert.Equal("Move c", project.History.UndoName);
        project.History.Undo();
        Assert.Equal(["a", "b", "c"], Names(world, world.Roots()));
        project.History.Redo();
        Assert.Equal(["c", "a", "b"], Names(world, world.Roots()));
    }

    [Fact]
    public void MovingToTheEndOrToWhereItIsAlreadyDoesNothingOrGoesLast()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        World world = rig.World;
        Entity a = Named(project, "a");
        Entity b = Named(project, "b");
        Named(project, "c");

        Assert.False(project.Move([b], default, world.Roots()[2], out _));          // before c: where it is
        Assert.False(project.Move([a], default, b, out _));                         // before b: where it is
        Assert.True(project.Move([a], default, default, out _));                    // the end
        Assert.Equal(["b", "c", "a"], Names(world, world.Roots()));
    }

    [Fact]
    public void SeveralSelectedEntitiesKeepTheirOrderInTheHierarchyWhateverTheOrderTheyWereGiven()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        World world = rig.World;
        Entity a = Named(project, "a");
        Entity b = Named(project, "b");
        Entity c = Named(project, "c");
        Entity d = Named(project, "d");

        Assert.True(project.Move([d, b], default, a, out _));

        Assert.Equal(["b", "d", "a", "c"], Names(world, world.Roots()));
        Assert.Equal("Move 2 entities", project.History.UndoName);
        project.History.Undo();
        Assert.Equal(["a", "b", "c", "d"], Names(world, world.Roots()));
        Assert.Equal([a, b, c, d], world.Roots());
    }

    [Fact]
    public void MovingToAnotherParentAtAPlaceKeepsBothOrdersAndUndoPutsItBack()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        World world = rig.World;
        Entity p = Named(project, "p");
        Entity q = Named(project, "q");
        Named(project, "a", p);
        Entity b = Named(project, "b", p);
        Named(project, "c", p);
        Named(project, "x", q);
        Entity y = Named(project, "y", q);

        Assert.True(project.Move([b], q, y, out _));

        Assert.Equal(["a", "c"], Names(world, world.Children(p)));
        Assert.Equal(["x", "b", "y"], Names(world, world.Children(q)));
        Assert.Equal(q, world.GetParent(b));
        project.History.Undo();
        Assert.Equal(["a", "b", "c"], Names(world, world.Children(p)));
        Assert.Equal(["x", "y"], Names(world, world.Children(q)));
        project.History.Redo();
        Assert.Equal(["x", "b", "y"], Names(world, world.Children(q)));
    }

    [Fact]
    public void AnEntityCannotGoBeforeOneOfItsOwnDescendants()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity a = Named(project, "a");
        Entity child = Named(project, "child", a);

        Assert.False(project.CanMove([a], a, child, out string? why));

        Assert.NotNull(why);
    }

    [Fact]
    public void TheKeyboardStepMovesTheSelectionPastItsNeighbourAndStopsAtTheEnds()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        World world = rig.World;
        Entity a = Named(project, "a");
        Entity b = Named(project, "b");
        Entity c = Named(project, "c");
        Entity d = Named(project, "d");

        project.Selected.Set([b, c]);
        Assert.True(project.MoveSelection(-1, out _));
        Assert.Equal(["b", "c", "a", "d"], Names(world, world.Roots()));
        Assert.False(project.MoveSelection(-1, out _));                             // at the top: nothing
        Assert.True(project.MoveSelection(1, out _));
        Assert.Equal(["a", "b", "c", "d"], Names(world, world.Roots()));
        Assert.Equal("Move 2 entities down", project.History.UndoName);

        project.History.Undo();
        Assert.Equal(["b", "c", "a", "d"], Names(world, world.Roots()));
        project.Selected.Set([d, a]);                                               // separated: each one moves
        Assert.True(project.MoveSelection(-1, out _));
        Assert.Equal(["b", "a", "d", "c"], Names(world, world.Roots()));
    }

    [Fact]
    public void WhatWasAddedToAnInstanceCanBeReorderedButNotItsPartsOrAheadOfThem()
    {
        using var rig = new ProjectRig();
        rig.Write("game/prefabs/lamp.wprf", $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Prefab version="1" uid="{LampUid}" nextId="4">
              <Entity id="1" name="Lamp">
                <Entity id="2" name="Bulb"/>
                <Entity id="3" name="Base"/>
              </Entity>
            </Prefab>
            """);
        EditorProject project = rig.Project;
        project.NotifyAssetsChanged();
        World world = rig.World;
        Assert.True(project.TryInstantiatePrefab(LampPath, default, null, out Entity lamp, out string? error), error);
        Entity sign = Named(project, "Sign", lamp);
        Entity cord = Named(project, "Cord", lamp);
        Entity bulb = world.Children(lamp).Single(e => world.GetName(e) == "Bulb");
        Assert.Equal(["Bulb", "Base", "Sign", "Cord"], Names(world, world.Children(lamp)));

        Assert.True(project.Move([cord], lamp, sign, out _));                       // among what was added
        Assert.Equal(["Bulb", "Base", "Cord", "Sign"], Names(world, world.Children(lamp)));
        Assert.False(project.Move([sign], lamp, bulb, out string? ahead));          // before a part of the prefab
        Assert.Equal(SiblingMoves.PrefabOrderRefusal, ahead);
        Assert.False(project.Move([bulb], lamp, default, out string? last));        // a part to the end
        Assert.NotNull(last);
        Assert.Equal(["Bulb", "Base", "Cord", "Sign"], Names(world, world.Children(lamp)));

        project.Selected.Set([sign]);
        Assert.True(project.MoveSelection(-1, out _));
        Assert.False(project.MoveSelection(-1, out string? up));                    // up past the parts
        Assert.Equal(SiblingMoves.PrefabOrderRefusal, up);
        Assert.Equal(["Bulb", "Base", "Sign", "Cord"], Names(world, world.Children(lamp)));
    }
}
