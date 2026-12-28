using System;
using System.Collections.Generic;
using Weft.Interop;
using Weft.Reflection;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Ecs;

// Behaviours: a script module attached to entities (docs/manual/scripting/behaviours.md). To the ECS a behaviour is a component like any other, so scenes, prefab overrides, copies and the undo history carry
// it without knowing what it is: one component per module, named after the file, whose fields are the module's properties and an `enabled` flag, and which says what module it belongs to (ComponentInfo.Module).
// What changes with a module (a property added, one removed, a type changed) is a new layout, which Flecs cannot give an existing component: UpdateBehaviourComponent makes the new component, moves what the
// entities have into it and deletes the old one.
public sealed unsafe partial class World
{
    private int _replaced;

    // The default values of each behaviour component, by its name (see UpdateBehaviourComponent).
    private readonly Dictionary<string, byte[]> _behaviourDefaults = new(StringComparer.Ordinal);

    /// <summary>Raised when a behaviour component (<see cref="ComponentInfo.IsBehaviour"/>) is registered in this world: defined by a script, by a scene that uses it, or by the editor.</summary>
    public event Action<Entity, ComponentInfo>? BehaviourComponentDefined;

    /// <summary>Raised by <see cref="UpdateBehaviourComponent"/> before it moves the entities of an old component to a new one: what watches the old one (observers) lets go of it. Arguments: the old component, the old and the new info.</summary>
    public event Action<Entity, ComponentInfo>? BehaviourComponentReplacing;

    /// <summary>Raised when <see cref="UpdateBehaviourComponent"/> has made a new component for a module and moved everything of the old one to it. Arguments: the old component, the new one.</summary>
    public event Action<Entity, Entity>? BehaviourComponentReplaced;

    /// <summary>The bytes a new behaviour of the component <paramref name="info"/> starts as: what its module declares. Null for a component that is no behaviour, or whose module has not been read (<see cref="UpdateBehaviourComponent"/>).</summary>
    public byte[]? BehaviourDefaults(ComponentInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return info.IsBehaviour && _behaviourDefaults.TryGetValue(info.Name, out byte[]? defaults) && defaults.Length == info.Size ? (byte[])defaults.Clone() : null;
    }

    /// <summary>
    /// Makes the behaviour component of a module match what the module says now. A component of that name that does not exist is defined. One with the same fields (names and kinds) only takes the
    /// new hints for an inspector and the module's reference. One with other fields is replaced: a new component is made, every entity that had the old one gets the new one with the values of the fields
    /// they have in common and <paramref name="defaults"/> for the others, and the old one is deleted (<see cref="BehaviourComponentReplacing"/> and <see cref="BehaviourComponentReplaced"/> tell what watches it).
    /// </summary>
    /// <param name="name">The component's name.</param>
    /// <param name="fields">The fields and their kinds, as <see cref="DefineComponent"/> takes them.</param>
    /// <param name="meta">Inspector hints per field name, or null.</param>
    /// <param name="assetTypes">The asset type of each <see cref="FieldKind.AssetRef"/> field, or null.</param>
    /// <param name="module">The module's reference (<see cref="ComponentInfo.Module"/>).</param>
    /// <param name="defaults">The memory of a component with the module's default values, in the new layout (as long as its size); null for zeros.</param>
    /// <returns>The component.</returns>
    public Entity UpdateBehaviourComponent(string name, IReadOnlyList<(string Name, FieldKind Kind)> fields, IReadOnlyDictionary<string, InspectorMeta>? meta, IReadOnlyDictionary<string, string>? assetTypes, string module, ReadOnlySpan<byte> defaults)
    {
        ComponentInfo wanted = LayOut(name, fields, meta, assetTypes, module);
        _behaviourDefaults[name] = defaults.ToArray();
        if (!_componentsByName.TryGetValue(name, out Entity existing))
        {
            return RegisterComponent(wanted);
        }

        ComponentInfo known = _infoById[existing];
        if (SameLayout(known, wanted))
        {
            _infoById[existing] = wanted;   // the same memory: only what an inspector shows, and where the module is, can differ
            return existing;
        }

        BehaviourComponentReplacing?.Invoke(existing, known);

        // The entities that have it, with their values, before anything moves.
        var holders = new List<(Entity Entity, byte[] Data)>();
        int oldSize = known.Size;
        using (Query query = CreateQuery([new QueryTerm(existing)]))
        {
            query.ForEachTable((in TableView view) =>
            {
                byte* data = known.IsTag ? null : view.FieldPointer(0, oldSize);
                ReadOnlySpan<Entity> entities = view.Entities;
                for (int i = 0; i < entities.Length; i++)
                {
                    holders.Add((entities[i], known.IsTag ? [] : new ReadOnlySpan<byte>(data + ((long)i * oldSize), oldSize).ToArray()));
                }
            });
        }

        // The old component keeps living under another name until the entities have left it.
        _componentsByName.Remove(name);
        fixed (byte* text = Utf8.ToZeroTerminated($"{name}~{++_replaced}"))
        {
            Flecs.SetName(Native, existing.Id, text);
        }

        Entity replacement = RegisterComponent(wanted);
        foreach ((Entity holder, byte[] oldData) in holders)
        {
            if (!IsAlive(holder))
            {
                continue;
            }

            if (wanted.IsTag)
            {
                Add(holder, replacement);
            }
            else
            {
                byte[] data = new byte[wanted.Size];
                if (defaults.Length >= wanted.Size)
                {
                    defaults[..wanted.Size].CopyTo(data);
                }

                CopyFields(known, oldData, wanted, data);
                fixed (byte* bytes = data)
                {
                    SetPointer(holder, replacement, wanted.Size, bytes);
                }
            }

            Flecs.RemoveId(Native, holder.Id, existing.Id);
        }

        _infoById.Remove(existing);
        BehaviourComponentReplaced?.Invoke(existing, replacement);
        Flecs.Delete(Native, existing.Id);
        return replacement;
    }
}
