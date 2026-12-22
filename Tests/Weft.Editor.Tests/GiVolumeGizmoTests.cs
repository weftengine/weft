using System;
using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The box the viewport draws round a selected global-illumination volume: where it is and how large, whatever the entity's rotation and scale.</summary>
[Collection("editor")]
public sealed class GiVolumeGizmoTests
{
    private static (Vector3 Min, Vector3 Max) Extent(DebugDraw debug)
    {
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        foreach (DebugLine line in debug.Lines)
        {
            foreach (Double3 p in new[] { line.From, line.To })
            {
                var v = new Vector3((float)p.X, (float)p.Y, (float)p.Z);
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        }

        return (min, max);
    }

    private static void AssertNear(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < 1e-4f, $"expected {expected}, got {actual}");

    private static Entity Volume(ProjectRig rig, GiVolume volume, Double3 at, Quaternion turn, Vector3 scale)
    {
        Entity e = rig.Project.CreateEmpty(default, at);
        rig.World.Set(e, new Transform(at, turn, scale));
        rig.World.Set(e, volume);
        rig.World.PropagateTransforms();
        return e;
    }

    private static void Draw(ProjectRig rig, DebugDraw debug) => EditorHelpers.Draw(rig.World, rig.Project.Session.Models, debug, rig.Project.Selected, default);

    [Fact]
    public void ASelectedVolumeIsOutlinedByItsBoxAroundTheEntityWhateverTheEntityTurnsAndScalesTo()
    {
        using var rig = new ProjectRig();
        Entity e = Volume(rig, new GiVolume { Size = new Vector3(12, 4, 8) }, new Double3(10, 2, -3), Quaternion.CreateFromYawPitchRoll(0.7f, 0.3f, 0.1f), new Vector3(3, 2, 1));
        rig.Project.Selected.Set(e);
        var debug = new DebugDraw();
        Draw(rig, debug);

        // Besides the grid and the entity's marker, the box: its twelve edges are the lines that reach the volume's size, whatever the entity's rotation and scale.
        var box = new DebugDraw();
        EditorHelpers.DrawGiVolume(box, new Double3(10, 2, -3), rig.World.Get<GiVolume>(e), 0xffffffffu);
        Assert.Equal(12, box.LineCount);
        (Vector3 min, Vector3 max) = Extent(box);
        AssertNear(new Vector3(4, 0, -7), min);
        AssertNear(new Vector3(16, 4, 1), max);
        foreach (DebugLine edge in box.Lines)
        {
            Assert.Contains(debug.Lines.ToArray(), l => l.From == edge.From && l.To == edge.To);
        }
    }

    [Fact]
    public void ASideOfZeroIsTheDefaultSizeAndAnUnselectedVolumeDrawsNoBox()
    {
        using var rig = new ProjectRig();
        Entity e = Volume(rig, default, new Double3(0, 100, 0), Quaternion.Identity, Vector3.One);
        rig.Project.Selected.Clear();
        var debug = new DebugDraw();
        Draw(rig, debug);
        Assert.DoesNotContain(debug.Lines.ToArray(), l => l.From.Y > 50);

        rig.Project.Selected.Set(e);
        debug.Clear();
        var box = new DebugDraw();
        EditorHelpers.DrawGiVolume(box, new Double3(0, 100, 0), default, 0xffffffffu);
        Assert.Equal(12, box.LineCount);
        (Vector3 min, Vector3 max) = Extent(box);
        AssertNear(new Vector3(-5, 97.5f, -5), min);
        AssertNear(new Vector3(5, 102.5f, 5), max);
        Draw(rig, debug);
        Assert.Contains(debug.Lines.ToArray(), l => l.From.Y > 100);
    }
}
