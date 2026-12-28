using System;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>Draws what a selected <see cref="Light"/> lights: a sphere as large as a point light reaches, the cone of a spot light with a second circle where it begins to fade, and the way the sun shines.</summary>
public static class LightGizmos
{
    private const float Most = 100f; // a light without a range reaches farther than its scene is wide

    /// <summary>Draws <paramref name="light"/> at <paramref name="placement"/> in <paramref name="color"/>.</summary>
    public static void Draw(DebugDraw debug, in Light light, in Trs placement, uint color)
    {
        ArgumentNullException.ThrowIfNull(debug);
        Vector3 forward = Vector3.Transform(-Vector3.UnitZ, placement.Rotation);
        Vector3 right = Vector3.Transform(Vector3.UnitX, placement.Rotation);
        Vector3 up = Vector3.Transform(Vector3.UnitY, placement.Rotation);
        Double3 at = placement.Position;
        switch ((LightKind)light.Kind)
        {
            case LightKind.Point:
                debug.Sphere(at, MathF.Min(light.Reach(), Most), color, 48);
                break;
            case LightKind.Spot:
                float reach = MathF.Min(light.Reach(), Most);
                Ring(debug, at, forward, right, up, reach, light.OuterAngle(), color, edges: true);
                if (light.InnerCone > 0f && light.InnerCone < light.OuterAngle())
                {
                    Ring(debug, at, forward, right, up, reach, light.InnerCone, color, edges: false);
                }

                break;
            default:
                foreach ((float x, float y) in (ReadOnlySpan<(float, float)>)[(0.5f, 0f), (-0.5f, 0f), (0f, 0.5f), (0f, -0.5f)])
                {
                    Double3 from = at + (Double3)((right * x) + (up * y));
                    debug.Line(from, from + (Double3)(forward * 1.5f), color);
                }

                break;
        }
    }

    // Where a cone of an angle from its middle meets the sphere of what the light reaches.
    private static void Ring(DebugDraw debug, Double3 at, Vector3 forward, Vector3 right, Vector3 up, float reach, float angle, uint color, bool edges)
    {
        (float sin, float cos) = MathF.SinCos(MathF.Min(angle, MathF.PI / 2f));
        Double3 center = at + (Double3)(forward * (reach * cos));
        debug.Circle(center, right, up, reach * sin, color, 48);
        if (edges)
        {
            foreach (Vector3 side in (ReadOnlySpan<Vector3>)[right, -right, up, -up])
            {
                debug.Line(at, center + (Double3)(side * (reach * sin)), color);
            }
        }
    }
}
