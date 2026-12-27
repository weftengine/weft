using System;
using System.Numerics;
using Weft.Editor.Thumbnails;

namespace Weft.Editor.Preview;

/// <summary>A camera that goes around what is looked at, comes nearer and moves aside: that of the 3D views in the editor's windows. It is maths alone, with no input and no GPU.</summary>
public sealed class OrbitCamera
{
    /// <summary>How far the camera goes above and below, in radians: never over the top.</summary>
    public const float MaxPitch = 1.5f;

    /// <summary>The nearest and the farthest it goes, as <see cref="Zoom"/>.</summary>
    public static readonly (float Min, float Max) ZoomRange = (0.2f, 60f);

    /// <summary>The side the camera is on, around the vertical axis, in radians: 0 is in front of the model.</summary>
    public float Yaw { get; private set; }

    /// <summary>How far the camera is above the model, in radians.</summary>
    public float Pitch { get; private set; }

    /// <summary>How much nearer the camera is than where it sees everything: 1 is all of it.</summary>
    public float Zoom { get; private set; }

    /// <summary>What the camera looks at, from the middle of the box.</summary>
    public Vector3 Offset { get; private set; }

    /// <summary>A camera that sees everything from the three-quarter view of the thumbnails.</summary>
    public OrbitCamera() => Reset();

    /// <summary>The way from the model to the camera, of unit length.</summary>
    public Vector3 Direction => new(MathF.Sin(Yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), MathF.Cos(Yaw) * MathF.Cos(Pitch));

    /// <summary>Goes back to where everything is seen.</summary>
    public void Reset()
    {
        Yaw = MathF.Atan2(ThumbnailFraming.Direction.X, ThumbnailFraming.Direction.Z);
        Pitch = MathF.Asin(ThumbnailFraming.Direction.Y);
        Zoom = 1f;
        Offset = default;
    }

    /// <summary>Goes around the model, by angles in radians.</summary>
    public void Orbit(float yaw, float pitch)
    {
        Yaw = MathF.IEEERemainder(Yaw + yaw, MathF.Tau);
        Pitch = Math.Clamp(Pitch + pitch, -MaxPitch, MaxPitch);
    }

    /// <summary>Comes nearer (<paramref name="factor"/> over 1) or goes away.</summary>
    public void ZoomBy(float factor)
    {
        if (float.IsFinite(factor) && factor > 0f)
        {
            Zoom = Math.Clamp(Zoom * factor, ZoomRange.Min, ZoomRange.Max);
        }
    }

    /// <summary>Moves what is looked at with the pointer: <paramref name="moved"/> is in parts of the picture's side, right and down.</summary>
    public void Pan(in ThumbnailView view, Vector2 moved)
    {
        (Vector3 right, Vector3 up, _) = view.Axes;
        float side = 2f * MathF.Tan(ThumbnailFraming.VerticalFov * 0.5f) * Vector3.Distance(view.Position, view.Center);
        Offset += ((right * -moved.X) + (up * moved.Y)) * side;
    }

    /// <summary>Looks at <paramref name="point"/>, near enough for something of <paramref name="radius"/> to fill the picture.</summary>
    /// <param name="point">What to look at.</param>
    /// <param name="radius">How big it is.</param>
    /// <param name="min">The box of everything.</param>
    /// <param name="max">The box of everything.</param>
    public void LookAt(Vector3 point, float radius, Vector3 min, Vector3 max)
    {
        ThumbnailView all = ThumbnailFraming.For(min, max);
        Offset = point - all.Center;
        Zoom = Math.Clamp(all.Radius / MathF.Max(radius, 1e-6f), 1f, ZoomRange.Max);
    }

    /// <summary>The view of what is in the box from <paramref name="min"/> to <paramref name="max"/>.</summary>
    /// <param name="min">The box of everything.</param>
    /// <param name="max">The box of everything.</param>
    /// <param name="crop">How many times longer than the other side the picture is shown, 1 for a square: the camera stands back by as much, for everything to be in the part that is seen.</param>
    public ThumbnailView View(Vector3 min, Vector3 max, float crop = 1f)
    {
        ThumbnailView all = ThumbnailFraming.For(min, max, Direction);
        float away = Vector3.Distance(all.Position, all.Center) * MathF.Max(crop, 1f) / Zoom;
        Vector3 center = all.Center + Offset;
        return all with
        {
            Center = center,
            Position = center + (Direction * away),
            Near = away * 0.02f, // near a hand, an arm may be between it and the camera
            Far = (away + Offset.Length() + (all.Radius * 1.5f)) * 1.25f,
        };
    }
}
