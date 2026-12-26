using System;
using System.Collections.Generic;
using Weft.Reflection;

namespace Weft.Ecs;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>
/// Where an entity stands among its siblings: the order it was made in, or the place it was moved to (<see cref="World.SetChildOrder"/>, <see cref="World.SetSiblingIndex"/>). Every entity that
/// <see cref="World.CreateEntity"/> makes has one, taken from a count that only goes up, so an entity made later is later (an entity's id says nothing about it: Flecs gives a deleted entity's number to
/// the next one made); moving an entity under another parent makes it the last there. The order is not something a scene file holds: a scene writes its entities in this order, and reading them back in the
/// order they are written, which makes them in that order, is what brings it back. The engine makes this component, and a scene never writes it.
/// </summary>
[Component(Local = true)]
public struct SiblingOrder
{
    /// <summary>The place among the siblings: lowest first. Not a position (0, 1, 2…): moving an entity only exchanges these numbers between siblings.</summary>
    [Property(ReadOnly = true)]
    public long Index;
}

// The order of an entity's children (or of the top-level entities): their SiblingOrder, and for an entity that has none (one that was not made by CreateEntity) the order of their ids, after the ones that have.
public sealed unsafe partial class World
{
    private long _nextOrder;

    // Gives the entity the next place in the count: it is the last of its siblings.
    private void StampOrder(Entity entity) => Set(entity, new SiblingOrder { Index = _nextOrder++ });

    // An order that came from elsewhere (a snapshot): the count goes past it, so that an entity made now is after it.
    private void NoteOrder(long index) => _nextOrder = Math.Max(_nextOrder, index + 1);

    // Sorts what Children and Roots found: by place, then by id.
    private void SortSiblings(List<Entity> siblings)
    {
        if (siblings.Count < 2)
        {
            return;
        }

        var keys = new (long Rank, ulong Id)[siblings.Count];
        for (int i = 0; i < keys.Length; i++)
        {
            Entity sibling = siblings[i];
            keys[i] = (TryGet(sibling, out SiblingOrder order) ? order.Index : long.MaxValue, sibling.Id);
        }

        Array.Sort(keys);
        for (int i = 0; i < keys.Length; i++)
        {
            siblings[i] = new Entity(keys[i].Id);
        }
    }

    private List<Entity> SiblingsOf(Entity parent) => parent.IsNull ? Roots() : Children(parent);

    /// <summary>
    /// Puts the children of <paramref name="parent"/> (the top-level entities when there is none) in this order: <paramref name="order"/> lists the ones to place first, and the other children
    /// follow in the order they had. An entity of the list that is not a child of the parent is an error. The order is the one <see cref="Children"/> and <see cref="Roots"/> list, a scene writes
    /// and a script that walks the children sees.
    /// </summary>
    public void SetChildOrder(Entity parent, IReadOnlyList<Entity> order)
    {
        ArgumentNullException.ThrowIfNull(order);
        List<Entity> current = SiblingsOf(parent);
        var children = new HashSet<Entity>(current);
        var listed = new HashSet<Entity>(order.Count);
        var full = new List<Entity>(current.Count);
        foreach (Entity entity in order)
        {
            if (!children.Contains(entity))
            {
                throw new ArgumentException($"Entity {entity.Id} is not a child of entity {parent.Id}.", nameof(order));
            }

            if (listed.Add(entity))
            {
                full.Add(entity);
            }
        }

        foreach (Entity entity in current)
        {
            if (!listed.Contains(entity))
            {
                full.Add(entity);
            }
        }

        // The places the siblings have are given out again in the new order (an entity without one takes the next in the count), so that nothing outside the siblings (a count that goes past them) changes.
        var places = new List<long>(full.Count);
        foreach (Entity entity in full)
        {
            if (!TryGet(entity, out SiblingOrder have))
            {
                StampOrder(entity);
                have = Get<SiblingOrder>(entity);
            }

            places.Add(have.Index);
        }

        places.Sort();
        for (int i = 0; i < full.Count; i++)
        {
            Set(full[i], new SiblingOrder { Index = places[i] });
        }
    }

    /// <summary>The place of the entity among its siblings, from 0, or -1 when it is not a user entity.</summary>
    [Method]
    public int GetSiblingIndex(Entity entity) => IsUserEntity(entity) ? SiblingsOf(GetParent(entity)).IndexOf(entity) : -1;

    /// <summary>Moves the entity to this place among its siblings (0 is the first; one past the last, or more, is the last), the others keeping their order. A script that walks the children sees it at once.</summary>
    [Method]
    public void SetSiblingIndex(Entity entity, int index)
    {
        if (!IsUserEntity(entity))
        {
            return;
        }

        Entity parent = GetParent(entity);
        List<Entity> siblings = SiblingsOf(parent);
        siblings.Remove(entity);
        siblings.Insert(Math.Clamp(index, 0, siblings.Count), entity);
        SetChildOrder(parent, siblings);
    }

    /// <summary>
    /// Whether this is an order an editor may give the children of <paramref name="parent"/> (every child of it, in the new order): the ones that belong to a prefab instance
    /// (<see cref="IsPrefabMember"/>) stay in the order their prefab gives them and before every other child. A prefab states its own order, and what an instance holds beyond it (what was added to it)
    /// follows it, in the order the scene writes: an order that moved a member would be lost when the scene is saved and read again, or the prefab reloads. Anything else may be put anywhere.
    /// </summary>
    public bool IsOrderAllowed(Entity parent, IReadOnlyList<Entity> order)
    {
        ArgumentNullException.ThrowIfNull(order);
        List<Entity> members = [];
        foreach (Entity child in SiblingsOf(parent))
        {
            if (IsPrefabMember(child))
            {
                members.Add(child);
            }
        }

        int next = 0;
        bool otherSeen = false;
        foreach (Entity entity in order)
        {
            if (!IsPrefabMember(entity))
            {
                otherSeen = true;
            }
            else if (otherSeen || next >= members.Count || members[next++] != entity)
            {
                return false;
            }
        }

        return next == members.Count;
    }
}
