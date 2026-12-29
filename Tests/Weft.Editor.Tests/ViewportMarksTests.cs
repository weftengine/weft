using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Editor.Tests;

/// <summary>Hiding and locking entities in the Viewport: the plain mark set, picking, box selection, icons, surface snap, helpers and project lifetime.</summary>
[Collection("editor")]
public sealed class ViewportMarksTests
{
    private sealed class NoColliderModels : IColliderGizmoSource
    {
        public bool TryGetBounds(uint model, out Vector3 min, out Vector3 max)
        {
            min = max = default;
            return false;
        }

        public Weft.Content.Models.ModelCollision? CollisionOf(uint model) => null;
    }

    [Fact]
    public void MarksTrackSelfAndInheritedStateToggleAndClear()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var world = new World();
        var marks = new ViewportMarks(() => world);
        Entity parent = world.CreateEntity("Parent");
        Entity child = world.CreateEntity("Child", parent);
        Entity grand = world.CreateEntity("Grand", child);
        Entity other = world.CreateEntity("Other");

        Assert.False(marks.Any);
        Assert.True(marks.IsVisible(parent));
        Assert.True(marks.IsPickable(grand));

        // Hiding a parent hides its children and grandchildren without marking them themselves.
        marks.SetHidden(parent, true);
        Assert.True(marks.HasHidden);
        Assert.True(marks.IsHiddenSelf(parent));
        Assert.False(marks.IsHiddenByParent(parent));
        Assert.True(marks.IsHidden(parent));
        Assert.False(marks.IsHiddenSelf(child));
        Assert.True(marks.IsHiddenByParent(child));
        Assert.True(marks.IsHidden(child));
        Assert.False(marks.IsHiddenSelf(grand));
        Assert.True(marks.IsHiddenByParent(grand));
        Assert.True(marks.IsHidden(grand));
        Assert.False(marks.IsHidden(other));
        Assert.False(marks.IsPickable(grand));

        // Showing the child while the parent is hidden leaves it hidden; marking the child itself keeps it hidden after the parent is shown.
        marks.SetHidden(child, false);
        Assert.True(marks.IsHidden(child));
        marks.SetHidden(child, true);
        marks.SetHidden(parent, false);
        Assert.False(marks.IsHidden(parent));
        Assert.True(marks.IsHiddenSelf(child));
        Assert.True(marks.IsHiddenByParent(grand));

        // Locking propagates the same way.
        marks.SetLocked(parent, true);
        Assert.True(marks.HasLocked);
        Assert.True(marks.IsLockedSelf(parent));
        Assert.False(marks.IsLockedByParent(other));
        Assert.True(marks.IsLockedByParent(child));
        Assert.True(marks.IsLocked(grand));
        Assert.False(marks.IsPickable(parent));
        Assert.False(marks.IsPickable(grand));
        Assert.True(marks.IsVisible(parent));

        // Toggle hides when not all are hidden themselves, and shows when all are.
        Assert.True(marks.ToggleHidden([child, other]));
        Assert.True(marks.IsHiddenSelf(child));
        Assert.True(marks.IsHiddenSelf(other));
        Assert.True(marks.AllHiddenSelf([child, other]));
        Assert.False(marks.ToggleHidden([child, other]));
        Assert.False(marks.IsHiddenSelf(child));
        Assert.False(marks.IsHiddenSelf(other));

        marks.Clear();
        Assert.False(marks.Any);
        Assert.True(marks.IsVisible(parent));
        Assert.True(marks.IsPickable(grand));
    }

    [Fact]
    public void PickingAndSurfaceSnapSkipHiddenAndLockedEntitiesAndHitWhatIsBehind()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var world = new World();
        var marks = new ViewportMarks(() => world);

        Entity front = world.CreateEntity("Front");
        Entity middle = world.CreateEntity("Middle");
        Entity back = world.CreateEntity("Back");
        world.Set(front, Transform.At(new Double3(0, 0, -2)));
        world.Set(middle, Transform.At(new Double3(0, 0, -5)));
        world.Set(back, Transform.At(new Double3(0, 0, -10)));
        world.Set(front, new ModelRenderer { Model = 1 });
        world.Set(middle, new ModelRenderer { Model = 1 });
        world.Set(back, new ModelRenderer { Model = 1 });
        world.Progress(0f);

        static (Vector3 Min, Vector3 Max)? Box(uint _) => (new Vector3(-1f), new Vector3(1f));
        static IReadOnlyList<ModelPart>? Parts(uint _) => [new ModelPart(Matrix4x4.Identity, new Vector3(-1f), new Vector3(1f), 0)];
        var ray = new PickRay(Double3.Zero, new Vector3(0, 0, -1));

        Assert.Equal(front, Picking.Pick(world, ray, Box, include: marks.PickableFilter));
        Assert.Equal(front, Picking.PickPart(world, ray, Parts, include: marks.PickableFilter)?.Entity);
        Assert.Equal(new Double3(0, 0, -1), SurfaceSnap.Under(world, ray, Box, [], marks.PickableFilter)?.Point);

        // Lock the front entity: picks, parts and surface snap pass through it to the middle one.
        marks.SetLocked(front, true);
        Assert.Equal(middle, Picking.Pick(world, ray, Box, include: marks.PickableFilter));
        Assert.Equal(middle, Picking.PickPart(world, ray, Parts, include: marks.PickableFilter)?.Entity);
        Assert.Equal(new Double3(0, 0, -4), SurfaceSnap.Under(world, ray, Box, [], marks.PickableFilter)?.Point);

        // Hide the middle entity: picks, parts and surface snap pass through it to the back one.
        marks.SetHidden(middle, true);
        Assert.Equal(back, Picking.Pick(world, ray, Box, include: marks.PickableFilter));
        Assert.Equal(back, Picking.PickPart(world, ray, Parts, include: marks.PickableFilter)?.Entity);
        Assert.Equal(new Double3(0, 0, -9), SurfaceSnap.Under(world, ray, Box, [], marks.PickableFilter)?.Point);

        // Box selection leaves out both the locked and the hidden entity.
        var camera = new Camera { Position = Double3.Zero, Yaw = 0f, Pitch = 0f, VerticalFov = MathF.PI / 3f, Near = 0.1f };
        var size = new Vector2(200f, 200f);
        List<Entity> all = Picking.InRect(world, camera, size, Vector2.Zero, size, Box);
        Assert.Equal(3, all.Count);
        List<Entity> picked = Picking.InRect(world, camera, size, Vector2.Zero, size, Box, marks.PickableFilter);
        Assert.Equal([back], picked);
    }

    [Fact]
    public void IconsHideHiddenEntitiesAndClickPastLockedOnes()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var world = new World();
        var marks = new ViewportMarks(() => world);

        Entity nearLight = world.CreateEntity("Near");
        Entity farLight = world.CreateEntity("Far");
        world.Set(nearLight, Transform.At(new Double3(0, 0, -2)));
        world.Set(farLight, Transform.At(new Double3(0, 0, -6)));
        world.Set(nearLight, Light.Point(Vector3.One, 10f, 5f));
        world.Set(farLight, Light.Point(Vector3.One, 10f, 5f));
        world.Progress(0f);

        var camera = new Camera { Position = Double3.Zero, Yaw = 0f, Pitch = 0f, VerticalFov = MathF.PI / 3f, Near = 0.1f };
        var size = new Vector2(200f, 200f);
        var center = new Vector2(100f, 100f);

        // Locked: still drawn by Layout, skipped by HitTest so clicks reach the icon behind.
        marks.SetLocked(nearLight, true);
        List<SceneIcon> icons = SceneIcons.Layout(world, camera, size, 16f, marks.VisibleFilter);
        Assert.Equal(2, icons.Count);
        Assert.Equal(farLight, SceneIcons.HitTest(icons, center, 20f, marks.PickableFilter));

        // Hidden: omitted from Layout entirely.
        marks.SetHidden(nearLight, true);
        icons = SceneIcons.Layout(world, camera, size, 16f, marks.VisibleFilter);
        Assert.Equal([farLight], icons.ConvertAll(static i => i.Entity));
    }

    [Fact]
    public void HelpersAndColliderGizmosSkipHiddenEntities()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity light = project.CreatePointLight(default, new Double3(0, 2, 0));
        rig.World.Set(light, new Collider { Shape = ColliderShape.Box, Size = Vector3.One });
        rig.World.Progress(0f);

        var debug = new DebugDraw();
        project.Marks.SetHidden(light, true);

        EditorHelpers.Draw(rig.World, project.Session.Models, debug, project.Selected, include: project.Marks.VisibleFilter);
        Assert.True(debug.IsEmpty);
        Assert.Equal(0, ColliderGizmos.Draw(debug, rig.World, new NoColliderModels(), ColliderGizmoMode.All, [light], project.Marks.VisibleFilter));

        project.Marks.SetHidden(light, false);
        EditorHelpers.Draw(rig.World, project.Session.Models, debug, project.Selected, include: project.Marks.VisibleFilter);
        Assert.False(debug.IsEmpty);
        Assert.Equal(1, ColliderGizmos.Draw(debug, rig.World, new NoColliderModels(), ColliderGizmoMode.All, [light], project.Marks.VisibleFilter));
    }

    [Fact]
    public void MarksDoNotDirtyOrChangeTheSceneSurvivePlayStopUndoRedoAndClearOnSceneChange()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();
        Entity b = project.CreateEmpty();
        project.SaveSceneAs("res://scenes/level");
        string beforeXml = rig.World.SaveScene();
        Assert.False(project.Dirty);

        project.Marks.SetHidden(a, true);
        project.Marks.SetLocked(b, true);
        Assert.False(project.Dirty);
        Assert.Equal(beforeXml, rig.World.SaveScene());

        // Play and Stop keep the marks for the edited world.
        Assert.True(project.Play(), project.PlayError);
        project.Stop();
        Assert.True(project.Marks.IsHiddenSelf(a));
        Assert.True(project.Marks.IsLockedSelf(b));

        // Delete and undo brings back the same id, so its mark is still there.
        project.Delete(a);
        Assert.False(rig.World.IsAlive(a));
        project.History.Undo();
        Assert.True(rig.World.IsAlive(a));
        Assert.True(project.Marks.IsHiddenSelf(a));

        // Opening another scene clears the marks.
        project.OpenScene("res://scenes/level.wscn");
        Assert.False(project.Marks.Any);

        // New scene also clears the marks.
        project.Marks.SetHidden(rig.World.Roots()[0], true);
        project.NewScene();
        Assert.False(project.Marks.Any);
    }
}
