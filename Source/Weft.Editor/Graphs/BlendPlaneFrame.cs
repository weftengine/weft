using System;
using System.Collections.Generic;
using System.Numerics;

namespace Weft.Editor.Graphs;

/// <summary>The part of the plane of a blend that its editor shows, and where that is in a picture of <see cref="Size"/>: the first parameter goes to the right, the second up.</summary>
/// <param name="Low">The lowest values that show.</param>
/// <param name="High">The highest.</param>
/// <param name="Size">The size of the picture, in points.</param>
public readonly record struct BlendPlaneFrame(Vector2 Low, Vector2 High, Vector2 Size)
{
    /// <summary>The frame that shows <paramref name="points"/> and the middle of the plane, with room around them to drag one farther out.</summary>
    public static BlendPlaneFrame Around(IReadOnlyList<Vector2> points, Vector2 size)
    {
        ArgumentNullException.ThrowIfNull(points);
        Vector2 low = Vector2.Zero;
        Vector2 high = Vector2.Zero;
        foreach (Vector2 point in points)
        {
            low = Vector2.Min(low, point);
            high = Vector2.Max(high, point);
        }

        Vector2 room = (high - low) * 0.3f;
        room = new Vector2(room.X > 0f ? room.X : 1f, room.Y > 0f ? room.Y : 1f);
        return new BlendPlaneFrame(low - room, high + room, size);
    }

    /// <summary>Where a place of the plane is in the picture.</summary>
    public Vector2 ToPicture(Vector2 place)
    {
        Vector2 share = (place - Low) / (High - Low);
        return new Vector2(share.X, 1f - share.Y) * Size;
    }

    /// <summary>The place of the plane at a point of the picture, not outside of what shows, as a number that is easy to read: a hundredth of what shows, or a rounder one.</summary>
    public Vector2 ToPlane(Vector2 picture)
    {
        Vector2 share = Vector2.Clamp(picture / Size, Vector2.Zero, Vector2.One);
        Vector2 place = Low + (new Vector2(share.X, 1f - share.Y) * (High - Low));
        return new Vector2(Round(place.X, High.X - Low.X), Round(place.Y, High.Y - Low.Y));
    }

    private static float Round(float value, float range)
    {
        double step = Math.Pow(10, Math.Floor(Math.Log10(range / 100.0)));
        return (float)(Math.Round(value / step) * step);
    }
}
