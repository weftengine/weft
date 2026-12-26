using System.Collections.Generic;
using Weft.Reflection;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Ecs;

// Inside a query or a system Flecs holds the changes back until it is done, and answers with how things were before them. The names and parents asked for since are remembered here, for what has to know them at once: whether a
// name is free, which entity has it, and whether a move makes a cycle.
public sealed unsafe partial class World
{
    private readonly Dictionary<Entity, List<Entity>> _heldParents = [];                    // every parent asked for, the last one last
    private readonly Dictionary<Entity, HashSet<Entity>> _heldChildren = [];                // the entities that a parent was asked for, by that parent
    private readonly Dictionary<Entity, string> _heldNames = [];                            // the last name asked for
    private readonly Dictionary<(Entity Parent, string Name), Entity> _heldByName = [];     // every name that was given, also one that was changed again
    private readonly HashSet<Entity> _heldDestroyed = [];
    private long _heldSince = -1;

    // Whether the changes are held back now. What was remembered of an earlier time is forgotten: a merge has done it.
    private bool HoldsChangesBack()
    {
        if (!Flecs.IsDeferred(Native))
        {
            ForgetHeldChanges();
            return false;
        }

        long merges = Flecs.GetWorldInfo(Native)->MergeCountTotal;
        if (merges != _heldSince)
        {
            ForgetHeldChanges();
            _heldSince = merges;
        }

        return true;
    }

    // Also called where the engine ends the holding back itself (after a query, before a task): Flecs does not count that as a merge.
    internal void ForgetHeldChanges()
    {
        _heldParents.Clear();
        _heldChildren.Clear();
        _heldNames.Clear();
        _heldByName.Clear();
        _heldDestroyed.Clear();
    }

    private void HoldParent(Entity entity, Entity parent)
    {
        if (HoldsChangesBack())
        {
            if (!_heldParents.TryGetValue(entity, out List<Entity>? parents))
            {
                _heldParents[entity] = parents = [];
            }

            parents.Add(parent);
            if (!_heldChildren.TryGetValue(parent, out HashSet<Entity>? children))
            {
                _heldChildren[parent] = children = [];
            }

            children.Add(entity);
        }
    }

    private void HoldName(Entity entity, Entity parent, string name)
    {
        if (HoldsChangesBack())
        {
            _heldNames[entity] = name;
            _heldByName[(parent, name)] = entity;
        }
    }

    // The parent the entity will have, once what is held back is done.
    private Entity ParentToBe(Entity entity) =>
        HoldsChangesBack() && _heldParents.TryGetValue(entity, out List<Entity>? parents) ? parents[^1] : GetParent(entity);

    private string? NameToBe(Entity entity) =>
        HoldsChangesBack() && _heldNames.TryGetValue(entity, out string? name) ? name : GetName(entity);

    // The entity that has the name under the parent, once what is held back is done.
    private Entity ChildToBe(Entity parent, string name)
    {
        if (HoldsChangesBack() && _heldByName.TryGetValue((parent, name), out Entity given) && WillBe(given))
        {
            return given;
        }

        Entity found = FindChildNamed(parent, name);
        return !found.IsNull && WillBe(found) ? found : default;

        bool WillBe(Entity child) => !_heldDestroyed.Contains(child) && NameToBe(child) == name && ParentToBe(child) == parent;
    }

    // Whether the entity is `parent` or above it, or is at some moment while Flecs does what is held back: it does all the changes of one entity at once, so an entity can already be under its new parent while another is still
    // under one it leaves. So every parent counts, the ones being left too.
    private bool IsOrWillBeAbove(Entity entity, Entity parent)
    {
        if (!HoldsChangesBack() || _heldParents.Count == 0)
        {
            for (Entity current = parent; !current.IsNull; current = GetParent(current))
            {
                if (current == entity)
                {
                    return true;
                }
            }

            return false;
        }

        var seen = new HashSet<Entity>();
        var open = new Stack<Entity>();
        open.Push(parent);
        while (open.TryPop(out Entity current))
        {
            if (current == entity)
            {
                return true;
            }

            if (current.IsNull || !seen.Add(current))
            {
                continue;
            }

            open.Push(GetParent(current));
            foreach (Entity held in _heldParents.GetValueOrDefault(current) ?? [])
            {
                open.Push(held);
            }
        }

        return false;
    }
}
