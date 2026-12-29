using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Weft.Content.Models;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>Which colliders the viewport outlines.</summary>
public enum ColliderGizmoMode
{
    /// <summary>None.</summary>
    Off,

    /// <summary>The colliders of the selected entities, and those that make up the body of a selected rigidbody (its children's), brightly.</summary>
    Selected,

    /// <summary>Every collider of the scene, dimly, and the selected ones brightly.</summary>
    All,
}

/// <summary>What the outline of a collider needs to know about its model, and the editor gives from its project (a test gives its own).</summary>
public interface IColliderGizmoSource
{
    /// <summary>The box of the model with the handle <paramref name="model"/>, in its own space; false when the model is unknown or does not load.</summary>
    bool TryGetBounds(uint model, out Vector3 min, out Vector3 max);

    /// <summary>The collision shape the model was imported with, or null when it has none that can be read.</summary>
    ModelCollision? CollisionOf(uint model);
}

/// <summary>
/// Draws the shapes of <see cref="Collider"/> components as wireframes (debug lines) for the viewport, from the component, the entity's placement and the model's bounds and baked collision shape: a box, a sphere's
/// three circles, a capsule and a cylinder standing along Y, and for a model collider the hulls' edges, its box, or the bounding box of its triangle mesh. It follows what <see cref="ColliderGeometry"/> says the
/// physics world builds (the same sizes, center and turn, the entity's scale, a round shape scaled evenly), and needs no physics world: edit mode draws them as well as Play does.
/// </summary>
public static class ColliderGizmos
{
    /// <summary>How many segments a circle has.</summary>
    public const int CircleSegments = 24;

    /// <summary>How many segments the arc of a capsule's cap has.</summary>
    public const int ArcSegments = 12;

    /// <summary>The colour of the collider of a selected entity.</summary>
    public static uint SelectedColor { get; } = DebugColor.Rgba(60, 255, 90);

    /// <summary>The colour of the other colliders when all are shown.</summary>
    public static uint DimColor { get; } = DebugColor.Rgba(60, 170, 90, 190);

    /// <summary>The colour of a selected trigger.</summary>
    public static uint SelectedTriggerColor { get; } = DebugColor.Rgba(255, 210, 50);

    /// <summary>The colour of the other triggers when all colliders are shown.</summary>
    public static uint DimTriggerColor { get; } = DebugColor.Rgba(170, 140, 35, 190);

    private static readonly ConditionalWeakTable<ModelCollision, List<(Vector3 A, Vector3 B)>[]> HullEdgeCache = [];

    /// <summary>
    /// Draws the colliders <paramref name="mode"/> asks for into <paramref name="debug"/>: the ones of the selected entities (and of the children that make up a selected rigidbody) brightly, and with
    /// <see cref="ColliderGizmoMode.All"/> every other one dimly. Returns how many colliders were drawn.
    /// </summary>
    public static int Draw(DebugDraw debug, World world, IColliderGizmoSource source, ColliderGizmoMode mode, IReadOnlyList<Entity> selected, Func<Entity, bool>? include = null)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selected);
        if (mode == ColliderGizmoMode.Off)
        {
            return 0;
        }

        var bright = new HashSet<Entity>();
        foreach (Entity entity in selected)
        {
            if (!world.IsAlive(entity))
            {
                continue;
            }

            if (world.Has<Collider>(entity))
            {
                bright.Add(entity);
            }

            if (world.Has<Rigidbody>(entity))
            {
                CollectBelow(world, entity, bright);
            }
        }

        int drawn = 0;
        foreach (Entity entity in bright)
        {
            if ((include is null || include(entity)) && Draw(debug, world, source, entity, bright: true))
            {
                drawn++;
            }
        }

        if (mode == ColliderGizmoMode.All)
        {
            foreach (Entity entity in world.UserEntities())
            {
                if (!bright.Contains(entity) && (include is null || include(entity)) && world.Has<Collider>(entity) && Draw(debug, world, source, entity, bright: false))
                {
                    drawn++;
                }
            }
        }

        return drawn;
    }

    // The colliders of a body that are on its children: the ones below that have no rigidbody of their own, as the physics world merges them.
    private static void CollectBelow(World world, Entity body, HashSet<Entity> into)
    {
        foreach (Entity child in world.Children(body))
        {
            if (world.Has<Rigidbody>(child))
            {
                continue;
            }

            if (world.Has<Collider>(child))
            {
                into.Add(child);
            }

            CollectBelow(world, child, into);
        }
    }

    /// <summary>The colour a collider is drawn in.</summary>
    public static uint ColorOf(bool bright, bool trigger) => bright ? (trigger ? SelectedTriggerColor : SelectedColor) : (trigger ? DimTriggerColor : DimColor);

    /// <summary>Draws the collider of <paramref name="entity"/>; false when it has none, has no placement, or its shape cannot be drawn (a model collider whose model has no collision shape).</summary>
    public static bool Draw(DebugDraw debug, World world, IColliderGizmoSource source, Entity entity, bool bright)
    {
        if (!world.TryGet(entity, out Collider collider) || !world.TryGet(entity, out WorldTransform placed))
        {
            return false;
        }

        uint model = collider.Model != 0 ? collider.Model : world.TryGet(entity, out ModelRenderer renderer) ? renderer.Model : 0;
        bool hasBounds = false;
        Vector3 min = default;
        Vector3 max = default;
        if (model != 0)
        {
            hasBounds = source.TryGetBounds(model, out min, out max);
        }

        ColliderGeometry.Resolved size = ColliderGeometry.Resolve(in collider, hasBounds, min, max);
        Trs placement = placed.ToTrs();
        if (collider.Shape != ColliderShape.Box && collider.Shape != ColliderShape.Model)
        {
            // The world makes a round shape under an uneven scale evenly scaled.
            Vector3 scale = placement.Scale;
            if (scale.X != scale.Y || scale.Y != scale.Z)
            {
                placement.Scale = new Vector3((Math.Abs(scale.X) + Math.Abs(scale.Y) + Math.Abs(scale.Z)) / 3);
            }
        }

        var frame = new Frame(debug, placement, size.Center, ColliderGeometry.TurnOf(in collider), ColorOf(bright, collider.IsTrigger));
        switch (collider.Shape)
        {
            case ColliderShape.Box:
                frame.Box(Vector3.Zero, size.Size / 2);
                return true;

            case ColliderShape.Sphere:
                frame.Circle(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, size.Radius);
                frame.Circle(Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, size.Radius);
                frame.Circle(Vector3.Zero, Vector3.UnitZ, Vector3.UnitX, size.Radius);
                return true;

            case ColliderShape.Cylinder:
                frame.Tube(size.Radius, size.Height / 2);
                return true;

            case ColliderShape.Capsule:
            {
                float straight = Math.Max((size.Height / 2) - size.Radius, 0);
                frame.Tube(size.Radius, straight);
                frame.Arc(new Vector3(0, straight, 0), Vector3.UnitX, Vector3.UnitY, size.Radius, 0);
                frame.Arc(new Vector3(0, straight, 0), Vector3.UnitZ, Vector3.UnitY, size.Radius, 0);
                frame.Arc(new Vector3(0, -straight, 0), Vector3.UnitX, Vector3.UnitY, size.Radius, MathF.PI);
                frame.Arc(new Vector3(0, -straight, 0), Vector3.UnitZ, Vector3.UnitY, size.Radius, MathF.PI);
                return true;
            }

            default:
                return model != 0 && source.CollisionOf(model) is { } collision && DrawModelShape(in frame, collision);
        }
    }

    private static bool DrawModelShape(in Frame frame, ModelCollision collision)
    {
        switch (collision.Kind)
        {
            case CollisionKind.Box:
                frame.Box(collision.BoxCenter, collision.BoxHalfExtents);
                return true;

            case CollisionKind.ConvexHull or CollisionKind.Decomposed:
                foreach (List<(Vector3 A, Vector3 B)> hull in HullEdgesOf(collision))
                {
                    foreach ((Vector3 a, Vector3 b) in hull)
                    {
                        frame.Line(a, b);
                    }
                }

                return true;

            case CollisionKind.Mesh when collision.MeshVertices.Length > 0:
            {
                Vector3 low = collision.MeshVertices[0];
                Vector3 high = low;
                foreach (Vector3 vertex in collision.MeshVertices)
                {
                    low = Vector3.Min(low, vertex);
                    high = Vector3.Max(high, vertex);
                }

                frame.Box((low + high) / 2, (high - low) / 2);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>The edges of each hull of a convex hull or decomposed shape (made once for a shape, and kept as long as the shape is).</summary>
    public static IReadOnlyList<List<(Vector3 A, Vector3 B)>> HullEdgesOf(ModelCollision collision)
    {
        ArgumentNullException.ThrowIfNull(collision);
        if (!HullEdgeCache.TryGetValue(collision, out List<(Vector3 A, Vector3 B)>[]? edges))
        {
            edges = new List<(Vector3, Vector3)>[collision.Hulls.Count];
            for (int i = 0; i < edges.Length; i++)
            {
                edges[i] = [.. ConvexHullEdges.Of(collision.Hulls[i])];
            }

            HullEdgeCache.Add(collision, edges);
        }

        return edges;
    }

    /// <summary>One collider's lines: a point of the shape's own space goes to the entity's space (turned, then moved to the center), then to the world.</summary>
    private readonly struct Frame(DebugDraw debug, Trs placement, Vector3 center, Quaternion turn, uint color)
    {
        public void Line(Vector3 a, Vector3 b) => debug.Line(World(a), World(b), color);

        private Double3 World(Vector3 shapePoint) => placement.TransformPoint(center + Vector3.Transform(shapePoint, turn));

        public void Box(Vector3 middle, Vector3 half)
        {
            for (int i = 0; i < 8; i++)
            {
                for (int bit = 1; bit < 8; bit <<= 1)
                {
                    if ((i & bit) == 0)
                    {
                        Line(Corner(i), Corner(i | bit));
                    }
                }
            }

            Vector3 Corner(int i) => middle + new Vector3((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z);
        }

        public void Circle(Vector3 around, Vector3 axisA, Vector3 axisB, float radius)
        {
            Vector3 previous = around + (axisA * radius);
            for (int i = 1; i <= CircleSegments; i++)
            {
                float angle = i * MathF.Tau / CircleSegments;
                Vector3 next = around + (axisA * (MathF.Cos(angle) * radius)) + (axisB * (MathF.Sin(angle) * radius));
                Line(previous, next);
                previous = next;
            }
        }

        /// <summary>Half a circle from the angle <paramref name="from"/>, in the plane of <paramref name="axisA"/> and <paramref name="axisB"/>.</summary>
        public void Arc(Vector3 around, Vector3 axisA, Vector3 axisB, float radius, float from)
        {
            Vector3 previous = around + (axisA * (MathF.Cos(from) * radius)) + (axisB * (MathF.Sin(from) * radius));
            for (int i = 1; i <= ArcSegments; i++)
            {
                float angle = from + (i * MathF.PI / ArcSegments);
                Vector3 next = around + (axisA * (MathF.Cos(angle) * radius)) + (axisB * (MathF.Sin(angle) * radius));
                Line(previous, next);
                previous = next;
            }
        }

        /// <summary>A circle at each end of <paramref name="halfHeight"/> along Y and four lines between them.</summary>
        public void Tube(float radius, float halfHeight)
        {
            Circle(new Vector3(0, halfHeight, 0), Vector3.UnitX, Vector3.UnitZ, radius);
            Circle(new Vector3(0, -halfHeight, 0), Vector3.UnitX, Vector3.UnitZ, radius);
            Line(new Vector3(radius, halfHeight, 0), new Vector3(radius, -halfHeight, 0));
            Line(new Vector3(-radius, halfHeight, 0), new Vector3(-radius, -halfHeight, 0));
            Line(new Vector3(0, halfHeight, radius), new Vector3(0, -halfHeight, radius));
            Line(new Vector3(0, halfHeight, -radius), new Vector3(0, -halfHeight, -radius));
        }
    }
}

/// <summary>The models of an open project as <see cref="ColliderGizmos"/> needs them: their bounds from the session's models, their baked collision shapes from <see cref="EditorProject.ModelCollisions"/>.</summary>
public sealed class ProjectColliderSource(EditorProject project) : IColliderGizmoSource
{
    /// <inheritdoc/>
    public bool TryGetBounds(uint model, out Vector3 min, out Vector3 max)
    {
        if (project.Session.Models.BoundsOf(model) is { } bounds)
        {
            (min, max) = bounds;
            return true;
        }

        min = max = default;
        return false;
    }

    /// <inheritdoc/>
    public ModelCollision? CollisionOf(uint model) => project.ModelCollisions.Of(model);
}
