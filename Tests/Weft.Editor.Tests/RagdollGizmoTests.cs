using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Editor.Editing;
using Weft.Physics;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The wireframes of a ragdoll: a shape for each part where the bind pose has it, placed with the entity, and a cone at each joint to a parent.</summary>
[Collection("editor")]
public sealed class RagdollGizmoTests
{
    private static RagdollPartTemplate Part(string name, int parent, RagdollPartShape shape, Vector3 position) =>
        new(name, parent < 0 ? 0 : parent + 1, parent, shape, 0.1f, 0.5f, 10f, position, Quaternion.Identity, position, Quaternion.Identity, position - new Vector3(0, 0.25f, 0),
            Vector3.UnitY, Vector3.UnitX, -0.2f, 0.2f, 0.5f, 0.4f);

    private static RagdollTemplate Template(params RagdollPartTemplate[] parts) => new(parts, parts.Length + 1);

    [Fact]
    public void ARootPartIsOnlyItsShapeAndAPartWithAParentHasAConeAtItsJointToo()
    {
        var root = new DebugDraw();
        var both = new DebugDraw();
        Trs here = Trs.Identity;

        Assert.Equal(1, RagdollGizmos.Draw(root, Template(Part("Hips", -1, RagdollPartShape.Capsule, new Vector3(0, 1, 0))), in here));
        Assert.Equal(2, RagdollGizmos.Draw(both, Template(Part("Hips", -1, RagdollPartShape.Capsule, new Vector3(0, 1, 0)), Part("Spine", 0, RagdollPartShape.Capsule, new Vector3(0, 1.5f, 0))), in here));

        Assert.True(root.LineCount > 20);
        Assert.True(both.LineCount > (2 * root.LineCount) + 30);   // the second capsule and the cone about its joint
    }

    [Fact]
    public void ThePartsMoveWithTheEntityAndScaleWithIt()
    {
        var at = new DebugDraw();
        var moved = new DebugDraw();
        var scaled = new DebugDraw();
        RagdollTemplate template = Template(Part("Hips", -1, RagdollPartShape.Sphere, new Vector3(0, 1, 0)));
        Trs origin = Trs.Identity;
        var shifted = new Trs(new Double3(10, 0, 0), Quaternion.Identity, Vector3.One);
        var big = new Trs(Double3.Zero, Quaternion.Identity, new Vector3(2, 2, 2));

        _ = RagdollGizmos.Draw(at, template, in origin);
        _ = RagdollGizmos.Draw(moved, template, in shifted);
        _ = RagdollGizmos.Draw(scaled, template, in big);

        Assert.Equal(at.LineCount, moved.LineCount);
        double[] x = at.Lines.ToArray().SelectMany(l => new[] { l.From.X, l.To.X }).ToArray();
        double[] movedX = moved.Lines.ToArray().SelectMany(l => new[] { l.From.X, l.To.X }).ToArray();
        Assert.Equal(x.Select(v => v + 10), movedX, new DoubleComparer());
        Assert.Equal(at.Lines.ToArray().Max(l => l.From.Y) * 2, scaled.Lines.ToArray().Max(l => l.From.Y), 1e-4);   // the sphere's top: 1.1 becomes 2.2
    }

    [Fact]
    public void ABoxAndASphereAreDrawnToo()
    {
        var debug = new DebugDraw();
        Trs here = Trs.Identity;

        Assert.Equal(2, RagdollGizmos.Draw(debug, Template(Part("A", -1, RagdollPartShape.Box, Vector3.Zero), Part("B", -1, RagdollPartShape.Sphere, new Vector3(1, 0, 0))), in here));
        Assert.True(debug.LineCount >= 12 + 48);
    }

    private sealed class DoubleComparer : System.Collections.Generic.IEqualityComparer<double>
    {
        public bool Equals(double a, double b) => System.Math.Abs(a - b) < 1e-4;

        public int GetHashCode(double value) => 0;
    }
}
