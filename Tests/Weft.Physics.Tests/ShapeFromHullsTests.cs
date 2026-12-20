using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>A shape made of convex hulls (what a model's decomposed collision is): one hull, a concave solid of several, and what a dynamic body does with them.</summary>
public sealed class ShapeFromHullsTests : PhysicsFixture
{
    /// <summary>The eight corners of a box from <paramref name="min"/> to <paramref name="max"/>.</summary>
    private static Vector3[] Box(Vector3 min, Vector3 max) =>
    [
        new(min.X, min.Y, min.Z), new(max.X, min.Y, min.Z), new(min.X, max.Y, min.Z), new(max.X, max.Y, min.Z),
        new(min.X, min.Y, max.Z), new(max.X, min.Y, max.Z), new(min.X, max.Y, max.Z), new(max.X, max.Y, max.Z),
    ];

    /// <summary>An L (2 by 2 by 1 with a corner cut away, a volume of 3) as the two convex parts a decomposition would make of it.</summary>
    private static Vector3[][] LHulls() => [Box(Vector3.Zero, new Vector3(2, 1, 1)), Box(new Vector3(0, 1, 0), new Vector3(1, 2, 1))];

    [Fact]
    public void OneHullIsAConvexHullAndSeveralAreACompoundWithTheirVolumes()
    {
        PhysicsShape one = PhysicsShape.FromHulls([Box(Vector3.Zero, Vector3.One)]);
        PhysicsShape l = PhysicsShape.FromHulls(LHulls());

        Assert.Equal("convex_hull", one.Kind);
        Assert.Equal(1f, one.Volume, 0.02f);
        Assert.Equal("compound", l.Kind);
        Assert.Equal(3f, l.Volume, 0.05f);
    }

    [Fact]
    public void ShapesOfHullsCheckTheirArguments()
    {
        Assert.Throws<ValueException>(() => PhysicsShape.FromHulls([]));
        Assert.Throws<ValueException>(() => PhysicsShape.FromHulls([[Vector3.Zero, Vector3.One]]));
        Assert.Throws<ValueException>(() => PhysicsShape.FromHulls(LHulls().Append([Vector3.Zero, Vector3.One]).ToArray()));
    }

    [Fact]
    public void ADynamicBodyOfSeveralHullsFallsAndComesToRestOnTheGround()
    {
        AddGround();
        Entity l = Spawn(new Double3(0, 4, 0));
        Physics.AddBody(l, new BodyDesc { Shape = PhysicsShape.FromHulls(LHulls()), Motion = MotionKind.Dynamic });

        Run(6);

        Assert.False(Physics.IsAwake(l));
        Assert.InRange(WorldOf(l).Position.Y, -0.1, 2.1); // the origin is the L's corner: on the ground when it lies on its face, up to 2 high when it stands on an arm
        Assert.Equal(3f, Physics.GetMass(l) / 1000f, 0.1f); // 3 cubic meters at the default density
    }

    [Fact]
    public void ABallDroppedIntoAStaticCupOfHullsStaysInIt()
    {
        // A cup 4 wide: a floor and two walls, three hulls in one shape. The ball is 1 wide and falls in the middle.
        Vector3[][] cup = [Box(new Vector3(-2, 0, -2), new Vector3(2, 0.5f, 2)), Box(new Vector3(-2, 0.5f, -2), new Vector3(-1.5f, 3, 2)), Box(new Vector3(1.5f, 0.5f, -2), new Vector3(2, 3, 2))];
        Entity cupEntity = Spawn(new Double3(0, 0, 0));
        Physics.AddBody(cupEntity, new BodyDesc { Shape = PhysicsShape.FromHulls(cup), Motion = MotionKind.Static });
        Entity ball = AddBall(new Double3(0.2, 5, 0.1));

        Run(5);

        Assert.InRange(WorldOf(ball).Position.Y, 0.9, 1.1); // on the cup's floor (0.5) plus the radius
        Assert.InRange(WorldOf(ball).Position.X, -1.5, 1.5);
    }
}
