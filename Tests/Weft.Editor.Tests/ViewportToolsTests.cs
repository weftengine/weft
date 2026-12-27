using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Audio;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Native.CImGui;
using Weft.Native.ImGuizmo;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

[Collection("editor")]
public sealed class ViewportToolsTests
{
    private static (Vector3 Min, Vector3 Max)? UnitBox(uint model) => model == 1 ? (new Vector3(-1, -1, -1), new Vector3(1, 1, 1)) : null;

    [Fact]
    public void SurfaceSnapRestsASelectionOnAModelFaceOrTheGroundInDoublePrecision()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;

        // A platform 10,000 km from the origin whose top face sits at y = 2.
        Double3 basePos = new(1e7, 0, -1e7);
        Entity floor = project.CreateEmpty(default, basePos + new Double3(0, 1, 0));
        rig.World.Set(floor, new ModelRenderer { Model = 1 });

        Entity prop = project.CreateEmpty(default, basePos + new Double3(0, 10, 0));
        rig.World.Set(prop, new ModelRenderer { Model = 1 });
        project.World.Progress(0f);

        // Looking straight down onto the platform ignores the moving prop itself and hits the platform's +Y face at y = 2.
        var rayOnFloor = new PickRay(basePos + new Double3(0, 20, 0), -Vector3.UnitY);
        SurfaceHit? hit = SurfaceSnap.Under(rig.World, rayOnFloor, UnitBox, [prop]);
        Assert.NotNull(hit);
        Assert.Equal(2.0, hit!.Value.Point.Y, 1e-4);
        Assert.Equal(Vector3.UnitY, hit.Value.Normal);

        // Resting the unit box (pivot at its origin, bottom corner at -1) places its origin at y = 3.
        List<Vector3> offsets = [.. Picking.Extent(rig.World, [prop], UnitBox).ConvertAll(p => p.RelativeTo(basePos + new Double3(0, 10, 0)))];
        Double3 rested = SurfaceSnap.Rest(hit.Value, offsets);
        Assert.Equal(basePos.X, rested.X, 1e-4);
        Assert.Equal(3.0, rested.Y, 1e-4);
        Assert.Equal(basePos.Z, rested.Z, 1e-4);

        // Off the platform: falls back to the ground plane (y = 0); looking up returns null.
        var rayOnGround = new PickRay(basePos + new Double3(50, 20, 0), -Vector3.UnitY);
        SurfaceHit? ground = SurfaceSnap.Under(rig.World, rayOnGround, UnitBox, [prop]);
        Assert.NotNull(ground);
        Assert.Equal(0.0, ground!.Value.Point.Y, 1e-6);
        Assert.Null(SurfaceSnap.Under(rig.World, new PickRay(basePos + new Double3(0, 5, 0), Vector3.UnitY), UnitBox, [prop]));
    }

    [Fact]
    public void SurfaceDragPlacesMultiSelectionAsOneUndoStepAndStopsIfInterrupted()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;

        Entity a = project.CreateEmpty(default, new Double3(0, 5, 0));
        Entity b = project.CreateEmpty(default, new Double3(2, 7, 0));
        rig.World.Set(a, new ModelRenderer { Model = 1 });
        rig.World.Set(b, new ModelRenderer { Model = 1 });
        project.World.Progress(0f);

        project.Selected.Set([a, b], a);
        var drag = new SurfaceDrag(project.History);
        Assert.True(drag.Begin(project.World, project.Selected.TopLevel(), project.Selected.Active, PivotMode.Center, project.Selected.Version, UnitBox));
        Assert.True(drag.Active);

        // Drag onto ground twice: both move together (b stays 2 m above a, lowest bottom touches y = 0 so a.Y == 1, b.Y == 3), sealed into one undo step.
        Assert.True(drag.Move(project.WorldRef, project.Selected.Version, editing: true, new PickRay(new Double3(10, 20, 0), -Vector3.UnitY), UnitBox));
        Assert.True(drag.Move(project.WorldRef, project.Selected.Version, editing: true, new PickRay(new Double3(15, 20, 0), -Vector3.UnitY), UnitBox));
        drag.End();
        Assert.False(drag.Active);

        Assert.Equal(1.0, rig.World.Get<Transform>(a).Position.Y, 1e-4);
        Assert.Equal(3.0, rig.World.Get<Transform>(b).Position.Y, 1e-4);

        Assert.True(project.History.Undo());
        Assert.Equal(5.0, rig.World.Get<Transform>(a).Position.Y, 1e-4);
        Assert.Equal(7.0, rig.World.Get<Transform>(b).Position.Y, 1e-4);

        // Entering play mode drops an active drag.
        Assert.True(drag.Begin(project.World, project.Selected.TopLevel(), project.Selected.Active, PivotMode.Center, project.Selected.Version, UnitBox));
        Assert.False(drag.Move(project.WorldRef, project.Selected.Version, editing: false, new PickRay(new Double3(0, 20, 0), -Vector3.UnitY), UnitBox));
        Assert.False(drag.Active);
    }

    [Fact]
    public void SceneIconsOrderByDepthPickTheFrontmostAndMatchComponentPriority()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;

        Entity farLight = project.CreatePointLight(default, new Double3(0, 0, -10));
        rig.World.Set(farLight, new Light { Kind = (byte)LightKind.Point, Color = new Vector3(1, 0.5f, 0.2f) });
        Entity nearSun = project.CreateEmpty(default, new Double3(0, 0, -5));
        rig.World.Set(nearSun, new Light { Kind = (byte)LightKind.Directional, Color = Vector3.One });
        Entity mainCam = project.CreateCamera(default, new Double3(2, 0, -6));
        rig.World.Add<MainCamera>(mainCam);
        Entity listener = project.CreateEmpty(default, new Double3(-2, 0, -6));
        rig.World.Add<AudioListener>(listener);
        Entity reverb = project.CreateEmpty(default, new Double3(0, 2, -6));
        rig.World.Add<ReverbZone>(reverb);
        Entity behind = project.CreatePointLight(default, new Double3(0, 0, 5));
        project.World.Progress(0f);

        Assert.Equal(IconId.Light, SceneIcons.IconOf(rig.World, farLight));
        Assert.Equal(IconId.Sun, SceneIcons.IconOf(rig.World, nearSun));
        Assert.Equal(IconId.MainCamera, SceneIcons.IconOf(rig.World, mainCam));
        Assert.Equal(IconId.Listener, SceneIcons.IconOf(rig.World, listener));
        Assert.Equal(IconId.Reverb, SceneIcons.IconOf(rig.World, reverb));

        var camera = new Camera { Position = Double3.Zero, Yaw = 0, Pitch = 0 };
        var size = new Vector2(800, 600);
        List<SceneIcon> icons = SceneIcons.Layout(rig.World, camera, size, margin: 16f);

        Assert.DoesNotContain(icons, i => i.Entity == behind);
        Assert.Equal(5, icons.Count);
        Assert.Equal(farLight, icons[0].Entity); // furthest drawn first
        Assert.Equal(nearSun, icons[^1].Entity); // nearest drawn last and hit first when overlapping
        Assert.Equal(nearSun, SceneIcons.HitTest(icons, new Vector2(400, 300), radius: 12f));
        Assert.Null(SceneIcons.HitTest(icons, new Vector2(10, 10), radius: 12f));
    }

    [Fact]
    public void AnEntityHasOneIconAndTheEditorsOwnHaveNone()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity parent = project.CreateEmpty(default, new Double3(0, 0, -6));
        Entity both = project.CreateCamera(parent, new Double3(0, 0, -6));      // the main camera (the first one made), which carries a light and hears
        rig.World.Set(both, new Light { Kind = (byte)LightKind.Point, Color = Vector3.One });
        rig.World.Add<AudioListener>(both);
        Entity own = project.CreateEmpty(default, new Double3(0, 0, -6));
        rig.World.Add<EditorOnly>(own);
        Entity under = project.CreatePointLight(own, new Double3(0, 0, -6));
        project.World.Progress(0f);
        project.Selected.Clear();
        Assert.False(rig.World.IsUserEntity(under));

        SceneIcon icon = Assert.Single(SceneIcons.Layout(rig.World, new Camera(), new Vector2(800, 600), margin: 16f));
        Assert.Equal((both, IconId.MainCamera), (icon.Entity, icon.Icon));

        var debug = new DebugDraw();
        EditorHelpers.Draw(rig.World, project.Session.Models, debug, project.Selected, default);
        int without = debug.LineCount;
        rig.World.Destroy(under);
        debug = new DebugDraw();
        EditorHelpers.Draw(rig.World, project.Session.Models, debug, project.Selected, default);
        Assert.Equal(without, debug.LineCount);                              // the light under it had no mark
    }

    [Fact]
    public void GizmoSettingsClampsSnapStepsAndKeyChordReadsNumpadKeys()
    {
        var gizmo = new GizmoSettings { Operation = (int)AgzOperation.Translate };
        gizmo.Step = float.NaN;
        Assert.Equal(0.5f, gizmo.MoveStep);
        gizmo.Step = 0f;
        Assert.Equal(GizmoSettings.StepRange(gizmo.Operation).Min, gizmo.MoveStep);

        gizmo.Operation = (int)AgzOperation.Rotate;
        gizmo.Step = 999f;
        Assert.Equal(180f, gizmo.RotateStep);

        gizmo.Operation = (int)AgzOperation.Scale;
        gizmo.Step = 0.25f;
        Assert.Equal(0.25f, gizmo.ScaleStep);

        Assert.True(KeyChord.TryParse("Ctrl+Numpad1", out KeyChord parsed));
        Assert.Equal(ImGuiKey.ImGuiKeyKeypad1, parsed.Key);
        Assert.Equal(KeyMods.Primary, parsed.Mods);
        Assert.Equal("Ctrl+Numpad1", parsed.ToString(macOs: false));
    }
}
