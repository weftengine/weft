using System.Numerics;
using Weft.Core.Numerics;

namespace Weft.Physics;

/// <summary>Where a <see cref="Joint"/>'s frame is: the one place that turns its <see cref="Joint.Anchor"/> and <see cref="Joint.Axis"/> into a point and two axes, for the simulation and for an editor's gizmos.</summary>
public static class JointFrame
{
    /// <summary>
    /// The joint's X axis (<paramref name="axis"/> as a unit vector; 0 is +X) and its Y axis, the entity's own Y made to stand at a right angle to X (its Z when the axis is along Y), both in the entity's own space.
    /// </summary>
    public static (Vector3 AxisX, Vector3 AxisY) LocalAxes(Vector3 axis)
    {
        Vector3 x = axis.LengthSquared() > 1e-12f ? Vector3.Normalize(axis) : Vector3.UnitX;
        Vector3 y = Vector3.UnitY - (x * Vector3.Dot(x, Vector3.UnitY));
        if (y.LengthSquared() <= 1e-6f)
        {
            y = Vector3.UnitZ - (x * Vector3.Dot(x, Vector3.UnitZ));
        }

        return (x, Vector3.Normalize(y));
    }

    /// <summary>The joint's anchor in the world and its two axes, for an entity placed at <paramref name="placement"/> (its world transform).</summary>
    public static (Double3 Position, Vector3 AxisX, Vector3 AxisY) Of(in Trs placement, in Joint joint)
    {
        (Vector3 x, Vector3 y) = LocalAxes(joint.Axis);
        return (placement.TransformPoint(joint.Anchor), Vector3.Normalize(Vector3.Transform(x, placement.Rotation)), Vector3.Normalize(Vector3.Transform(y, placement.Rotation)));
    }
}
