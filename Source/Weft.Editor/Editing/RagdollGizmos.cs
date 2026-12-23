using System;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>
/// What the viewport draws for a selected entity that has a <see cref="Ragdoll"/> and draws a model that was imported with one: a capsule (or box, or sphere) for each part, and at each joint to the parent the cone
/// its swing is limited to. It is drawn from the model's baked ragdoll at the entity's placement (the parts are where the bind pose of the skeleton has them), so that editing, where no physics world runs, shows
/// them as well as playing.
/// </summary>
public static class RagdollGizmos
{
    /// <summary>The colour of the parts.</summary>
    public static uint PartColor { get; } = DebugColor.Rgba(255, 140, 60);

    /// <summary>The colour of the swing cones of the joints.</summary>
    public static uint ConeColor { get; } = DebugColor.Rgba(255, 230, 90, 200);

    /// <summary>How long the cones are at most, in metres: the reach of a cone is kept short of the part's size so that they stay readable.</summary>
    public const float ConeSize = 0.12f;

    private const int Segments = 20;
    private const int Arc = 8;

    /// <summary>Whether <paramref name="entity"/> has a <see cref="Ragdoll"/> and a model that this draws.</summary>
    public static bool HasShape(World world, Entity entity) => world.Has<Ragdoll>(entity) && world.Has<ModelRenderer>(entity);

    /// <summary>
    /// Draws the ragdoll of the model on <paramref name="entity"/> (placed at <paramref name="placement"/>). The number of parts drawn, which is 0 when the entity has no <see cref="Ragdoll"/> or the model has no ragdoll.
    /// </summary>
    public static int Draw(DebugDraw debug, World world, ModelRagdollCache ragdolls, Entity entity, in Trs placement)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(ragdolls);
        if (!HasShape(world, entity))
        {
            return 0;
        }

        return ragdolls.TemplateOf(world.Get<ModelRenderer>(entity).Model) is { } template ? Draw(debug, template, in placement) : 0;
    }

    /// <summary>Draws the parts of <paramref name="template"/> placed at <paramref name="placement"/>; the number of parts.</summary>
    public static int Draw(DebugDraw debug, RagdollTemplate template, in Trs placement)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(template);
        Trs at = placement;
        float scale = (Math.Abs(at.Scale.X) + Math.Abs(at.Scale.Y) + Math.Abs(at.Scale.Z)) / 3f;
        foreach (RagdollPartTemplate part in template.Parts)
        {
            DrawPart(debug, in at, scale, part);
            if (part.Parent >= 0)
            {
                Vector3 z = Vector3.Cross(part.TwistAxis, part.PlaneAxis);
                float reach = Math.Min(ConeSize, Math.Max(part.Radius * 2, 0.05f)) * scale;
                JointGizmos.Cone(debug, at.TransformPoint(part.Anchor), WorldDirection(at, part.TwistAxis), WorldDirection(at, part.PlaneAxis), WorldDirection(at, z), part.SwingNormal * (180f / MathF.PI), part.SwingPlane * (180f / MathF.PI), reach, ConeColor);
            }
        }

        return template.Parts.Count;
    }

    private static Vector3 WorldDirection(in Trs placement, Vector3 direction) => Vector3.Transform(direction, placement.Rotation);

    private static void DrawPart(DebugDraw debug, in Trs placement, float scale, RagdollPartTemplate part)
    {
        Double3 centre = placement.TransformPoint(part.Position);
        Quaternion turn = Quaternion.Normalize(placement.Rotation * part.Rotation);
        float radius = part.Radius * scale;
        switch (part.Shape)
        {
            case RagdollPartShape.Sphere:
                debug.Sphere(centre, radius, PartColor, Segments);
                break;

            case RagdollPartShape.Box:
                debug.Box(centre, new Vector3(radius, part.Length * scale / 2, radius), turn, PartColor);
                break;

            default:
                Capsule(debug, centre, turn, radius, Math.Max(part.Length * scale / 2 - radius, 0));
                break;
        }
    }

    // A capsule along the Y axis of turn: a circle at each end of the straight part, four lines between them and two half circles over each cap.
    private static void Capsule(DebugDraw debug, Double3 centre, Quaternion turn, float radius, float straight)
    {
        Vector3 x = Vector3.Transform(Vector3.UnitX, turn);
        Vector3 y = Vector3.Transform(Vector3.UnitY, turn);
        Vector3 z = Vector3.Transform(Vector3.UnitZ, turn);
        Double3 top = centre + (y * straight);
        Double3 bottom = centre - (y * straight);
        debug.Circle(top, x, z, radius, PartColor, Segments);
        debug.Circle(bottom, x, z, radius, PartColor, Segments);
        foreach (Vector3 side in new[] { x, -x, z, -z })
        {
            debug.Line(top + (side * radius), bottom + (side * radius), PartColor);
        }

        foreach (Vector3 across in new[] { x, z })
        {
            HalfCircle(debug, top, across, y, radius, 0);
            HalfCircle(debug, bottom, across, y, radius, MathF.PI);
        }
    }

    private static void HalfCircle(DebugDraw debug, Double3 around, Vector3 a, Vector3 b, float radius, float from)
    {
        Double3 previous = around + (a * (MathF.Cos(from) * radius)) + (b * (MathF.Sin(from) * radius));
        for (int i = 1; i <= Arc; i++)
        {
            float angle = from + (i * MathF.PI / Arc);
            Double3 next = around + (a * (MathF.Cos(angle) * radius)) + (b * (MathF.Sin(angle) * radius));
            debug.Line(previous, next, PartColor);
            previous = next;
        }
    }
}
