using System;
using System.Numerics;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>The numbers of a <see cref="Collider"/> with its zeros filled in from the model's bounds, which both the physics world and an editor's outline use.</summary>
public sealed class ColliderGeometryTests
{
    private static readonly Vector3 Low = new(1, 2, 3);
    private static readonly Vector3 High = new(5, 4, 9);   // a box 4 by 2 by 6, centered on (3, 3, 6)

    [Fact]
    public void ABoxTakesEachSideThatIsZeroFromTheBoundsAndCentersOnThemOnlyForThoseSides()
    {
        var fitted = ColliderGeometry.Resolve(new Collider(), true, Low, High);
        Assert.Equal(new Vector3(4, 2, 6), fitted.Size);
        Assert.Equal(new Vector3(3, 3, 6), fitted.Center);

        // One side given: that side is as it says and its axis is not moved to the bounds' center.
        var mixed = ColliderGeometry.Resolve(new Collider { Size = new Vector3(0, 10, 0), Center = new Vector3(0, 0.5f, 0) }, true, Low, High);
        Assert.Equal(new Vector3(4, 10, 6), mixed.Size);
        Assert.Equal(new Vector3(3, 0.5f, 6), mixed.Center);

        var none = ColliderGeometry.Resolve(new Collider(), false, default, default);
        Assert.Equal(Vector3.One, none.Size);
        Assert.Equal(Vector3.Zero, none.Center);
    }

    [Fact]
    public void ASideIsNeverBelowTheMinimumAndANegativeOneIsItsLength()
    {
        Assert.Equal(new Vector3(2, 3, 4), ColliderGeometry.Resolve(new Collider { Size = new Vector3(-2, 3, 4) }, false, default, default).Size);
        Assert.Equal(ColliderGeometry.MinimumSize, ColliderGeometry.Resolve(new Collider { Size = new Vector3(1, 1, 0.0001f) }, false, default, default).Size.Z);
        Assert.Equal(ColliderGeometry.MinimumSize, ColliderGeometry.Resolve(new Collider(), true, Vector3.Zero, new Vector3(1, 1, 0)).Size.Z);   // a flat model
    }

    [Fact]
    public void ASphereCapsuleAndCylinderTakeTheirRadiusAndHeightFromTheBoundsAndFallBackWithoutThem()
    {
        var sphere = ColliderGeometry.Resolve(new Collider { Shape = ColliderShape.Sphere }, true, Low, High);
        Assert.Equal(3f, sphere.Radius);                       // half of the longest side
        Assert.Equal(new Vector3(3, 3, 6), sphere.Center);
        Assert.Equal(0.5f, ColliderGeometry.Resolve(new Collider { Shape = ColliderShape.Sphere }, false, default, default).Radius);

        var capsule = ColliderGeometry.Resolve(new Collider { Shape = ColliderShape.Capsule }, true, Low, High);
        Assert.Equal((3f, 2f), (capsule.Radius, capsule.Height));   // the longer of width and depth, and the height
        Assert.Equal(new Vector3(3, 3, 6), capsule.Center);
        var bare = ColliderGeometry.Resolve(new Collider { Shape = ColliderShape.Capsule }, false, default, default);
        Assert.Equal((0.5f, 2f), (bare.Radius, bare.Height));
        Assert.Equal(1f, ColliderGeometry.Resolve(new Collider { Shape = ColliderShape.Cylinder }, false, default, default).Height);

        var own = ColliderGeometry.Resolve(new Collider { Shape = ColliderShape.Cylinder, Radius = 0.25f, Height = 4, Center = new Vector3(0, 1, 0) }, true, Low, High);
        Assert.Equal((0.25f, 4f, new Vector3(0, 1, 0)), (own.Radius, own.Height, own.Center));
    }

    [Fact]
    public void AModelColliderKeepsItsCenterAndTheTurnIsEulerDegrees()
    {
        var model = ColliderGeometry.Resolve(new Collider { Shape = ColliderShape.Model, Center = new Vector3(1, 2, 3) }, true, Low, High);
        Assert.Equal(new Vector3(1, 2, 3), model.Center);

        Assert.Equal(Quaternion.Identity, ColliderGeometry.TurnOf(new Collider()));
        Quaternion quarter = ColliderGeometry.TurnOf(new Collider { Rotation = new Vector3(0, 0, 90) });
        Vector3 turned = Vector3.Transform(Vector3.UnitX, quarter);
        Assert.True(Vector3.Distance(turned, Vector3.UnitY) < 1e-5f, turned.ToString());
        Assert.True(MathF.Abs(MathF.Abs(quarter.Length() - 1)) < 1e-5f);
    }
}
