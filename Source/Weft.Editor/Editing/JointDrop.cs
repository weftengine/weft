using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;

namespace Weft.Editor.Editing;

/// <summary>What dropping entities (dragged from the Hierarchy) on a point of the viewport would do: the joint of the character under the pointer they would hang from, or why they cannot.</summary>
/// <param name="Character">The entity whose model has the joint; none when the pointer is over no character.</param>
/// <param name="Joint">The joint or the socket, as its place in <see cref="ModelLibrary.JointsOf"/>; -1 when the drop is refused.</param>
/// <param name="Hint">What the drop does (<c>sword &gt; RightHand of hero</c>), or why it cannot be done.</param>
/// <param name="Refused">The drop would change nothing.</param>
public readonly record struct JointDropPlan(Entity Character, int Joint, string Hint, bool Refused);

/// <summary>
/// Dropping entities on a character of the viewport: finds the joint or the socket nearest to the pointer, says what the drop would do (<see cref="Plan"/>) and does it as one undoable step
/// (<see cref="EditorProject.Attach"/>).
/// </summary>
public static class JointDrop
{
    // How far from the pointer a joint that is not over its character's mesh may be, as a share of its distance from the camera (about a degree and a half).
    private const float NearJoint = 0.025f;

    /// <summary>What a drop of <paramref name="carried"/> would do for the pointer's <paramref name="ray"/>.</summary>
    public static JointDropPlan Plan(EditorProject project, IReadOnlyList<Entity> carried, PickRay ray)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(carried);
        World world = project.World;
        ModelLibrary models = project.Session.Models;
        string what = carried.Count == 1 ? world.GetName(carried[0]) ?? "It" : $"{carried.Count} entities";

        // What is carried is most often in front of the hand it goes in: only the characters count.
        List<Entity> characters = [.. world.UserEntities().Where(e => (project.IsPlaying || project.Marks.IsPickable(e)) && world.TryGet(e, out ModelRenderer renderer) && models.JointsOf(renderer.Model).Count > 0 && !carried.Any(c => IsInside(world, e, c)))];
        Entity character = Picking.PickPart(world, ray, models.PartsOf, characters)?.Entity ?? default;
        int nearest = -1;
        float best = character.IsNull ? NearJoint : float.MaxValue;
        foreach (Entity candidate in character.IsNull ? characters : [character])
        {
            // A socket or a joint can be outside the mesh: over none, the character with a joint right under the pointer is meant.
            (int joint, float aside) = NearestTo(ray, SkeletonGizmos.PlacesOf(world, models, null, candidate), models.JointsOf(world.Get<ModelRenderer>(candidate).Model));
            if (joint >= 0 && aside <= best)
            {
                (character, nearest, best) = (candidate, joint, aside);
            }
        }

        if (nearest < 0)
        {
            return new JointDropPlan(default, -1, $"Drop {what} on a character to hang it from a joint.", true);
        }

        if (carried.FirstOrDefault(c => world.GetParent(c) != character && !ReparentCommand.IsAllowed(world, c, character)) is { IsNull: false } refused)
        {
            return new JointDropPlan(character, -1, $"{world.GetName(refused) ?? "It"} is a part of a prefab: open the prefab to move it.", true);
        }

        string name = models.JointsOf(world.Get<ModelRenderer>(character).Model)[nearest].Name;
        return new JointDropPlan(character, nearest, $"{what} > {name} of {world.GetName(character) ?? "the character"}", false);
    }

    // How far a joint is from the pointer on the screen: the distance from the ray, less for what is further away. A socket is there to be chosen: it wins over the joint it is on.
    private static (int Joint, float Aside) NearestTo(PickRay ray, Trs[] places, IReadOnlyList<ModelJoint> joints)
    {
        int nearest = -1;
        float best = float.MaxValue;
        for (int i = 0; i < places.Length; i++)
        {
            var from = (Vector3)(places[i].Position - ray.Origin);
            float along = Vector3.Dot(from, ray.Direction);
            float aside = along > 0f ? (from - (ray.Direction * along)).Length() / along : float.MaxValue;
            if (aside < best || (aside < float.MaxValue && aside <= best && joints[i].IsSocket))
            {
                (nearest, best) = (i, aside);
            }
        }

        return (nearest, best);
    }

    private static bool IsInside(World world, Entity entity, Entity above)
    {
        for (Entity up = entity; !up.IsNull; up = world.GetParent(up))
        {
            if (up == above)
            {
                return true;
            }
        }

        return false;
    }
}
