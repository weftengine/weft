using System;
using System.Collections.Generic;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>
/// Which entities of one edited world are hidden or locked in the Viewport. This is editor state only: nothing is written to the scene, nothing enters the undo history, and the game never sees it.
/// Entities are kept by id, so undo and redo bring back the mark with the same id, and Play and Stop keep it for the editing world.
/// </summary>
public sealed class ViewportMarks
{
    private readonly Func<World> _world;
    private readonly HashSet<Entity> _hidden = [];
    private readonly HashSet<Entity> _locked = [];

    /// <summary>Makes an empty set of marks for the world returned by <paramref name="world"/>.</summary>
    public ViewportMarks(Func<World> world)
    {
        ArgumentNullException.ThrowIfNull(world);
        _world = world;
        VisibleFilter = IsVisible;
        PickableFilter = IsPickable;
    }

    /// <summary>A cached predicate that returns true when an entity (and every parent above it) is not hidden.</summary>
    public Func<Entity, bool> VisibleFilter { get; }

    /// <summary>A cached predicate that returns true when an entity (and every parent above it) is neither hidden nor locked.</summary>
    public Func<Entity, bool> PickableFilter { get; }

    /// <summary>True when at least one entity is marked hidden.</summary>
    public bool HasHidden => _hidden.Count > 0;

    /// <summary>True when at least one entity is marked locked.</summary>
    public bool HasLocked => _locked.Count > 0;

    /// <summary>True when at least one entity is hidden or locked.</summary>
    public bool Any => _hidden.Count > 0 || _locked.Count > 0;

    /// <summary>How many entities are marked hidden themselves (whether currently alive or not).</summary>
    public int HiddenCount => _hidden.Count;

    /// <summary>How many entities are marked locked themselves (whether currently alive or not).</summary>
    public int LockedCount => _locked.Count;

    /// <summary>True when <paramref name="entity"/> itself is marked hidden.</summary>
    public bool IsHiddenSelf(Entity entity) => !entity.IsNull && _hidden.Contains(entity);

    /// <summary>True when an ancestor of <paramref name="entity"/> is marked hidden (not counting the entity itself).</summary>
    public bool IsHiddenByParent(Entity entity) => HasMarkedAncestor(_hidden, entity);

    /// <summary>True when <paramref name="entity"/> or any ancestor above it is marked hidden.</summary>
    public bool IsHidden(Entity entity) => IsMarkedOrAncestor(_hidden, entity);

    /// <summary>True when <paramref name="entity"/> and every ancestor above it are visible in the Viewport.</summary>
    public bool IsVisible(Entity entity) => !IsHidden(entity);

    /// <summary>True when <paramref name="entity"/> itself is marked locked against clicks in the Viewport.</summary>
    public bool IsLockedSelf(Entity entity) => !entity.IsNull && _locked.Contains(entity);

    /// <summary>True when an ancestor of <paramref name="entity"/> is marked locked (not counting the entity itself).</summary>
    public bool IsLockedByParent(Entity entity) => HasMarkedAncestor(_locked, entity);

    /// <summary>True when <paramref name="entity"/> or any ancestor above it is marked locked against clicks in the Viewport.</summary>
    public bool IsLocked(Entity entity) => IsMarkedOrAncestor(_locked, entity);

    /// <summary>True when <paramref name="entity"/> can be picked, box-selected or dropped on in the Viewport (neither hidden nor locked, itself or by a parent).</summary>
    public bool IsPickable(Entity entity) => !IsHidden(entity) && !IsLocked(entity);

    /// <summary>True when <paramref name="entities"/> is non-empty and every entity in it is marked hidden itself.</summary>
    public bool AllHiddenSelf(IReadOnlyCollection<Entity> entities) => AllMarked(_hidden, entities);

    /// <summary>True when <paramref name="entities"/> is non-empty and every entity in it is marked locked itself.</summary>
    public bool AllLockedSelf(IReadOnlyCollection<Entity> entities) => AllMarked(_locked, entities);

    /// <summary>Hides or shows <paramref name="entity"/> itself.</summary>
    public void SetHidden(Entity entity, bool hidden) => Set(_hidden, entity, hidden);

    /// <summary>Hides or shows each entity in <paramref name="entities"/> itself.</summary>
    public void SetHidden(IEnumerable<Entity> entities, bool hidden) => Set(_hidden, entities, hidden);

    /// <summary>Locks or unlocks <paramref name="entity"/> itself against clicks in the Viewport.</summary>
    public void SetLocked(Entity entity, bool locked) => Set(_locked, entity, locked);

    /// <summary>Locks or unlocks each entity in <paramref name="entities"/> itself against clicks in the Viewport.</summary>
    public void SetLocked(IEnumerable<Entity> entities, bool locked) => Set(_locked, entities, locked);

    /// <summary>Toggles hiding for <paramref name="entities"/>: shows them when all of them are hidden themselves, otherwise hides them all. Returns the new state (false when empty).</summary>
    public bool ToggleHidden(IReadOnlyCollection<Entity> entities) => Toggle(_hidden, entities);

    /// <summary>Toggles locking for <paramref name="entities"/>: unlocks them when all of them are locked themselves, otherwise locks them all. Returns the new state (false when empty).</summary>
    public bool ToggleLocked(IReadOnlyCollection<Entity> entities) => Toggle(_locked, entities);

    /// <summary>Shows and unlocks every entity.</summary>
    public void Clear()
    {
        _hidden.Clear();
        _locked.Clear();
    }

    private bool HasMarkedAncestor(HashSet<Entity> set, Entity entity)
    {
        if (set.Count == 0 || entity.IsNull)
        {
            return false;
        }

        World w = _world();
        for (Entity parent = w.GetParent(entity); !parent.IsNull; parent = w.GetParent(parent))
        {
            if (set.Contains(parent))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsMarkedOrAncestor(HashSet<Entity> set, Entity entity)
    {
        if (set.Count == 0 || entity.IsNull)
        {
            return false;
        }

        if (set.Contains(entity))
        {
            return true;
        }

        World w = _world();
        for (Entity parent = w.GetParent(entity); !parent.IsNull; parent = w.GetParent(parent))
        {
            if (set.Contains(parent))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AllMarked(HashSet<Entity> set, IReadOnlyCollection<Entity> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (entities.Count == 0)
        {
            return false;
        }

        bool any = false;
        foreach (Entity entity in entities)
        {
            if (entity.IsNull)
            {
                continue;
            }

            any = true;
            if (!set.Contains(entity))
            {
                return false;
            }
        }

        return any;
    }

    private static void Set(HashSet<Entity> set, Entity entity, bool marked)
    {
        if (entity.IsNull)
        {
            return;
        }

        if (marked)
        {
            _ = set.Add(entity);
        }
        else
        {
            _ = set.Remove(entity);
        }
    }

    private static void Set(HashSet<Entity> set, IEnumerable<Entity> entities, bool marked)
    {
        ArgumentNullException.ThrowIfNull(entities);
        foreach (Entity entity in entities)
        {
            Set(set, entity, marked);
        }
    }

    private static bool Toggle(HashSet<Entity> set, IReadOnlyCollection<Entity> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (entities.Count == 0)
        {
            return false;
        }

        bool mark = !AllMarked(set, entities);
        Set(set, entities, mark);
        return mark;
    }
}
