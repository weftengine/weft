using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;

namespace Weft.Editor.Editing;

/// <summary>
/// The skeleton of a character as the viewport shows it: a line from each joint to the one it hangs from, a small cross for each socket, and one joint or socket marked with its axes. It is drawn for the character that a selected
/// entity is attached to or is a goal for, and for the one that something is dragged over (<see cref="JointDrop"/>).
/// </summary>
public static class SkeletonGizmos
{
    /// <summary>The colour of the bones.</summary>
    public static uint BoneColor { get; } = DebugColor.Rgba(170, 200, 255, 190);

    /// <summary>The colour of the sockets.</summary>
    public static uint SocketColor { get; } = DebugColor.Orange;

    /// <summary>The colour of the joint that is meant.</summary>
    public static uint MarkColor { get; } = DebugColor.Yellow;

    /// <summary>The colour of what a joint reaches for (<see cref="IkGoal"/>) or looks at (<see cref="LookAt"/>).</summary>
    public static uint GoalColor { get; } = DebugColor.Green;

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

    /// <summary>
    /// The character that a goal (<see cref="IkGoal"/>) on <paramref name="entity"/> is for: the first above it whose model has the joint or the socket <paramref name="joint"/>, and the first with joints when none has it, or none is
    /// named yet. Null when there is none.
    /// </summary>
    public static Entity ReachedBy(World world, ModelLibrary models, Entity entity, string? joint)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        Entity first = default;
        for (Entity above = world.IsAlive(entity) ? world.GetParent(entity) : default; !above.IsNull; above = world.GetParent(above))
        {
            if (!world.TryGet(above, out ModelRenderer renderer) || models.JointsOf(renderer.Model) is not { Count: > 0 } joints)
            {
                continue;
            }

            if (IndexOf(joints, joint) >= 0)
            {
                return above;
            }

            first = first.IsNull ? above : first;
        }

        return first;
    }

    /// <summary>
    /// Draws what the goal on <paramref name="entity"/> is for: the skeleton of its character with the joint marked, a line from the joint to the place it reaches for, and one to where its elbow or its knee points. False when it has
    /// no <see cref="IkGoal"/>, or no character with joints is above it.
    /// </summary>
    public static bool DrawGoal(DebugDraw debug, World world, ModelLibrary models, AnimationSystem? animation, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        if (!world.IsAlive(entity) || !world.TryGet(entity, out IkGoal goal))
        {
            return false;
        }

        string? name = models.Joints.NameOf(goal.Joint);
        Entity character = ReachedBy(world, models, entity, name);
        if (character.IsNull)
        {
            return false;
        }

        int marked = IndexOf(models.JointsOf(world.Get<ModelRenderer>(character).Model), name);
        Trs[] places = PlacesOf(world, models, animation, character);
        _ = Draw(debug, world, models, animation, character, marked);
        if (marked < 0)
        {
            return true;
        }

        Trs at = world.ComputeWorldTransform(!goal.Target.IsNull && world.IsAlive(goal.Target) ? goal.Target : entity);
        float size = SizeOf(places);
        debug.Line(places[marked].Position, at.Position, GoalColor);
        Cross(debug, at, size, GoalColor);
        if (!goal.Pole.IsNull && world.IsAlive(goal.Pole))
        {
            Trs pole = world.ComputeWorldTransform(goal.Pole);
            debug.Line(places[marked].Position, pole.Position, BoneColor);
            Cross(debug, pole, size, BoneColor);
        }

        return true;
    }

    /// <summary>
    /// Draws what <paramref name="entity"/> looks at: a line from the joint that looks to the target, and a mark on both. False when it has no <see cref="LookAt"/> with a target, or its model has no such joint.
    /// </summary>
    public static bool DrawLook(DebugDraw debug, World world, ModelLibrary models, AnimationSystem? animation, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(debug);
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        if (!world.IsAlive(entity) || !world.TryGet(entity, out LookAt look) || look.Target.IsNull || !world.IsAlive(look.Target) || !world.TryGet(entity, out ModelRenderer renderer))
        {
            return false;
        }

        string? name = look.Joint != 0 ? models.Joints.NameOf(look.Joint) : HeadOf(models, renderer.Model);
        int marked = IndexOf(models.JointsOf(renderer.Model), name);
        if (marked < 0)
        {
            return false;
        }

        Trs[] places = PlacesOf(world, models, animation, entity);
        Trs at = world.ComputeWorldTransform(look.Target);
        if (world.TryGet(look.Target, out ModelRenderer person) && IndexOf(models.JointsOf(person.Model), HeadOf(models, person.Model)) is >= 0 and var head)
        {
            at = PlacesOf(world, models, animation, look.Target)[head];
        }

        float size = SizeOf(places);
        debug.Sphere(places[marked].Position, size * 0.6f, MarkColor, 12);
        debug.Line(places[marked].Position, at.Position, GoalColor);
        Cross(debug, at, size, GoalColor);
        return true;
    }

    // The name of the head of a person; null for anything else.
    private static string? HeadOf(ModelLibrary models, uint model) =>
        models.HumanoidOf(model) is { IsHumanoid: true } person && person[HumanoidRole.Head] is >= 0 and var head && models.AnimationDataOf(model) is { Skins: [{ } skin, ..] } ? skin.Joints[head].Name : null;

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
