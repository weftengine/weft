using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Host.Editing;
using Weft.Physics;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The editor integration of <see cref="ForceZone"/>: physics preset, component defaults, icon, inspector menu and viewport arrow gizmo.</summary>
[Collection("editor")]
public sealed class ForceZoneEditorTests
{
    [Fact]
    public void PhysicsPresetCreatesATriggerWithDefaultForceZoneAndRegistersDefault()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(ForceZone).Module.ModuleHandle);
        ComponentDefaults.RegisterEngine();

        Assert.Equal("Force zone", PhysicsPresets.LabelOf(PhysicsPreset.ForceZone));
        Assert.True(PhysicsPresets.HasForceZone(PhysicsPreset.ForceZone));
        Assert.False(PhysicsPresets.HasRigidbody(PhysicsPreset.ForceZone));

        Assert.True(ComponentDefaults.TryGet(nameof(ForceZone), out ReadOnlySpan<byte> defaultBytes));
        ForceZone registered = MemoryMarshal.Read<ForceZone>(defaultBytes);
        Assert.Equal(ForceZone.Default, registered);

        using var rig = new ProjectRig();
        Entity zone = rig.Project.CreatePhysics(PhysicsPreset.ForceZone, at: new Double3(1, 2, 3));

        Assert.Equal("Force zone", rig.World.GetName(zone));
        Assert.True(rig.World.TryGet(zone, out Collider collider));
        Assert.True(collider.IsTrigger);
        Assert.Equal(Vector3.One, collider.Size);

        Assert.True(rig.World.TryGet(zone, out ForceZone fz));
        Assert.Equal(ForceZone.Default, fz);

        Assert.Equal(IconId.Shapes, IconCatalog.ForEntity(rig.World, zone));
        Assert.Equal(IconId.Shapes, IconCatalog.ForComponent(nameof(ForceZone)));

        var inspector = new InspectorEditor(rig.Project);
        Assert.True(InspectorEditor.IsPhysicsComponent(nameof(ForceZone)));
        Assert.Contains(inspector.PhysicsMenu([rig.Project.CreateEmpty()]), e => e.Label == "Force zone" && e.Enabled);
        Assert.Contains(inspector.PhysicsMenu([zone]), e => e.Label == "Force zone" && !e.Enabled);
    }

    [Fact]
    public void ViewportGizmoDrawsTurnedArrowForAccelerationOrWind()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(ForceZone).Module.ModuleHandle);

        var debug = new DebugDraw();
        var atZero = new Trs(Double3.Zero, Quaternion.Identity, Vector3.One);

        // Acceleration draws an arrow pointing along the acceleration direction in world space.
        Quaternion yaw90 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var turned = new Trs(new Double3(1, 2, 3), yaw90, Vector3.One);
        Assert.True(ForceZoneGizmos.Draw(debug, new ForceZone { Acceleration = new Vector3(0, 0, -10) }, turned, DebugColor.Yellow));
        Assert.True(debug.LineCount >= 3);
        DebugLine shaft = debug.Lines[0];
        Assert.Equal(new Double3(1, 2, 3), shaft.From);
        Assert.Equal(1.0 - ForceZoneGizmos.ArrowLength, shaft.To.X, 1e-5);
        Assert.Equal(2.0, shaft.To.Y, 1e-5);
        Assert.Equal(3.0, shaft.To.Z, 1e-5);

        // With zero acceleration, active wind draws along the wind direction.
        debug.Clear();
        Assert.True(ForceZoneGizmos.Draw(debug, new ForceZone { Wind = new Vector3(0, 8, 0), WindStrength = 2f }, atZero, DebugColor.Cyan));
        Assert.Equal(new Double3(0, ForceZoneGizmos.ArrowLength, 0), debug.Lines[0].To);

        // Drag-only or wind with zero strength draws nothing.
        debug.Clear();
        Assert.False(ForceZoneGizmos.Draw(debug, new ForceZone { LinearDrag = 3f, Wind = new Vector3(5, 0, 0), WindStrength = 0f }, atZero, DebugColor.White));
        Assert.Equal(0, debug.LineCount);
    }
}
