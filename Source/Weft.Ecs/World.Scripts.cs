using System;
using System.Collections.Generic;
using Weft.Reflection;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Ecs;

// What scripts may do to entities. A script can pass any number as an entity, so on top of what World checks for everyone (the entity is alive, the id is one), the engine's own entities (components,
// systems, Flecs' built-in ones) are not a script's to change.
public sealed unsafe partial class World
{
    private readonly HashSet<Entity> _scriptSystems = [];

    /// <summary>Adds a component (zeroed), a tag (any entity) or a pair <c>{ relationship, target }</c> to the entity. An error when the entity is not alive. For a parent there is <c>set_parent</c>.</summary>
    [Method(Name = "add")]
    public void AddFromScript(Entity entity, Entity id)
    {
        RequireChangeable(entity, id);
        Add(entity, id);
    }

    /// <summary>Removes a component, a tag or a pair <c>{ relationship, target }</c> from the entity; nothing happens when it does not have it. An error when the entity is not alive.</summary>
    [Method(Name = "remove")]
    public void RemoveFromScript(Entity entity, Entity id)
    {
        RequireChangeable(entity, id);
        Remove(entity, id);
    }

    /// <summary>
    /// Deletes the entity with its components and its children; its id is never alive again. Nothing happens when it is not alive. A system that <c>world:system</c> made can be destroyed too, which ends it;
    /// the engine's own entities (components, the engine's systems) cannot.
    /// </summary>
    [Method(Name = "destroy")]
    public void DestroyFromScript(Entity entity)
    {
        if (IsAlive(entity) && !_scriptSystems.Remove(entity) && ChangeProblem(entity) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        Destroy(entity);
    }

    /// <summary>
    /// Names the entity. A name is unique among the children of one parent (and among the top-level entities): when a sibling has it, the entity gets the name and a free number ("name 2"), and
    /// <see cref="GetName"/> tells what it got. An empty name takes the name away. Nothing happens when the entity is not alive; the engine's own entities (components, the engine's systems) cannot be renamed.
    /// </summary>
    [Method(Name = "set_name")]
    public void SetNameFromScript(Entity entity, string name)
    {
        if (IsAlive(entity) && !_scriptSystems.Contains(entity) && ChangeProblem(entity) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        SetName(entity, name);
    }

    /// <summary>Says that a script made this system, so that scripts may destroy and rename it.</summary>
    public void MarkScriptSystem(Entity system) => _scriptSystems.Add(system);

    /// <summary>Why a script may not change the entity (it is not alive, or it is one of the engine's own: a component, a system, or something under one), or null when it may.</summary>
    public string? ChangeProblem(Entity entity)
    {
        if (!IsAlive(entity))
        {
            return $"entity {entity} is not alive";
        }

        for (Entity current = entity; !current.IsNull; current = GetParent(current))
        {
            if (IsBuiltIn(current.Id) || IsEngineEntity(current))
            {
                return $"entity {entity} is one of the engine's own";
            }
        }

        return null;
    }

    private static bool IsBuiltIn(ulong id) => (uint)id < Flecs.FirstUserEntityId;

    private void RequireChangeable(Entity entity, Entity id)
    {
        if (ChangeProblem(entity) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        RequireId(id);
        if (IsPair(id) ? IsBuiltIn(PairFirst(id)) || IsBuiltIn(PairSecond(id)) : IsBuiltIn(id.Id))
        {
            throw new InvalidOperationException($"{id} is one of the engine's own ids: a script cannot add or remove it (set_parent and set_name are the way to change a parent or a name)");
        }
    }

    private static bool IsPair(Entity id) => id.Id >> 63 != 0;

    private static ulong PairFirst(Entity id) => (id.Id >> 32) & 0x0FFF_FFFF;

    private static ulong PairSecond(Entity id) => (uint)id.Id;

    // An id an entity can have: a live entity (a component or a tag), or a pair of them. A pair holds no generations, so its halves are asked for by number.
    private void RequireId(Entity id, bool wildcards = false)
    {
        bool valid = IsPair(id) ? IsHalf(PairFirst(id)) && IsHalf(PairSecond(id)) : IsAlive(id) && (wildcards || !IsWildcard(id.Id));
        if (!valid)
        {
            throw new InvalidOperationException($"{id} is not a component, a tag or a pair of this world");
        }

        bool IsHalf(ulong half) => Flecs.GetAlive(Native, half) != 0 && (wildcards || !IsWildcard(half));
    }

    private static bool IsWildcard(ulong id) => id == Flecs.Wildcard || id == Flecs.Any;
}
