using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Host.Editing;

/// <summary>
/// Puts the children of an entity (the top-level entities when it is none) in an order, and brings the order they had back on undo. With no order it only remembers the one the children have when it is
/// applied: placed before the commands that move entities out of a parent, it is what puts them back where they were on undo (taking an entity out of a parent forgets its place there).
/// </summary>
public sealed class ChildOrderCommand(WorldRef worldRef, Entity parent, IReadOnlyList<Entity>? order, string name) : IEditCommand
{
    private World world => worldRef.Current;

    private List<Entity> _before = [];

    public string Name => name;

    private List<Entity> Current() => parent.IsNull ? world.Roots() : world.Children(parent);

    public void Apply()
    {
        _before = Current();
        if (order is not null)
        {
            world.SetChildOrder(parent, Present(order));
        }
    }

    public void Undo() => world.SetChildOrder(parent, Present(_before));

    // The entities of the list that are still children of the parent: undo and redo may run after the branch was changed by other commands that were undone since.
    private List<Entity> Present(IReadOnlyList<Entity> wanted)
    {
        HashSet<Entity> now = [.. Current()];
        return [.. wanted.Where(now.Contains)];
    }

    public bool TryMerge(IEditCommand following) => false;
}

/// <summary>What a move of entities among siblings comes to: the entities that move (in the order they are listed in the hierarchy), where they go, and the order of the new parent's children afterwards.</summary>
public sealed record SiblingMove(IReadOnlyList<Entity> Moved, Entity Parent, IReadOnlyList<Entity> Order)
{
    /// <summary>The entities that change parents.</summary>
    public IEnumerable<Entity> Reparented(World world) => Moved.Where(entity => world.GetParent(entity) != Parent);
}

/// <summary>
/// The rules of placing entities among siblings (see <see cref="World.SetChildOrder"/>): where they may go, and what the new order is. An editor asks it for a plan before it shows a place as one
/// that takes the entities, and for the same plan when they are dropped.
/// </summary>
public static class SiblingMoves
{
    /// <summary>The reason a prefab instance's children cannot be put in any order, for a tooltip.</summary>
    public const string PrefabOrderRefusal = "The parts of a prefab keep the order its prefab gives them, before what was added to the instance.";

    /// <summary>
    /// Plans moving <paramref name="entities"/> (an entity under another of the list goes with it) under <paramref name="parent"/> (none: the top level), before its child <paramref name="before"/>
    /// (none: after the last). The moved entities keep the order they have in the hierarchy. Returns null when there is nothing to do or the move is refused; <paramref name="refusal"/> says why in the second case.
    /// </summary>
    public static SiblingMove? Plan(World world, IEnumerable<Entity> entities, Entity parent, Entity before, out string? refusal)
    {
        refusal = null;
        List<Entity> moved = [.. TopLevelOrder(world, entities)];
        if (moved.Count == 0)
        {
            return null;
        }

        foreach (Entity entity in moved)
        {
            if (world.GetParent(entity) != parent && !ReparentCommand.IsAllowed(world, entity, parent))
            {
                refusal = world.IsPrefabMember(entity)
                    ? "A part of a prefab instance cannot be moved out of it."
                    : "An entity cannot become a child of itself or of one of its descendants.";
                return null;
            }
        }

        List<Entity> siblings = parent.IsNull ? world.Roots() : world.Children(parent);
        HashSet<Entity> movedSet = [.. moved];
        if (!before.IsNull && (movedSet.Contains(before) || !siblings.Contains(before)))
        {
            return null;
        }

        siblings.RemoveAll(movedSet.Contains);
        int at = before.IsNull ? siblings.Count : siblings.IndexOf(before);
        List<Entity> order = [.. siblings];
        order.InsertRange(at, moved);

        bool reparents = moved.Any(entity => world.GetParent(entity) != parent);
        if (!reparents && order.SequenceEqual(parent.IsNull ? world.Roots() : world.Children(parent)))
        {
            return null;
        }

        if (!world.IsOrderAllowed(parent, order))
        {
            refusal = PrefabOrderRefusal;
            return null;
        }

        return new SiblingMove(moved, parent, order);
    }

    /// <summary>
    /// Plans moving the entities one place up (<paramref name="delta"/> -1) or down (1) among their siblings: each goes past the sibling next to it that is not moving, and the ones at the end stay.
    /// Returns the new order of each parent's children (by the parent; none for the top level), or none when nothing moves or the move is refused (<paramref name="refusal"/> says why).
    /// </summary>
    public static List<(Entity Parent, List<Entity> Order)> PlanStep(World world, IEnumerable<Entity> entities, int delta, out string? refusal)
    {
        refusal = null;
        var plans = new List<(Entity, List<Entity>)>();
        foreach (IGrouping<Entity, Entity> group in TopLevelOrder(world, entities).GroupBy(world.GetParent))
        {
            List<Entity> siblings = group.Key.IsNull ? world.Roots() : world.Children(group.Key);
            HashSet<Entity> selected = [.. group];
            List<Entity> order = [.. siblings];
            bool changed = false;
            for (int n = 0; n < order.Count; n++)
            {
                int i = delta < 0 ? n : order.Count - 1 - n;
                int next = i + delta;
                if (selected.Contains(order[i]) && next >= 0 && next < order.Count && !selected.Contains(order[next]))
                {
                    (order[i], order[next]) = (order[next], order[i]);
                    changed = true;
                }
            }

            if (!changed)
            {
                continue;
            }

            if (!world.IsOrderAllowed(group.Key, order))
            {
                refusal = PrefabOrderRefusal;
                return [];
            }

            plans.Add((group.Key, order));
        }

        return plans;
    }

    /// <summary>The alive entities of the list that have no ancestor in it, in the order the hierarchy lists them (top to bottom), each once.</summary>
    public static List<Entity> TopLevelOrder(World world, IEnumerable<Entity> entities)
    {
        HashSet<Entity> set = [.. entities.Where(world.IsAlive)];
        var top = new List<(Entity Entity, List<int> Path)>();
        foreach (Entity entity in set)
        {
            bool covered = false;
            for (Entity parent = world.GetParent(entity); !parent.IsNull; parent = world.GetParent(parent))
            {
                if (set.Contains(parent))
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
            {
                top.Add((entity, PathOf(world, entity)));
            }
        }

        top.Sort(static (a, b) => ComparePaths(a.Path, b.Path));
        return [.. top.Select(static t => t.Entity)];
    }

    // The place of an entity in the hierarchy: its index among its siblings, then its parent's, up to the top.
    private static List<int> PathOf(World world, Entity entity)
    {
        var path = new List<int>();
        for (Entity current = entity; !current.IsNull; current = world.GetParent(current))
        {
            path.Add(world.GetSiblingIndex(current));
        }

        path.Reverse();
        return path;
    }

    private static int ComparePaths(List<int> a, List<int> b)
    {
        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            if (a[i] != b[i])
            {
                return a[i].CompareTo(b[i]);
            }
        }

        return a.Count.CompareTo(b.Count);
    }
}
