using System;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The editor's side of lights: the inspector shows the fields of the chosen kind, with units and angles in degrees, and the viewport draws what a selected light reaches.</summary>
[Collection("editor")]
public sealed class LightEditorTests
{
    private static string[] Labels(InspectorRig rig, Entity e)
    {
        rig.Ui.NextFrame();
        rig.DrawKeeping(e);
        return [.. rig.Ui.Drawn.Select(widget => widget.Label)];
    }

    [Fact]
    public void ALightHasTheFieldsOfItsKind()
    {
        using var rig = new InspectorRig();
        Entity e = rig.MakeLight("Lamp", 80f, 0f);
        rig.Select([e]);
        string[] point = Labels(rig, e);
        Assert.Contains("Range", point);
        Assert.DoesNotContain("Outer cone", point);
        Assert.Contains(rig.Ui.Texts, text => text.Contains("40 m", StringComparison.Ordinal)); // the square root of 80 / 0.05

        rig.World.Set(e, Light.Spot(Vector3.One, 80f, 0.2f, 0.4f, 5f));
        Assert.Contains("Outer cone", Labels(rig, e));
        rig.World.Set(e, Light.Sun(Vector3.One, 1000f));
        string[] sun = Labels(rig, e);
        Assert.DoesNotContain("Range", sun);
        Assert.DoesNotContain("Outer cone", sun);
        Assert.DoesNotContain("Source radius", sun);
        Assert.Equal("%.0f lx", rig.Ui.Drawn.First(widget => widget.Label == "Intensity").Format);
    }

    [Fact]
    public void AConeIsEditedInDegreesAndKeptInRadians()
    {
        using var rig = new InspectorRig();
        Entity e = rig.MakeLight("Lamp", 80f, 5f, kind: (byte)LightKind.Spot);
        rig.World.Set(e, Light.Spot(Vector3.One, 80f, 0f, MathF.PI / 6f, 5f));
        rig.Select([e]);
        _ = Labels(rig, e);
        Assert.Equal(30.0, rig.Ui.Drawn.First(widget => widget.Label == "Outer cone").Numbers[0], 1e-4);
        rig.Ui.NextFrame();
        rig.Ui.DragTo["Outer cone"] = [60];
        rig.DrawKeeping(e);
        Assert.Equal(MathF.PI / 3f, rig.LightOf(e).OuterCone, 1e-5f);
    }

    [Fact]
    public void AConeOfNothingIsOneOf45Degrees()
    {
        Assert.Equal(MathF.PI / 4f, default(Light).OuterAngle());
        Assert.Equal(0.3f, new Light { OuterCone = 0.3f }.OuterAngle());
        Assert.Equal(5f, Light.Point(Vector3.One, 80f, 5f).Reach());
        Assert.Equal(float.PositiveInfinity, Light.Sun(Vector3.One, 1f).Reach());
    }

    [Theory]
    [InlineData(LightKind.Point, 4.0)]
    [InlineData(LightKind.Spot, 4.0)]
    [InlineData(LightKind.Directional, 1.6)]
    public void TheOutlineOfALightEndsWhereItReaches(LightKind kind, double farthest)
    {
        var debug = new DebugDraw();
        var at = new Double3(100, 2, 3);
        LightGizmos.Draw(debug, new Light { Color = Vector3.One, Intensity = 80f, Range = 4f, Kind = (byte)kind, InnerCone = 0.2f, OuterCone = 0.5f }, new Trs(at, Quaternion.Identity, new Vector3(3f)), 0xFFFFFFFF);
        Assert.NotEqual(0, debug.Lines.Length);
        double most = 0;
        foreach (DebugLine line in debug.Lines)
        {
            most = Math.Max(most, Math.Max(Double3.Distance(at, line.From), Double3.Distance(at, line.To)));
            if (kind != LightKind.Point)
            {
                Assert.True(line.From.Z <= at.Z + 1e-6 && line.To.Z <= at.Z + 1e-6); // it shines along -Z
            }
        }

        Assert.Equal(farthest, most, 0.05);
    }
}
