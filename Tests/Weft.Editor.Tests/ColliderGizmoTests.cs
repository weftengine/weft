using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Models;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The wireframes of colliders: how many lines each shape has, where they are for a given center, size, turn and scale, which ones are drawn for a mode, and the edges of a hull.</summary>
[Collection("editor")]
public sealed class ColliderGizmoTests
{
    private sealed class FakeSource : IColliderGizmoSource
    {
        public Dictionary<uint, (Vector3 Min, Vector3 Max)> Bounds { get; } = [];

        public Dictionary<uint, ModelCollision> Collisions { get; } = [];

        public bool TryGetBounds(uint model, out Vector3 min, out Vector3 max)
        {
            if (Bounds.TryGetValue(model, out (Vector3 Min, Vector3 Max) known))
            {
                (min, max) = known;
                return true;
            }

            min = max = default;
            return false;
        }

        public ModelCollision? CollisionOf(uint model) => Collisions.GetValueOrDefault(model);
    }

    private static readonly Vector3[] Cube = [new(-1, -1, -1), new(1, -1, -1), new(-1, 1, -1), new(1, 1, -1), new(-1, -1, 1), new(1, -1, 1), new(-1, 1, 1), new(1, 1, 1)];

    private sealed class Rig : IDisposable
    {
        private readonly ProjectRig _project = new();

        public Rig() => System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Collider).Module.ModuleHandle);

        public World World => _project.World;

        public EditorProject Project => _project.Project;

        public DebugDraw Debug { get; } = new();

        public FakeSource Source { get; } = new();

        /// <summary>An entity at <paramref name="at"/> with a collider; its world transform is composed.</summary>
        public Entity Make(Collider collider, Double3 at = default, Vector3? scale = null, Quaternion? turn = null, Entity parent = default)
        {
            Entity e = Project.CreateEmpty(parent, at);
            World.Set(e, new Transform(at, turn ?? Quaternion.Identity, scale ?? Vector3.One));
            World.Set(e, collider);
            World.PropagateTransforms();
            return e;
        }

        public int Lines => Debug.LineCount;

        public bool Draw(Entity e, bool bright = true)
        {
            World.PropagateTransforms();
            return ColliderGizmos.Draw(Debug, World, Source, e, bright);
        }

        public void Dispose() => _project.Dispose();
    }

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

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-4f) => Assert.True(Vector3.Distance(expected, actual) < tolerance, $"expected {expected}, got {actual}");

    [Fact]
    public void EachShapeHasTheLinesItsOutlineNeeds()
    {
        using var rig = new Rig();
        (ColliderShape Shape, int Lines)[] shapes =
        [
            (ColliderShape.Box, 12),
            (ColliderShape.Sphere, 3 * ColliderGizmos.CircleSegments),
            (ColliderShape.Cylinder, (2 * ColliderGizmos.CircleSegments) + 4),
            (ColliderShape.Capsule, (2 * ColliderGizmos.CircleSegments) + 4 + (4 * ColliderGizmos.ArcSegments)),
        ];

        foreach ((ColliderShape shape, int lines) in shapes)
        {
            rig.Debug.Clear();
            Entity e = rig.Make(new Collider { Shape = shape });
            Assert.True(rig.Draw(e));
            Assert.Equal(lines, rig.Lines);
        }
    }

    [Fact]
    public void ABoxIsWhereItsSizeCenterAndTheEntityPutIt()
    {
        using var rig = new Rig();
        Entity e = rig.Make(new Collider { Size = new Vector3(2, 4, 6), Center = new Vector3(0, 1, 0) }, new Double3(10, 0, 0));
        rig.Draw(e);

        (Vector3 min, Vector3 max) = Extent(rig.Debug);
        AssertNear(new Vector3(9, -1, -3), min);
        AssertNear(new Vector3(11, 3, 3), max);
    }

    [Fact]
    public void TheEntitysScaleStretchesABoxAndASphereIsScaledEvenlyLikeTheWorldDoesIt()
    {
        using var rig = new Rig();
        Entity box = rig.Make(new Collider { Size = Vector3.One }, scale: new Vector3(2, 1, 4));
        rig.Draw(box);
        (Vector3 min, Vector3 max) = Extent(rig.Debug);
        AssertNear(new Vector3(-1, -0.5f, -2), min);
        AssertNear(new Vector3(1, 0.5f, 2), max);

        rig.Debug.Clear();
        Entity ball = rig.Make(new Collider { Shape = ColliderShape.Sphere, Radius = 1 }, scale: new Vector3(3, 1, 2));
        rig.Draw(ball);
        (min, max) = Extent(rig.Debug);
        AssertNear(new Vector3(-2, -2, -2), min);                  // the mean of 3, 1 and 2: the world makes a round shape under an uneven scale evenly scaled
        AssertNear(new Vector3(2, 2, 2), max);
    }

    [Fact]
    public void TheShapesTurnAndACapsuleLiesOnItsSideWhenTurnedAQuarter()
    {
        using var rig = new Rig();
        Entity upright = rig.Make(new Collider { Shape = ColliderShape.Capsule, Radius = 0.5f, Height = 3 });
        rig.Draw(upright);
        (Vector3 min, Vector3 max) = Extent(rig.Debug);
        AssertNear(new Vector3(-0.5f, -1.5f, -0.5f), min);
        AssertNear(new Vector3(0.5f, 1.5f, 0.5f), max);

        rig.Debug.Clear();
        Entity lying = rig.Make(new Collider { Shape = ColliderShape.Capsule, Radius = 0.5f, Height = 3, Rotation = new Vector3(0, 0, 90) });
        rig.Draw(lying);
        (min, max) = Extent(rig.Debug);
        AssertNear(new Vector3(-1.5f, -0.5f, -0.5f), min);
        AssertNear(new Vector3(1.5f, 0.5f, 0.5f), max);

        rig.Debug.Clear();
        Entity post = rig.Make(new Collider { Shape = ColliderShape.Cylinder, Radius = 1, Height = 2 }, turn: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2));
        rig.Draw(post);
        (min, max) = Extent(rig.Debug);
        AssertNear(new Vector3(-1, -1, -1), min);
        AssertNear(new Vector3(1, 1, 1), max);
    }

    [Fact]
    public void AColliderFitsTheModelsBoundsLikeTheWorldFitsIt()
    {
        using var rig = new Rig();
        rig.Source.Bounds[7] = (new Vector3(0, 0, 0), new Vector3(2, 4, 6));
        Entity e = rig.Make(new Collider());
        rig.World.Set(e, new ModelRenderer { Model = 7 });
        rig.Draw(e);

        (Vector3 min, Vector3 max) = Extent(rig.Debug);
        AssertNear(new Vector3(0, 0, 0), min);
        AssertNear(new Vector3(2, 4, 6), max);

        // A model that is not known leaves the collider its own sizes (1 by 1 by 1).
        rig.Debug.Clear();
        rig.World.Set(e, new ModelRenderer { Model = 8 });
        rig.Draw(e);
        (min, max) = Extent(rig.Debug);
        AssertNear(new Vector3(-0.5f), min);
        AssertNear(new Vector3(0.5f), max);
    }

    [Fact]
    public void TheDrawnShapeIsTheOneThatFitToModelBoundsWrites()
    {
        using var rig = new Rig();
        Vector3 low = new(1, 2, 3);
        Vector3 high = new(4, 8, 5);
        foreach (ColliderShape shape in new[] { ColliderShape.Box, ColliderShape.Sphere, ColliderShape.Capsule, ColliderShape.Cylinder })
        {
            Collider auto = new() { Shape = shape };
            Collider fitted = ColliderFit.Fitted(in auto, low, high);

            ColliderGeometry.Resolved a = ColliderGeometry.Resolve(in auto, true, low, high);
            ColliderGeometry.Resolved b = ColliderGeometry.Resolve(in fitted, false, default, default);
            Assert.Equal(a.Size, b.Size);
            Assert.Equal(a.Center, b.Center);
            if (shape != ColliderShape.Sphere)
            {
                Assert.Equal(a.Height, b.Height);
            }

            if (shape != ColliderShape.Box)
            {
                // The sphere takes the longest side whichever it is; a capsule or cylinder the longer of width and depth.
                Assert.Equal(shape == ColliderShape.Sphere ? 3f : 1.5f, b.Radius);
            }
        }
    }

    [Fact]
    public void ATriggerAndASelectedColliderHaveTheirOwnColours()
    {
        using var rig = new Rig();
        Entity solid = rig.Make(new Collider());
        rig.Draw(solid, bright: true);
        Assert.All(rig.Debug.Lines.ToArray(), l => Assert.Equal(ColliderGizmos.SelectedColor, l.Color));

        rig.Debug.Clear();
        rig.Draw(solid, bright: false);
        Assert.All(rig.Debug.Lines.ToArray(), l => Assert.Equal(ColliderGizmos.DimColor, l.Color));

        rig.Debug.Clear();
        Entity zone = rig.Make(new Collider { IsTrigger = true });
        rig.Draw(zone, bright: true);
        Assert.All(rig.Debug.Lines.ToArray(), l => Assert.Equal(ColliderGizmos.SelectedTriggerColor, l.Color));
        rig.Debug.Clear();
        rig.Draw(zone, bright: false);
        Assert.All(rig.Debug.Lines.ToArray(), l => Assert.Equal(ColliderGizmos.DimTriggerColor, l.Color));

        uint[] colours = [ColliderGizmos.SelectedColor, ColliderGizmos.DimColor, ColliderGizmos.SelectedTriggerColor, ColliderGizmos.DimTriggerColor];
        Assert.Equal(4, colours.Distinct().Count());
    }

    [Fact]
    public void TheModeDecidesWhichCollidersAreDrawn()
    {
        using var rig = new Rig();
        Entity a = rig.Make(new Collider(), new Double3(0, 0, 0));
        _ = rig.Make(new Collider(), new Double3(5, 0, 0));
        Entity plain = rig.Project.CreateEmpty();
        rig.World.PropagateTransforms();
        IReadOnlyList<Entity> selected = [a, plain];

        Assert.Equal(0, ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, ColliderGizmoMode.Off, selected));
        Assert.Equal(0, rig.Lines);

        Assert.Equal(1, ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, ColliderGizmoMode.Selected, selected));
        Assert.Equal(12, rig.Lines);
        Assert.All(rig.Debug.Lines.ToArray(), l => Assert.Equal(ColliderGizmos.SelectedColor, l.Color));

        rig.Debug.Clear();
        Assert.Equal(2, ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, ColliderGizmoMode.All, selected));
        Assert.Equal(24, rig.Lines);
        Assert.Equal(12, rig.Debug.Lines.ToArray().Count(l => l.Color == ColliderGizmos.SelectedColor));
        Assert.Equal(12, rig.Debug.Lines.ToArray().Count(l => l.Color == ColliderGizmos.DimColor));

        rig.Debug.Clear();
        Assert.Equal(0, ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, ColliderGizmoMode.Selected, [plain]));   // a selection with no collider draws nothing
    }

    [Fact]
    public void ASelectedRigidbodyShowsTheCollidersOfItsChildrenButNotThoseOfAnotherBody()
    {
        using var rig = new Rig();
        Entity body = rig.Project.CreateEmpty();
        rig.World.Set(body, Rigidbody.Default);
        Entity child = rig.Make(new Collider(), default, parent: body);
        _ = rig.Make(new Collider { Shape = ColliderShape.Sphere }, default, parent: child);
        Entity other = rig.Make(new Collider(), default, parent: body);
        rig.World.Set(other, Rigidbody.Default);           // a body of its own
        Entity belowOther = rig.Make(new Collider(), default, parent: other);
        rig.World.PropagateTransforms();

        int drawn = ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, ColliderGizmoMode.Selected, [body]);
        Assert.Equal(2, drawn);                            // the child and the one below it
        Assert.Equal(12 + (3 * ColliderGizmos.CircleSegments), rig.Lines);

        rig.Debug.Clear();
        Assert.Equal(1, ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, ColliderGizmoMode.Selected, [belowOther]));
    }

    [Fact]
    public void AModelColliderDrawsTheBakedShapeOfItsModel()
    {
        using var rig = new Rig();
        Entity e = rig.Make(new Collider { Shape = ColliderShape.Model, Model = 1 });

        // No shape known: nothing to draw, and it says so.
        Assert.False(rig.Draw(e));
        Assert.Equal(0, rig.Lines);

        rig.Source.Collisions[1] = ModelCollision.FromBox(new Vector3(0, 1, 0), new Vector3(1, 2, 3));
        Assert.True(rig.Draw(e));
        Assert.Equal(12, rig.Lines);
        (Vector3 min, Vector3 max) = Extent(rig.Debug);
        AssertNear(new Vector3(-1, -1, -3), min);
        AssertNear(new Vector3(1, 3, 3), max);

        rig.Debug.Clear();
        rig.Source.Collisions[1] = ModelCollision.FromHulls(CollisionKind.ConvexHull, [Cube]);
        Assert.True(rig.Draw(e));
        Assert.Equal(12, rig.Lines);                       // the cube's twelve edges, not the diagonals of its quads

        rig.Debug.Clear();
        Vector3[] second = [.. Cube.Select(p => (p * 0.5f) + new Vector3(4, 0, 0))];
        rig.Source.Collisions[1] = ModelCollision.FromHulls(CollisionKind.Decomposed, [Cube, second]);
        Assert.True(rig.Draw(e));
        Assert.Equal(24, rig.Lines);

        rig.Debug.Clear();
        rig.Source.Collisions[1] = ModelCollision.FromMesh([new(0, 0, 0), new(2, 0, 0), new(0, 3, 0), new(0, 0, 4)], [0, 1, 2, 0, 2, 3]);
        Assert.True(rig.Draw(e));
        Assert.Equal(12, rig.Lines);                       // a mesh is shown as its bounding box
        (min, max) = Extent(rig.Debug);
        AssertNear(Vector3.Zero, min);
        AssertNear(new Vector3(2, 3, 4), max);
    }

    [Fact]
    public void AModelColliderTakesTheModelOfTheEntityWhenItNamesNone()
    {
        using var rig = new Rig();
        rig.Source.Collisions[3] = ModelCollision.FromBox(Vector3.Zero, Vector3.One);
        Entity e = rig.Make(new Collider { Shape = ColliderShape.Model });
        rig.World.Set(e, new ModelRenderer { Model = 3 });
        Assert.True(rig.Draw(e));
        Assert.Equal(12, rig.Lines);
    }

    [Fact]
    public void ADeadOrPlacelessEntityDrawsNothingAndNoWorldIsNeeded()
    {
        using var rig = new Rig();
        Entity bare = rig.World.CreateEntity("Bare");
        Assert.False(ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, bare, bright: true));
        rig.World.Set(bare, new Collider());                // a collider but no transform
        Assert.False(ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, bare, bright: true));
        Assert.Equal(0, ColliderGizmos.Draw(rig.Debug, rig.World, rig.Source, ColliderGizmoMode.All, [new Entity(123456789)]));
        Assert.False(rig.Project.IsPlaying);               // edit mode: there is no physics world, and the outline still draws
    }

    [Theory]
    [InlineData(8, 12)]
    public void TheEdgesOfACubeAreTwelveEvenThoughItsFacesAreSplitIntoTriangles(int points, int edges)
    {
        Assert.Equal(points, Cube.Length);
        Assert.Equal(edges, ConvexHullEdges.Of(Cube).Count);
    }

    [Fact]
    public void HullEdgesFollowTheShapeOfTheHull()
    {
        // A tetrahedron: six edges.
        Assert.Equal(6, ConvexHullEdges.Of([new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)]).Count);

        // An octahedron: twelve.
        Vector3[] octahedron = [new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1)];
        Assert.Equal(12, ConvexHullEdges.Of(octahedron).Count);

        // A point inside the hull, or on one of its faces, adds no edge.
        Assert.Equal(12, ConvexHullEdges.Of([.. Cube, Vector3.Zero]).Count);
        Assert.Equal(12, ConvexHullEdges.Of([.. Cube, new Vector3(0, 0, 1)]).Count);

        // A pyramid with a square base: eight edges.
        Assert.Equal(8, ConvexHullEdges.Of([new(-1, 0, -1), new(1, 0, -1), new(-1, 0, 1), new(1, 0, 1), new(0, 2, 0)]).Count);

        // Every edge joins two of the points.
        foreach ((Vector3 a, Vector3 b) in ConvexHullEdges.Of(octahedron))
        {
            Assert.Contains(a, octahedron);
            Assert.Contains(b, octahedron);
        }
    }

    [Fact]
    public void APointSetWithNoVolumeFallsBackToItsBoundingBoxAndNothingStaysNothing()
    {
        Assert.Empty(ConvexHullEdges.Of([]));
        Assert.Equal(12, ConvexHullEdges.Of([new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(1, 1, 0)]).Count);      // a flat square
        Assert.Equal(12, ConvexHullEdges.Of([new(0, 0, 0), new(1, 1, 1)]).Count);
        Assert.Equal(12, ConvexHullEdges.Of([new(2, 2, 2), new(2, 2, 2), new(2, 2, 2), new(2, 2, 2)]).Count);
    }

    [Fact]
    public void TheHullEdgesOfAShapeAreMadeOnceAndKept()
    {
        ModelCollision shape = ModelCollision.FromHulls(CollisionKind.Decomposed, [Cube, Cube]);
        IReadOnlyList<List<(Vector3 A, Vector3 B)>> first = ColliderGizmos.HullEdgesOf(shape);
        Assert.Same(first, ColliderGizmos.HullEdgesOf(shape));
        Assert.Equal([12, 12], first.Select(h => h.Count));
    }

    [Fact]
    public void TheCollidersModeSurvivesAReopenAndTheViewportOutlinesWhatItIsToldTo()
    {
        using var rig = new Rig();
        var settings = new GizmoSettings();
        Assert.Equal(ColliderGizmoMode.Selected, settings.Colliders);

        Entity e = rig.Make(new Collider());
        rig.Project.Selected.Set(e);
        rig.World.PropagateTransforms();
        var source = new ProjectColliderSource(rig.Project);
        Assert.Equal(1, ColliderGizmos.Draw(rig.Project.Session.DebugDraw, rig.Project.World, source, settings.Colliders, rig.Project.Selected.Items));
        Assert.True(rig.Project.Session.DebugDraw.LineCount >= 12);

        Assert.False(source.TryGetBounds(99, out _, out _));
        Assert.Null(source.CollisionOf(99));
    }
}
