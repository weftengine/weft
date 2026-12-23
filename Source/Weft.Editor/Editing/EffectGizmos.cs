using System;
using System.Numerics;
using Weft.Content.Effects;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>
/// Draws the spawn shapes of the emitters of a selected <see cref="ParticleEmitter"/> as wireframes (debug lines): a point's three short axes, a sphere's circles, a hemisphere's, a box, a cone's base and the circle its
/// spread makes, a circle. Each is drawn at the entity's placement with its scale, the way the particle simulation places a new particle (the shape is in the emitter's own axes with Y up, scaled and then turned by the
/// entity), whatever the emitter's space: a world-space emitter spawns in the same place and leaves its particles behind. A shape that spans only part of a turn (<see cref="EmitterDesc.ShapeArc"/>) is drawn as that arc, with the
/// edges that close it.
/// </summary>
public static class EffectGizmos
{
    /// <summary>How many segments a full circle has.</summary>
    public const int CircleSegments = 24;

    /// <summary>How long, in metres, the lines that show a cone's spread are.</summary>
    public const float ConeLength = 1f;

    /// <summary>The length of each axis of a point shape, in metres.</summary>
    public const float PointSize = 0.15f;

    /// <summary>
    /// Outlines the spawn shape of every emitter of the effect of <paramref name="entity"/> (when it has a <see cref="ParticleEmitter"/> whose effect loads) at <paramref name="placement"/> in <paramref name="color"/>.
    /// Returns how many shapes were drawn.
    /// </summary>
    public static int DrawShapes(DebugDraw debug, World world, EffectLibrary effects, Entity entity, in Trs placement, uint color)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(effects);
        if (!world.TryGet(entity, out ParticleEmitter emitter) || emitter.Effect == 0 || effects.Find(emitter.Effect) is not { } effect)
        {
            return 0;
        }

        foreach (EmitterDesc desc in effect.Emitters)
        {
            DrawShape(debug, desc, placement, color);
        }

        return effect.Emitters.Count;
    }

    /// <summary>Outlines the spawn shape of one emitter at <paramref name="placement"/>.</summary>
    public static void DrawShape(DebugDraw debug, EmitterDesc emitter, in Trs placement, uint color)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(emitter);
        float radius = emitter.ShapeRadius;
        float arc = Math.Clamp(emitter.ShapeArc, 0f, MathF.Tau);
        switch (emitter.ShapeKind)
        {
            case EmitterShapeKind.Point:
                Line(debug, placement, new Vector3(-PointSize, 0, 0), new Vector3(PointSize, 0, 0), color);
                Line(debug, placement, new Vector3(0, -PointSize, 0), new Vector3(0, PointSize, 0), color);
                Line(debug, placement, new Vector3(0, 0, -PointSize), new Vector3(0, 0, PointSize), color);
                break;
            case EmitterShapeKind.Sphere:
                Ball(debug, placement, radius, arc, MathF.PI, color);
                break;
            case EmitterShapeKind.Hemisphere:
                Ball(debug, placement, radius, arc, MathF.PI * 0.5f, color);
                break;
            case EmitterShapeKind.Box:
                Box(debug, placement, emitter.ShapeSize, color);
                break;
            case EmitterShapeKind.Cone:
                Cone(debug, placement, radius, emitter.ShapeAngle, arc, color);
                break;
            default:
                Disc(debug, placement, radius, arc, color);
                break;
        }
    }

    private static bool Full(float arc) => arc >= MathF.Tau - 1e-3f;

    private static void Line(DebugDraw debug, in Trs placement, Vector3 from, Vector3 to, uint color) =>
        debug.Line(placement.TransformPoint(from), placement.TransformPoint(to), color);

    // A horizontal arc of a circle of the radius at the height, from azimuth 0 to arc (a full turn when arc is one).
    private static void Ring(DebugDraw debug, in Trs placement, float radius, float height, float arc, uint color)
    {
        int segments = Math.Max(3, (int)MathF.Ceiling(CircleSegments * arc / MathF.Tau));
        Vector3 previous = new(radius, height, 0f);
        for (int i = 1; i <= segments; i++)
        {
            float azimuth = arc * i / segments;
            var next = new Vector3(radius * MathF.Cos(azimuth), height, radius * MathF.Sin(azimuth));
            Line(debug, placement, previous, next, color);
            previous = next;
        }
    }

    // A meridian: from the top (polar angle 0) down to <polarEnd> along the azimuth, the unit sphere scaled by the radius.
    private static void Meridian(DebugDraw debug, in Trs placement, float radius, float azimuth, float polarEnd, uint color)
    {
        int segments = Math.Max(3, (int)MathF.Ceiling(CircleSegments * 0.5f * polarEnd / MathF.PI));
        Vector3 At(float polar) => new(radius * MathF.Sin(polar) * MathF.Cos(azimuth), radius * MathF.Cos(polar), radius * MathF.Sin(polar) * MathF.Sin(azimuth));
        Vector3 previous = At(0f);
        for (int i = 1; i <= segments; i++)
        {
            Vector3 next = At(polarEnd * i / segments);
            Line(debug, placement, previous, next, color);
            previous = next;
        }
    }

    // A sphere (polarEnd π) or a hemisphere (π/2): the equator's arc, and the meridians. A whole turn has two meridian circles at right angles; a part has the meridians at its two ends and the edges that close it.
    private static void Ball(DebugDraw debug, in Trs placement, float radius, float arc, float polarEnd, uint color)
    {
        Ring(debug, placement, radius, 0f, arc, color);
        if (Full(arc))
        {
            foreach (float azimuth in new[] { 0f, MathF.PI * 0.5f, MathF.PI, MathF.PI * 1.5f })
            {
                Meridian(debug, placement, radius, azimuth, polarEnd, color);
            }
        }
        else
        {
            Meridian(debug, placement, radius, 0f, polarEnd, color);
            Meridian(debug, placement, radius, arc, polarEnd, color);
            Line(debug, placement, Vector3.Zero, new Vector3(radius, 0f, 0f), color);
            Line(debug, placement, Vector3.Zero, new Vector3(radius * MathF.Cos(arc), 0f, radius * MathF.Sin(arc)), color);
        }
    }

    private static void Box(DebugDraw debug, in Trs placement, Vector3 size, uint color)
    {
        Vector3 half = size * 0.5f;
        Span<Vector3> corner = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            corner[i] = new Vector3((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z);
        }

        for (int i = 0; i < 8; i++)
        {
            for (int bit = 1; bit < 8; bit <<= 1)
            {
                if ((i & bit) == 0)
                {
                    Line(debug, placement, corner[i], corner[i | bit], color);
                }
            }
        }
    }

    // The base circle, the circle the spread reaches a metre up, and the lines between them (four around a whole turn, three over a part, which has its edges too).
    private static void Cone(DebugDraw debug, in Trs placement, float radius, float angle, float arc, uint color)
    {
        Ring(debug, placement, radius, 0f, arc, color);
        float sin = MathF.Sin(angle);
        float cos = MathF.Cos(angle);
        float topRadius = radius + (ConeLength * sin);
        float topHeight = ConeLength * cos;
        Ring(debug, placement, topRadius, topHeight, arc, color);
        bool full = Full(arc);
        int lines = full ? 4 : 3;
        for (int i = 0; i < lines; i++)
        {
            float azimuth = full ? arc * i / 4f : arc * i / 2f;
            Vector3 from = new(radius * MathF.Cos(azimuth), 0f, radius * MathF.Sin(azimuth));
            Vector3 to = new(topRadius * MathF.Cos(azimuth), topHeight, topRadius * MathF.Sin(azimuth));
            Line(debug, placement, from, to, color);
        }

        if (!full)
        {
            Line(debug, placement, Vector3.Zero, new Vector3(radius, 0f, 0f), color);
            Line(debug, placement, Vector3.Zero, new Vector3(radius * MathF.Cos(arc), 0f, radius * MathF.Sin(arc)), color);
        }
    }

    // A circle in the horizontal plane with a tick going outward at four places (its direction), and its edges when it is a part.
    private static void Disc(DebugDraw debug, in Trs placement, float radius, float arc, uint color)
    {
        Ring(debug, placement, radius, 0f, arc, color);
        bool full = Full(arc);
        int ticks = full ? 4 : 3;
        float tick = Math.Max(0.1f, radius * 0.4f);
        for (int i = 0; i < ticks; i++)
        {
            float azimuth = full ? arc * i / 4f : arc * i / 2f;
            var direction = new Vector3(MathF.Cos(azimuth), 0f, MathF.Sin(azimuth));
            Line(debug, placement, direction * radius, direction * (radius + tick), color);
        }

        if (!full)
        {
            Line(debug, placement, Vector3.Zero, new Vector3(radius, 0f, 0f), color);
            Line(debug, placement, Vector3.Zero, new Vector3(radius * MathF.Cos(arc), 0f, radius * MathF.Sin(arc)), color);
        }
    }
}
