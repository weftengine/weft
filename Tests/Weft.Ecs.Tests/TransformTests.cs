using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Ecs.Tests;

public unsafe class TransformTests
{
    private static World NewWorld()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        return new World();
    }

    private static Entity Spawn(World world, Transform transform, Entity parent = default)
    {
        Entity entity = world.CreateEntity();
        if (!parent.IsNull)
        {
            world.Add(entity, World.Pair(new Entity(Flecs.ChildOf), parent));
        }

        world.Set(entity, transform);
        return entity;
    }

    [Fact]
    public void ARootEntitysWorldTransformIsItsOwn()
    {
        using World world = NewWorld();
        Entity root = Spawn(world, new Transform(new Double3(1_000_000, 2, -3_000_000), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f), new Vector3(2)));

        world.Progress(0.016f);

        WorldTransform result = world.Get<WorldTransform>(root);
        Assert.Equal(new Double3(1_000_000, 2, -3_000_000), result.Position);
        Assert.Equal(new Vector3(2), result.Scale);
    }

    [Fact]
    public void AddingATransformAddsItsWorldTransform()
    {
        using World world = NewWorld();
        Entity entity = world.CreateEntity();

        world.Add<Transform>(entity);

        Assert.True(world.Has<WorldTransform>(entity));
    }

    [Fact]
    public void TheWorldTransformCanBeComputedWithoutAFrame()
    {
        using World world = NewWorld();
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        Entity root = world.CreateEntity();
        Entity child = world.CreateEntity(parent: root);
        Entity grandchild = world.CreateEntity(parent: child);
        world.Set(root, Transform.At(new Double3(5_000_000, 100, 0)));
        world.Set(child, new Transform(new Double3(10, 0, 0), turn, new Vector3(2, 2, 2)));
        world.Set(grandchild, Transform.At(new Double3(0, 0, 1)));

        Trs computed = world.ComputeWorldTransform(grandchild); // no Progress yet: WorldTransform is still zeros

        Assert.True(Double3.Distance(computed.Position, new Double3(5_000_012, 100, 0)) < 1e-4, computed.Position.ToString());
        Assert.Equal(new Vector3(2, 2, 2), computed.Scale);
        world.Progress(0.016f);
        Assert.Equal(world.Get<WorldTransform>(grandchild).Position, computed.Position); // the same as the system's
        Assert.Equal(Trs.Identity.Position, world.ComputeWorldTransform(world.CreateEntity()).Position); // no Transform: the identity
    }

    [Fact]
    public void AnEntityCanBeReparentedAndMadeARootAgain()
    {
        using World world = NewWorld();
        Entity a = world.CreateEntity();
        Entity b = world.CreateEntity();
        Entity child = world.CreateEntity(parent: a);
        world.Set(a, Transform.At(new Double3(10, 0, 0)));
        world.Set(b, Transform.At(new Double3(0, 20, 0)));
        world.Set(child, Transform.At(new Double3(1, 1, 1)));
        world.Progress(0.016f);
        Assert.Equal(new Double3(11, 1, 1), world.Get<WorldTransform>(child).Position);

        world.SetParent(child, b);
        world.Progress(0.016f);
        Assert.Equal(b, world.GetParent(child));
        Assert.Equal(new Double3(1, 21, 1), world.Get<WorldTransform>(child).Position);

        world.SetParent(child, default);
        world.Progress(0.016f);
        Assert.Equal(0ul, world.GetParent(child).Id);
        Assert.Equal(new Double3(1, 1, 1), world.Get<WorldTransform>(child).Position);
    }

    [Fact]
    public void ChildrenFollowTheirParentsThroughThreeLevels()
    {
        using World world = NewWorld();
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);

        // Created grandchild first, to prove that order of creation does not matter: parents are always computed before children.
        Entity root = world.CreateEntity();
        Entity child = world.CreateEntity();
        Entity grandchild = world.CreateEntity();
        world.Add(grandchild, World.Pair(new Entity(Flecs.ChildOf), child));
        world.Add(child, World.Pair(new Entity(Flecs.ChildOf), root));
        world.Set(grandchild, Transform.At(new Double3(0, 0, 1)));
        world.Set(child, new Transform(new Double3(10, 0, 0), turn, new Vector3(2, 2, 2)));
        world.Set(root, Transform.At(new Double3(5_000_000, 100, 0)));

        world.Progress(0.016f);

        // child: root + (10, 0, 0). grandchild: child's world, then (0, 0, 1) scaled by 2 and turned a quarter about +Y: (z, y, -x) → (2, 0, 0).
        Assert.Equal(new Double3(5_000_010, 100, 0), world.Get<WorldTransform>(child).Position);
        Double3 far = world.Get<WorldTransform>(grandchild).Position;
        Assert.True(Double3.Distance(far, new Double3(5_000_012, 100, 0)) < 1e-4, far.ToString());
        Assert.Equal(new Vector3(2, 2, 2), world.Get<WorldTransform>(grandchild).Scale);
    }

    [Fact]
    public void MovingTheParentMovesTheChildOnTheNextFrame()
    {
        using World world = NewWorld();
        Entity parent = Spawn(world, Transform.At(Double3.Zero));
        Entity child = Spawn(world, Transform.At(new Double3(1, 0, 0)), parent);
        world.Progress(0.016f);
        Assert.Equal(1, world.Get<WorldTransform>(child).Position.X);

        world.Ensure<Transform>(parent).Position = new Double3(100, 0, 0);
        world.Progress(0.016f);

        Assert.Equal(101, world.Get<WorldTransform>(child).Position.X);
    }

    [Fact]
    public void ReparentingAChildUsesTheNewParent()
    {
        using World world = NewWorld();
        Entity a = Spawn(world, Transform.At(new Double3(100, 0, 0)));
        Entity b = Spawn(world, Transform.At(new Double3(-100, 0, 0)));
        Entity child = Spawn(world, Transform.At(new Double3(1, 0, 0)), a);
        world.Progress(0.016f);
        Assert.Equal(101, world.Get<WorldTransform>(child).Position.X);

        world.Remove(child, World.Pair(new Entity(Flecs.ChildOf), a));
        world.Add(child, World.Pair(new Entity(Flecs.ChildOf), b));
        world.Progress(0.016f);

        Assert.Equal(-99, world.Get<WorldTransform>(child).Position.X);
    }

    [Fact]
    public void WhatASystemMakesAndMovesIsInItsPlaceInTheSameFrame()
    {
        using var world = new World();
        Entity left = world.CreateEntity();
        Entity right = world.CreateEntity();
        world.Set(left, Transform.Identity with { Position = new Double3(-10, 0, 0) });
        world.Set(right, Transform.Identity with { Position = new Double3(10, 0, 0) });
        Entity ball = world.CreateEntity();
        world.SetParent(ball, left);
        world.Set(ball, Transform.Identity);
        Entity made = default;
        _ = world.AddSystem("Pass", [new QueryTerm(world.Component<Transform>())], Phase.OnUpdate, (in TableView _) =>
        {
            if (made.IsNull)
            {
                world.SetParent(ball, right);
                world.Set(ball, Transform.Identity with { Position = new Double3(0, 1, 0) });
                made = world.CreateEntity();
                world.SetParent(made, right);
                world.Set(made, Transform.Identity with { Position = new Double3(0, 2, 0) });
            }
        });
        world.Progress(0.016f);
        Assert.Equal(new Double3(10, 1, 0), world.Get<WorldTransform>(ball).Position);
        Assert.Equal(new Double3(10, 2, 0), world.Get<WorldTransform>(made).Position);
    }

    [Fact]
    public void TheComponentsAreDescribedForFlecsAndKeepTheirFullPrecision()
    {
        using World world = NewWorld();
        Entity id = world.Component<Transform>();
        ComponentInfo info = world.GetComponentInfo(id)!;

        Assert.Equal(56, info.Size); // 24 + 16 + 12, padded to the 8-byte alignment of the position
        Assert.Equal(8, info.Alignment);
        Assert.Equal(FieldKind.Double3, info.FindField("Position")!.Kind);
        Assert.Equal(FieldKind.Quaternion, info.FindField("Rotation")!.Kind);
        Assert.Equal(FieldKind.Vector3, info.FindField("Scale")!.Kind);

        string json = world.ToJson(new Transform(new Double3(1234567.890123456, 0, 0), Quaternion.Identity, Vector3.One));
        Assert.Contains("1234567.890123456", json);
        Assert.Contains("\"Rotation\":{\"x\":0, \"y\":0, \"z\":0, \"w\":1}", json);
    }

    [Fact]
    public void FieldAccessNarrowsAPositionForScriptsAndWidensItBack()
    {
        using World world = NewWorld();
        Entity id = world.Component<Transform>();
        ComponentInfo info = world.GetComponentInfo(id)!;
        var transform = Transform.Identity;
        byte* data = (byte*)&transform;

        FieldAccess.Write(data, info.FindField("Position")!, Value.Vector(new Vector3(1.5f, -2, 3)));
        FieldAccess.Write(data, info.FindField("Rotation")!, Value.Quat(new Quaternion(0, 1, 0, 0)));

        Assert.Equal(new Double3(1.5, -2, 3), transform.Position);
        Assert.Equal(new Quaternion(0, 1, 0, 0), transform.Rotation);
        Assert.Equal(new Vector3(1.5f, -2, 3), FieldAccess.Read(data, info.FindField("Position")!).ToVector3());
        Assert.Equal(new Quaternion(0, 1, 0, 0), FieldAccess.Read(data, info.FindField("Rotation")!).ToQuaternion());
        Assert.Throws<ValueException>(() => FieldAccess.Write(data, info.FindField("Rotation")!, Value.Vector(Vector3.One)));
    }

    [Fact]
    public void AnAnchoredChildHangsFromThatPlaceOfItsParentUntilItLeavesIt()
    {
        using World world = NewWorld();
        Entity body = Spawn(world, new Transform(new Double3(1e7, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), new Vector3(2)));
        Entity sword = Spawn(world, Transform.At(new Double3(0, 0, 1)), body);
        Entity gem = Spawn(world, Transform.At(new Double3(0, 1, 0)), sword);
        world.Set(sword, ParentAnchor.From(new Trs(new Double3(1, 1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2), Vector3.One)));

        // The sword is one along the anchor's Z, which is down (-Y) in the body: (1, 0, 0), then twice as far and turned about Y. The gem is one along the sword's Y, the body's Z.
        world.Progress(0.016f);
        foreach ((Entity entity, Vector3 expected) in new[] { (sword, new Vector3(0, 0, -2)), (gem, new Vector3(2, 0, -2)) })
        {
            Trs computed = world.ComputeWorldTransform(entity);
            Assert.True(Vector3.Distance(expected, (Vector3)(computed.Position - new Double3(1e7, 0, 0))) < 1e-4f, $"{computed.Position}");
            Assert.Equal(computed, world.Get<WorldTransform>(entity).ToTrs());
        }

        // What puts it at a place of the world.
        Trs there = new(new Double3(1e7 + 3, 4, 5), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1), new Vector3(3));
        world.Set(sword, Transform.From(there.InLocalOf(world.ComputeParentSpace(sword))));
        Assert.True((world.ComputeWorldTransform(sword).Position - there.Position).Length() < 1e-4);
        Assert.Equal(Trs.Identity, world.ComputeParentSpace(body));

        // It leaves the parent and stays where it is; the anchor was a place of that parent.
        world.Reparent(sword, null, keepWorldTransform: true);
        Assert.False(world.Has<ParentAnchor>(sword));
        world.Progress(0.016f);
        Assert.True((world.Get<WorldTransform>(sword).Position - there.Position).Length() < 1e-4);
    }

    [Fact]
    public void AZeroedAnchorIsNoneAndNoSceneHasIt()
    {
        using World world = NewWorld();
        Entity body = Spawn(world, Transform.At(new Double3(1, 0, 0)));
        Entity sword = Spawn(world, Transform.At(new Double3(0, 2, 0)), body);
        world.Add<ParentAnchor>(sword);
        world.Progress(0.016f);
        Assert.Equal(new Double3(1, 2, 0), world.Get<WorldTransform>(sword).Position);
        Assert.Equal(new Double3(1, 2, 0), world.ComputeWorldTransform(sword).Position);
        Assert.DoesNotContain(nameof(ParentAnchor), world.SaveScene(), StringComparison.Ordinal);

        // A parent with no place of its own is at the origin, and what hangs from it still hangs from the anchor.
        world.Set(sword, ParentAnchor.From(new Trs(new Double3(0, 0, 3), Quaternion.Identity, Vector3.One)));
        world.Remove<Transform>(body);
        world.Remove<WorldTransform>(body);
        world.Progress(0.016f);
        Assert.Equal(new Double3(0, 2, 3), world.Get<WorldTransform>(sword).Position);
        Assert.Equal(new Double3(0, 2, 3), world.ComputeWorldTransform(sword).Position);
    }
}
