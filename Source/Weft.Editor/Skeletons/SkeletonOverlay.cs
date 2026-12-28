using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Editor.Editing;
using Weft.Editor.Thumbnails;
using Weft.Native.CImGui;

namespace Weft.Editor.Skeletons;

/// <summary>The joints and the sockets of a skeleton over the picture of a model.</summary>
internal static unsafe class SkeletonOverlay
{
    private const uint ConstraintColor = 0xFFE07AC8;
    private const uint ColliderColor = 0xFFC8D26E;

    /// <summary>A joint, or after them a socket, in the picture.</summary>
    /// <param name="At">Where it is on the screen.</param>
    /// <param name="Seen">Whether it is before the camera.</param>
    /// <param name="Place">Where it is in the space of the model.</param>
    public readonly record struct Point(Vector2 At, bool Seen, JointPlace Place);

    /// <summary>The points of the joints and then of the sockets, for a square picture with its upper left corner at <paramref name="corner"/> and sides of <paramref name="side"/>.</summary>
    public static Point[] PointsOf(SkeletonAsset skeleton, JointPlace[] joints, in ThumbnailView view, Vector2 corner, float side)
    {
        var points = new Point[joints.Length + skeleton.Sockets.Count];
        for (int i = 0; i < points.Length; i++)
        {
            JointPlace place = i < joints.Length ? joints[i] : SkeletonEditorModel.PlaceOf(skeleton, joints, skeleton.Sockets[i - joints.Length]);
            bool seen = view.TryProject(place.Position, out Vector2 at);
            points[i] = new Point(corner + (at * side), seen, place);
        }

        return points;
    }

    /// <summary>The point that is nearest to <paramref name="mouse"/>, not farther than <paramref name="reach"/>; a socket goes before the joint it is on. -1 for none.</summary>
    public static int Nearest(ReadOnlySpan<Point> points, Vector2 mouse, float reach)
    {
        int best = -1;
        float distance = reach;
        for (int i = 0; i < points.Length; i++)
        {
            float to = Vector2.Distance(points[i].At, mouse);
            if (points[i].Seen && to <= distance)
            {
                (best, distance) = (i, to);
            }
        }

        return best;
    }

    /// <summary>Draws them: a line from each joint to the one it hangs from, in the colour of its weight when a mask is shown, and the marked one with its axes and a line to what it goes by. <paramref name="right"/> is where the picture ends: names stay on this side of it.</summary>
    public static void Draw(ImDrawList* draw, SkeletonAsset skeleton, ReadOnlySpan<Point> points, IReadOnlyList<float>? weights, int marked, int hovered, bool names, in ThumbnailView view, Vector2 corner, float side, float right)
    {
        float dot = Gui.Scaled(3f);
        int joints = skeleton.Joints.Count;
        for (int i = 0; i < points.Length; i++)
        {
            int parent = i < joints ? skeleton.Joints[i].Parent : skeleton.Sockets[i - joints].Node is { Length: > 0 } on ? skeleton.FindJoint(on) : -1;
            if (parent >= 0 && points[i].Seen && points[parent].Seen)
            {
                Line(draw, points[parent].At, points[i].At, i >= joints ? SkeletonGizmos.SocketColor : ColorOf(weights, parent), Gui.Scaled(2f));
            }
        }

        // What stops the springs: strong for the marked joint, faint for the others.
        foreach (SkeletonCollider collider in skeleton.Colliders)
        {
            if (skeleton.FindJoint(collider.Joint) is >= 0 and var joint)
            {
                Outline(draw, points[joint].Place, collider, joint == marked ? ColliderColor : (ColliderColor & 0x00FFFFFF) | 0x70000000, view, corner, side);
            }
        }

        // What the marked joint goes by.
        if ((uint)marked < (uint)joints && points[marked].Seen)
        {
            foreach (SkeletonConstraint constraint in skeleton.Constraints)
            {
                if (constraint.Joint == skeleton.Joints[marked].Name && skeleton.FindJoint(constraint.Source) is >= 0 and var source && points[source].Seen)
                {
                    Line(draw, points[marked].At, points[source].At, ConstraintColor, Gui.Scaled(3f));
                }
            }
        }

        for (int i = 0; i < points.Length; i++)
        {
            if (!points[i].Seen)
            {
                continue;
            }

            uint color = i == marked ? SkeletonGizmos.MarkColor : i >= joints ? SkeletonGizmos.SocketColor : ColorOf(weights, i);
            ImGui.ImDrawListAddCircleFilled(draw, Gui.V(points[i].At), i == marked || i == hovered ? dot * 1.6f : dot, color, 12);
            ImGui.ImDrawListAddCircle(draw, Gui.V(points[i].At), i == marked || i == hovered ? dot * 1.6f : dot, 0xA0000000, 12, 1f, ImDrawFlags.None);
            if (names || i == marked || i == hovered)
            {
                Text(draw, points[i].At, dot * 2.5f, right, i < joints ? skeleton.Joints[i].Name : skeleton.Sockets[i - joints].Name);
            }
        }

        if ((uint)marked < (uint)points.Length && points[marked].Seen)
        {
            Axes(draw, points[marked], view, corner, side);
        }
    }

    /// <summary>The colour of a joint: that of bones, or with a mask from grey (nothing of it is in) to orange (all of it).</summary>
    internal static uint ColorOf(IReadOnlyList<float>? weights, int joint)
    {
        if (weights is null)
        {
            return SkeletonGizmos.BoneColor | 0xFF000000;
        }

        Vector3 color = Vector3.Lerp(new Vector3(90, 95, 105), new Vector3(255, 150, 40), Math.Clamp(weights[joint], 0f, 1f));
        return 0xFF000000 | ((uint)color.Z << 16) | ((uint)color.Y << 8) | (uint)color.X;
    }

    /// <summary>The circle that a sphere is in the picture: its middle and its radius, for a picture as in <see cref="PointsOf"/>. False for one that the camera is in, or that is behind it.</summary>
    public static bool TryCircle(Vector3 middle, float radius, in ThumbnailView view, Vector2 corner, float side, out Vector2 at, out float size)
    {
        float distance = Vector3.Distance(view.Position, middle);
        bool seen = view.TryProject(middle, out at) && distance > radius;
        at = corner + (at * side);
        size = seen ? radius / (MathF.Sqrt((distance * distance) - (radius * radius)) * MathF.Tan(ThumbnailFraming.VerticalFov * 0.5f)) * 0.5f * side : 0f;
        return seen;
    }

    private static void Outline(ImDrawList* draw, in JointPlace joint, SkeletonCollider collider, uint color, in ThumbnailView view, Vector2 corner, float side)
    {
        Vector3 from = joint.Position + Vector3.Transform(collider.Position, joint.Rotation);
        if (!TryCircle(from, collider.Radius, view, corner, side, out Vector2 a, out float sizeA))
        {
            return;
        }

        ImGui.ImDrawListAddCircle(draw, Gui.V(a), sizeA, color, 32, Gui.Scaled(1.5f), ImDrawFlags.None);
        if (collider.End is not { } end || !TryCircle(joint.Position + Vector3.Transform(end, joint.Rotation), collider.Radius, view, corner, side, out Vector2 b, out float sizeB))
        {
            return;
        }

        ImGui.ImDrawListAddCircle(draw, Gui.V(b), sizeB, color, 32, Gui.Scaled(1.5f), ImDrawFlags.None);
        if (Vector2.Distance(a, b) > 0.5f)
        {
            Vector2 along = Vector2.Normalize(b - a);
            var across = new Vector2(-along.Y, along.X);
            Line(draw, a + (across * sizeA), b + (across * sizeB), color, Gui.Scaled(1.5f));
            Line(draw, a - (across * sizeA), b - (across * sizeB), color, Gui.Scaled(1.5f));
        }
    }

    // As long on the screen whatever the distance: they say which way the joint is turned.
    private static void Axes(ImDrawList* draw, in Point point, in ThumbnailView view, Vector2 corner, float side)
    {
        float length = Vector3.Distance(view.Position, point.Place.Position) * 0.05f;
        ReadOnlySpan<(Vector3 Axis, uint Color)> axes = [(Vector3.UnitX, 0xFF4040F0), (Vector3.UnitY, 0xFF40D040), (Vector3.UnitZ, 0xFFF07030)];
        foreach ((Vector3 axis, uint color) in axes)
        {
            if (view.TryProject(point.Place.Position + Vector3.Transform(axis * length, point.Place.Rotation), out Vector2 end))
            {
                Line(draw, point.At, corner + (end * side), color, Gui.Scaled(2.5f));
            }
        }
    }

    private static void Line(ImDrawList* draw, Vector2 from, Vector2 to, uint color, float thickness) => ImGui.ImDrawListAddLine(draw, Gui.V(from), Gui.V(to), color, thickness, ImDrawFlags.None);

    // Beside the point: on its right, or on its left when the picture ends before the name does.
    private static void Text(ImDrawList* draw, Vector2 point, float gap, float right, string text)
    {
        fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(text))
        {
            float width = ImGui.CalcTextSize(bytes, null, false, -1f).X;
            var at = new Vector2(point.X + gap + width > right ? point.X - gap - width : point.X + gap, point.Y - (ImGui.GetTextLineHeight() * 0.5f));
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at + Vector2.One), 0xC0000000, bytes, null);
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), 0xFFFFFFFF, bytes, null);
        }
    }
}
