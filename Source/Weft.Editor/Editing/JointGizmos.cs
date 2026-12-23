using System;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>
/// What the viewport draws for a selected <see cref="Joint"/>: the anchor (a small sphere), the axis (an arrow), a line to the connected entity, and what the kind limits: a hinge's arc from its lowest to its highest angle (a
/// full circle when it is free), a slider's range along its axis, a distance's reach (three circles around the connected anchor), a cone's cone, a swing-twist's elliptical cone and twist arc, and a six-DOF's three axes.
/// It is drawn from the component and the entity's placement alone (the frame is <see cref="JointFrame"/>'s), so that editing, where no physics world runs, shows it as well as playing.
/// </summary>
public static class JointGizmos
{
    /// <summary>How long the axis arrow and how big the arcs are, in metres.</summary>
    public const float Size = 0.5f;

    /// <summary>The colour of the axis.</summary>
    public static uint AxisColor { get; } = DebugColor.Cyan;

    /// <summary>The colour of the limits.</summary>
    public static uint LimitColor { get; } = DebugColor.Yellow;

    /// <summary>The colour of the line to the connected entity, and of the rest pose.</summary>
    public static uint LinkColor { get; } = DebugColor.Rgba(150, 150, 160, 200);

    /// <summary>Whether <paramref name="entity"/> has a <see cref="Joint"/> that this draws.</summary>
    public static bool HasShape(World world, Entity entity) => world.Has<Joint>(entity);

    /// <summary>Draws the joint on <paramref name="entity"/> (placed at <paramref name="placement"/>) with its anchor in <paramref name="anchorColor"/>. False when the entity has no joint.</summary>
    public static bool Draw(DebugDraw debug, World world, Entity entity, in Trs placement, uint anchorColor)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        if (!world.TryGet(entity, out Joint joint))
        {
            return false;
        }

        (Double3 anchor, Vector3 x, Vector3 y) = JointFrame.Of(in placement, in joint);
        Vector3 z = Vector3.Cross(x, y);
        debug.Sphere(anchor, 0.05f, anchorColor, 12);

        Double3 other = anchor;
        bool hasOther = false;
        if (!joint.Connected.IsNull && world.IsAlive(joint.Connected) && world.TryGet(joint.Connected, out WorldTransform connected))
        {
            Trs there = connected.ToTrs();
            other = joint.ManualConnectedAnchor ? there.TransformPoint(joint.ConnectedAnchor) : there.Position;
            hasOther = true;
            debug.Line(anchor, other, LinkColor);
        }
        else if (joint.ManualConnectedAnchor)
        {
            other = (Double3)joint.ConnectedAnchor;
            hasOther = true;
            debug.Line(anchor, other, LinkColor);
        }

        bool free = joint.LowerLimit == 0 && joint.UpperLimit == 0;
        switch (joint.Kind)
        {
            case JointKind.Fixed:
                debug.Arrow(anchor, anchor + (x * (Size * 0.8f)), DebugColor.Red, 0.08f);
                debug.Arrow(anchor, anchor + (y * (Size * 0.8f)), DebugColor.Green, 0.08f);
                debug.Arrow(anchor, anchor + (z * (Size * 0.8f)), DebugColor.Blue, 0.08f);
                break;

            case JointKind.Point:
                debug.Sphere(anchor, Size * 0.4f, LimitColor, 16);
                break;

            case JointKind.Hinge:
                Axis(debug, anchor, x);
                Arc(debug, anchor, y, z, Size, free ? -180 : joint.LowerLimit, free ? 180 : joint.UpperLimit, free ? LinkColor : LimitColor, rays: !free);
                debug.Line(anchor, anchor + (y * Size), LinkColor); // the rest pose, where the angle is 0
                break;

            case JointKind.Slider:
                Axis(debug, anchor, x);
                Slider(debug, anchor, x, y, free ? -1 : joint.LowerLimit, free ? 1 : joint.UpperLimit, free);
                break;

            case JointKind.Distance:
                if (hasOther)
                {
                    float reach = joint.UpperLimit > 0 ? joint.UpperLimit : (float)(anchor - other).Length();
                    debug.Sphere(other, reach, LimitColor, 32);
                    if (joint.LowerLimit > 0)
                    {
                        debug.Sphere(other, joint.LowerLimit, LinkColor, 24);
                    }
                }

                break;

            case JointKind.Cone:
                Axis(debug, anchor, x);
                Cone(debug, anchor, x, y, z, joint.SwingLimit, joint.SwingLimit);
                break;

            case JointKind.SwingTwist:
                Axis(debug, anchor, x);
                Cone(debug, anchor, x, y, z, joint.SwingLimit, joint.SwingLimit2);
                Arc(debug, anchor, y, z, Size * 0.4f, joint.LowerLimit == 0 && joint.UpperLimit == 0 ? -180 : joint.LowerLimit, joint.LowerLimit == 0 && joint.UpperLimit == 0 ? 180 : joint.UpperLimit, LimitColor, rays: joint.LowerLimit != 0 || joint.UpperLimit != 0);
                break;

            case JointKind.SixDof:
                debug.Arrow(anchor, anchor + (x * Size), DebugColor.Red, 0.08f);
                debug.Arrow(anchor, anchor + (y * Size), DebugColor.Green, 0.08f);
                debug.Arrow(anchor, anchor + (z * Size), DebugColor.Blue, 0.08f);
                SixDofRange(debug, anchor, x, joint.MoveX, joint.LinearLower.X, joint.LinearUpper.X);
                SixDofRange(debug, anchor, y, joint.MoveY, joint.LinearLower.Y, joint.LinearUpper.Y);
                SixDofRange(debug, anchor, z, joint.MoveZ, joint.LinearLower.Z, joint.LinearUpper.Z);
                break;

            default:
                break;
        }

        return true;
    }

    private static void Axis(DebugDraw debug, Double3 anchor, Vector3 x) => debug.Arrow(anchor - (x * (Size * 0.6f)), anchor + (x * Size), AxisColor, 0.1f);

    // An arc in the plane of u and v, from `from` to `to` degrees measured from u toward v, as its outline; with rays it has a radius to each end.
    private static void Arc(DebugDraw debug, Double3 center, Vector3 u, Vector3 v, float radius, float from, float to, uint color, bool rays)
    {
        float low = Math.Min(from, to);
        float high = Math.Max(from, to);
        int segments = Math.Max(2, (int)MathF.Ceiling((high - low) / 10));
        Double3 previous = Point(center, u, v, radius, low);
        if (rays)
        {
            debug.Line(center, previous, color);
        }

        for (int i = 1; i <= segments; i++)
        {
            Double3 next = Point(center, u, v, radius, low + ((high - low) * i / segments));
            debug.Line(previous, next, color);
            previous = next;
        }

        if (rays)
        {
            debug.Line(center, previous, color);
        }
    }

    private static Double3 Point(Double3 center, Vector3 u, Vector3 v, float radius, float degrees)
    {
        float angle = degrees * MathF.PI / 180;
        return center + (u * (MathF.Cos(angle) * radius)) + (v * (MathF.Sin(angle) * radius));
    }

    private static void Slider(DebugDraw debug, Double3 anchor, Vector3 x, Vector3 y, float low, float high, bool free)
    {
        Double3 a = anchor + (x * low);
        Double3 b = anchor + (x * high);
        uint color = free ? LinkColor : LimitColor;
        debug.Line(a, b, color);
        if (!free)
        {
            foreach (Double3 end in new[] { a, b })
            {
                debug.Line(end - (y * 0.08f), end + (y * 0.08f), color);
            }
        }
    }

    // A cone about x with half angles `normal` (swinging toward z, about y) and `plane` (toward y, about z), as an ellipse at the distance of the arrow and four edges from the tip. 0 is a line.
    internal static void Cone(DebugDraw debug, Double3 apex, Vector3 x, Vector3 y, Vector3 z, float normal, float plane, float size = Size, uint? color = null)
    {
        uint edge = color ?? LimitColor;
        float a = Math.Clamp(normal, 0, 180) * MathF.PI / 180;
        float b = Math.Clamp(plane, 0, 180) * MathF.PI / 180;
        const int Segments = 32;
        Double3 previous = default;
        for (int i = 0; i <= Segments; i++)
        {
            float t = i * MathF.Tau / Segments;
            // The swing about y is a*cos(t) and about z is b*sin(t): the edge of a cone with these half angles.
            float swingZ = a * MathF.Cos(t);
            float swingY = b * MathF.Sin(t);
            float angle = MathF.Sqrt((swingZ * swingZ) + (swingY * swingY));
            Vector3 direction = (x * MathF.Cos(angle)) + (SwingDirection(y, z, swingY, swingZ) * MathF.Sin(angle));
            Double3 point = apex + (direction * size);
            if (i > 0)
            {
                debug.Line(previous, point, edge);
            }

            if (i % (Segments / 4) == 0 && i < Segments)
            {
                debug.Line(apex, point, edge);
            }

            previous = point;
        }
    }

    private static Vector3 SwingDirection(Vector3 y, Vector3 z, float swingY, float swingZ)
    {
        Vector3 d = (z * swingZ) + (y * swingY);
        return d.LengthSquared() < 1e-12f ? Vector3.Zero : Vector3.Normalize(d);
    }

    private static void SixDofRange(DebugDraw debug, Double3 anchor, Vector3 axis, JointAxisMode mode, float low, float high)
    {
        if (mode == JointAxisMode.Limited)
        {
            debug.Line(anchor + (axis * low), anchor + (axis * high), LimitColor);
        }
        else if (mode == JointAxisMode.Free)
        {
            debug.Line(anchor - (axis * Size), anchor + (axis * Size), LinkColor);
        }
    }
}
