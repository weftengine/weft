using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;

namespace Weft.Editor.Editing;

/// <summary>
/// The skeleton of a character as the viewport shows it: a line from each joint to the one it hangs from, a small cross for each socket, and one joint or socket marked with its axes. It is drawn for the character that a selected
/// entity is attached to, and for the one that something is dragged over (<see cref="JointDrop"/>).
/// </summary>
public static class SkeletonGizmos
{
    /// <summary>The colour of the bones.</summary>
    public static uint BoneColor { get; } = DebugColor.Rgba(170, 200, 255, 190);

    /// <summary>The colour of the sockets.</summary>
    public static uint SocketColor { get; } = DebugColor.Orange;

    /// <summary>The colour of the joint that is meant.</summary>
    public static uint MarkColor { get; } = DebugColor.Yellow;

    /// <summary>
    /// Where the joints and the sockets of the model on <paramref name="character"/> are in the world, in the order of <see cref="ModelLibrary.JointsOf"/>: at rest, or with <paramref name="animation"/> (that of the world of the
    /// entity) in the pose they are in. Empty for an entity without a model, or a model without joints.
    /// </summary>
    public static Trs[] PlacesOf(World world, ModelLibrary models, AnimationSystem? animation, Entity character)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        if (!world.IsAlive(character) || !world.TryGet(character, out ModelRenderer renderer))
        {
            return [];
        }

        IReadOnlyList<ModelJoint> joints = models.JointsOf(renderer.Model);
        var places = new Trs[joints.Count];
        Trs model = world.ComputeWorldTransform(character);
        for (int i = 0; i < places.Length; i++)
        {
            places[i] = animation is not null && animation.TryGetJoint(character, joints[i].Name, out Trs posed) ? posed : joints[i].Rest.InWorldOf(model);
        }

        return places;
    }

    /// <summary>Draws the skeleton of <paramref name="character"/>, with the joint or the socket <paramref name="marked"/> (an index in <see cref="ModelLibrary.JointsOf"/>, -1 for none) marked. The number of joints and sockets drawn.</summary>
    public static int Draw(DebugDraw debug, World world, ModelLibrary models, AnimationSystem? animation, Entity character, int marked)
    {
        ArgumentNullException.ThrowIfNull(debug);
        Trs[] places = PlacesOf(world, models, animation, character);
        if (places.Length == 0)
        {
            return 0;
        }

        IReadOnlyList<ModelJoint> joints = models.JointsOf(world.Get<ModelRenderer>(character).Model);
        float size = SizeOf(places);
        for (int i = 0; i < places.Length; i++)
        {
            if (joints[i].Parent >= 0)
            {
                debug.Line(places[joints[i].Parent].Position, places[i].Position, joints[i].IsSocket ? SocketColor : BoneColor);
            }

            if (joints[i].IsSocket && i != marked)
            {
                Cross(debug, places[i], size * 0.5f, SocketColor);
            }
        }

        if (marked >= 0 && marked < places.Length)
        {
            debug.Sphere(places[marked].Position, size * 0.6f, MarkColor, 12);
            debug.Axes(places[marked].Position, places[marked].Rotation, size * 2f);
        }

        return places.Length;
    }

    /// <summary>Draws the skeleton that <paramref name="entity"/> is attached to, with its joint marked. False when it has no <see cref="Attachment"/>, or its parent no joints.</summary>
    public static bool DrawAttached(DebugDraw debug, World world, ModelLibrary models, AnimationSystem? animation, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        if (!world.IsAlive(entity) || !world.TryGet(entity, out Attachment attachment) || world.GetParent(entity) is not { IsNull: false } parent || !world.TryGet(parent, out ModelRenderer renderer))
        {
            return false;
        }

        return Draw(debug, world, models, animation, parent, IndexOf(models.JointsOf(renderer.Model), models.Joints.NameOf(attachment.Joint))) > 0;
    }

    /// <summary>The place in the list of what <paramref name="name"/> names, a socket before a joint; -1 for none.</summary>
    internal static int IndexOf(IReadOnlyList<ModelJoint> joints, string? name)
    {
        int found = -1;
        for (int i = 0; i < joints.Count; i++)
        {
            if (joints[i].Name == name && (found < 0 || (joints[i].IsSocket && !joints[found].IsSocket)))
            {
                found = i;
            }
        }

        return found;
    }

    // The marks are a part of the character: a mouse and a giant have marks that fit them.
    private static float SizeOf(Trs[] places)
    {
        Vector3 min = Vector3.Zero;
        Vector3 max = Vector3.Zero;
        foreach (Trs place in places)
        {
            var from = (Vector3)(place.Position - places[0].Position);
            min = Vector3.Min(min, from);
            max = Vector3.Max(max, from);
        }

        float extent = Vector3.Distance(min, max);
        return extent > 0f ? extent * 0.03f : 0.05f;
    }

    private static void Cross(DebugDraw debug, in Trs place, float size, uint color)
    {
        foreach (Vector3 axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
        {
            Vector3 half = Vector3.Transform(axis * size, place.Rotation);
            debug.Line(place.Position - half, place.Position + half, color);
        }
    }
}
