using System;
using System.Numerics;
using Weft.Content;
using Weft.Rendering;

namespace Weft.Editor.Thumbnails;

/// <summary>Where the camera of a thumbnail stands: it looks at <see cref="Center"/> from <see cref="Position"/> and sees the whole sphere of <see cref="Radius"/> around it.</summary>
/// <param name="Center">The middle of the model's box, in the model's own space.</param>
/// <param name="Radius">The radius of the sphere around the box (at least <see cref="ThumbnailFraming.MinRadius"/>).</param>
/// <param name="Position">Where the camera is.</param>
/// <param name="Near">The distance of the near plane.</param>
/// <param name="Far">How far the renderer's light clusters reach.</param>
public readonly record struct ThumbnailView(Vector3 Center, float Radius, Vector3 Position, float Near, float Far)
{
    /// <summary>A camera of the engine's renderer at <see cref="Position"/> looking at <see cref="Center"/>.</summary>
    public Camera ToCamera()
    {
        var camera = new Camera
        {
            Position = Position,
            VerticalFov = ThumbnailFraming.VerticalFov,
            Near = Near,
            ClusterFar = Far,
        };
        camera.LookAt(Center);
        return camera;
    }

    /// <summary>Which way right, up and into the picture are.</summary>
    public (Vector3 Right, Vector3 Up, Vector3 Forward) Axes
    {
        get
        {
            Vector3 forward = Vector3.Normalize(Center - Position);
            Vector3 right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
            return (right, Vector3.Cross(right, forward), forward);
        }
    }

    /// <summary>Where <paramref name="point"/> is in the square picture: from (0, 0), its upper left corner, to (1, 1). False for a point behind the camera.</summary>
    public bool TryProject(Vector3 point, out Vector2 at)
    {
        (Vector3 right, Vector3 up, Vector3 forward) = Axes;
        Vector3 from = point - Position;
        float depth = Vector3.Dot(from, forward);
        float half = MathF.Tan(ThumbnailFraming.VerticalFov * 0.5f) * depth;
        at = depth > Near ? new Vector2(0.5f + (Vector3.Dot(from, right) / half * 0.5f), 0.5f - (Vector3.Dot(from, up) / half * 0.5f)) : default;
        return depth > Near;
    }
}

/// <summary>The three-quarter view every model and material thumbnail is drawn from. Pure maths, tested without a GPU.</summary>
public static class ThumbnailFraming
{
    /// <summary>The smallest radius a model is framed at, so that an empty or flat model (a point, a plane) still gets a camera with a sensible near plane.</summary>
    public const float MinRadius = 1e-3f;

    /// <summary>The camera's vertical field of view, in radians (35 degrees: a little perspective, little distortion).</summary>
    public static readonly float VerticalFov = 35f * MathF.PI / 180f;

    /// <summary>The way the camera sits from the model: in front of it (glTF models face +Z), to the right and above.</summary>
    public static readonly Vector3 Direction = Vector3.Normalize(new Vector3(0.55f, 0.4f, 0.75f));

    /// <summary>The share of the picture the model's sphere fills: the rest is the margin around it.</summary>
    public const float Fill = 0.88f;

    /// <summary>
    /// The view that shows a model whose box is <paramref name="min"/> to <paramref name="max"/>. A box that is not finite or is inverted (a model with nothing in it) is taken to be the unit cube around the origin.
    /// </summary>
    public static ThumbnailView For(Vector3 min, Vector3 max) => For(min, max, Direction);

    /// <summary>As <see cref="For(Vector3, Vector3)"/>, seen from the side that <paramref name="direction"/> (of unit length) points to.</summary>
    public static ThumbnailView For(Vector3 min, Vector3 max, Vector3 direction)
    {
        if (!IsFinite(min) || !IsFinite(max) || min.X > max.X || min.Y > max.Y || min.Z > max.Z)
        {
            min = new Vector3(-0.5f);
            max = new Vector3(0.5f);
        }

        return Around((min + max) * 0.5f, MathF.Max((max - min).Length() * 0.5f, MinRadius), direction);
    }

    private static ThumbnailView Around(Vector3 center, float radius, Vector3 direction)
    {
        // The sphere of the model just fits the narrower side of the picture when the camera is radius / sin(fov / 2) away, and Fill leaves a margin.
        float distance = radius / MathF.Sin(VerticalFov * 0.5f) / Fill;
        return new ThumbnailView(
            center,
            radius,
            center + (direction * distance),
            MathF.Max(distance - (radius * 1.5f), distance * 0.05f),
            (distance + (radius * 1.5f)) * 1.25f);
    }

    /// <summary>
    /// The view of a model in the box <paramref name="min"/> to <paramref name="max"/>, as near as its vertices allow: the corners of the box of a ball, a bottle or a tree have nothing in them, and would leave it small in its picture. A model
    /// with a skeleton is framed by its box: its skeleton moves the vertices.
    /// </summary>
    public static ThumbnailView For(ModelData model, Vector3 min, Vector3 max)
    {
        ArgumentNullException.ThrowIfNull(model);
        ThumbnailView box = For(min, max);
        if (model.Skins.Count > 0)
        {
            return box;
        }

        float farthest = 0f;
        foreach (MeshInstance instance in model.Instances)
        {
            foreach (ref readonly Vertex vertex in model.Meshes[instance.Mesh].Vertices.AsSpan())
            {
                farthest = MathF.Max(farthest, Vector3.DistanceSquared(Vector3.Transform(vertex.Position, instance.World), box.Center));
            }
        }

        float radius = MathF.Sqrt(farthest);
        return float.IsFinite(radius) && radius >= MinRadius && radius < box.Radius ? Around(box.Center, radius, Direction) : box;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
