using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Host.Editing;

/// <summary>
/// The world a command acts on, looked up each time it runs: an editor replaces its world (a play run, then back to editing) and the history has to follow it. A <see cref="World"/> converts to one
/// that is always that world.
/// </summary>
public sealed class WorldRef(Func<World> get)
{
    public World Current => get();

    public static implicit operator WorldRef(World world) => new(() => world);
}

// The edits an editor makes to a world, as commands. Each keeps what it needs to undo itself: component values before and after, or a snapshot of an entity and its branch (which brings it back under
// the same id, so the selection and the other commands in the history still point at it). The world may be another one by then (Play and Stop make new ones), or a script may have given its component other fields: a command
// keeps the ids of entities, which are the same there, but never the id of a component or the handle of an asset, which are not (see ComponentValue).

/// <summary>
/// Several commands that are one step. A composite made only of <see cref="SetComponentCommand"/>s (an inspector edit of several entities) merges with a following one that sets the same components
/// of the same entities, so the frames of one drag are one step; any other composite never merges. When a part fails, the ones already done are taken back: a step is done whole or not at all.
/// </summary>
public sealed class CompositeCommand(string name, IReadOnlyList<IEditCommand> commands) : IEditCommand
{
    public string Name => name;

    public void Apply()
    {
        int done = 0;
        try
        {
            for (; done < commands.Count; done++)
            {
                commands[done].Apply();
            }
        }
        catch
        {
            while (--done >= 0)
            {
                commands[done].Undo();
            }

            throw;
        }
    }

    public void Undo()
    {
        int next = commands.Count - 1;
        try
        {
            for (; next >= 0; next--)
            {
                commands[next].Undo();
            }
        }
        catch
        {
            while (++next < commands.Count)
            {
                commands[next].Apply();
            }

            throw;
        }
    }

    public bool TryMerge(IEditCommand following)
    {
        // All or nothing: every part of the following command has to find its own part here (the same entity and component, in whatever order) before any of them is merged.
        if (following is not CompositeCommand other || other.Parts.Count != commands.Count || commands.Count == 0)
        {
            return false;
        }

        var mine = new Dictionary<(Entity, string), SetComponentCommand>(commands.Count);
        foreach (IEditCommand command in commands)
        {
            if (command is not SetComponentCommand set || !mine.TryAdd((set.Entity, set.Component), set))
            {
                return false;
            }
        }

        var pairs = new List<(SetComponentCommand Mine, SetComponentCommand Theirs)>(commands.Count);
        var used = new HashSet<(Entity, string)>();
        foreach (IEditCommand command in other.Parts)
        {
            if (command is not SetComponentCommand theirs || !mine.TryGetValue((theirs.Entity, theirs.Component), out SetComponentCommand? own) || !used.Add((theirs.Entity, theirs.Component)))
            {
                return false;
            }

            pairs.Add((own, theirs));
        }

        foreach ((SetComponentCommand own, SetComponentCommand theirs) in pairs)
        {
            own.TryMerge(theirs);
        }

        return true;
    }

    /// <summary>The commands this step is made of.</summary>
    public IReadOnlyList<IEditCommand> Parts => commands;
}

/// <summary>Changes the value of a component on an entity (an inspector field). The changes of one gesture merge: the command keeps the first "before" and the last "after".</summary>
public sealed class SetComponentCommand(WorldRef worldRef, Entity entity, ComponentValue before, ComponentValue after, string name) : IEditCommand
{
    private ComponentValue _after = after;

    public string Name => name;

    /// <summary>The entity this command changes.</summary>
    public Entity Entity => entity;

    /// <summary>The name of the component this command changes.</summary>
    public string Component => before.Component;

    /// <summary>The command for what is there now becoming <paramref name="after"/>; null when nothing changed.</summary>
    public static SetComponentCommand? Create(WorldRef worldRef, Entity entity, Entity component, ReadOnlySpan<byte> after, string name)
    {
        World world = worldRef.Current;
        ComponentInfo info = world.GetComponentInfo(component) ?? throw new ArgumentException("not a registered component", nameof(component));
        byte[] before = Read(world, entity, component, info.Size);
        return before.AsSpan().SequenceEqual(after) ? null : new SetComponentCommand(worldRef, entity, world.CaptureValue(component, before), world.CaptureValue(component, after), name);
    }

    internal static unsafe byte[] Read(World world, Entity entity, Entity component, int size)
    {
        byte[] bytes = new byte[size];
        byte* data = world.GetPointer(entity, component);
        if (data is not null)
        {
            new ReadOnlySpan<byte>(data, size).CopyTo(bytes);
        }

        return bytes;
    }

    public void Apply() => worldRef.Current.SetValue(entity, _after);

    public void Undo() => worldRef.Current.SetValue(entity, before);

    public bool TryMerge(IEditCommand following)
    {
        if (following is SetComponentCommand other && other.Entity == entity && other.Component == Component)
        {
            _after = other._after;
            return true;
        }

        return false;
    }
}

/// <summary>Adds a component (zeroed, or with the given initial bytes; a tag has none).</summary>
public sealed class AddComponentCommand : IEditCommand
{
    private readonly WorldRef _worldRef;
    private readonly Entity _entity;
    private readonly ComponentValue _value;

    /// <summary>The command that gives <paramref name="entity"/> the component <paramref name="component"/> (its id in the world of now).</summary>
    public AddComponentCommand(WorldRef worldRef, Entity entity, Entity component, byte[]? initial = null)
    {
        ArgumentNullException.ThrowIfNull(worldRef);
        World world = worldRef.Current;
        _worldRef = worldRef;
        _entity = entity;
        _value = world.CaptureValue(component, initial ?? new byte[world.GetComponentInfo(component)?.Size ?? 0]);
    }

    public string Name => $"Add {_value.Component}";

    public void Apply() => _worldRef.Current.SetValue(_entity, _value);

    public void Undo() => RemoveComponentCommand.Remove(_worldRef.Current, _entity, _value.Component);

    public bool TryMerge(IEditCommand following) => false;
}

/// <summary>Removes a component, keeping its value for the undo.</summary>
public sealed class RemoveComponentCommand : IEditCommand
{
    private readonly WorldRef _worldRef;
    private readonly Entity _entity;
    private readonly string _component;
    private ComponentValue? _value;

    /// <summary>The command that takes the component <paramref name="component"/> (its id in the world of now) from <paramref name="entity"/>.</summary>
    public RemoveComponentCommand(WorldRef worldRef, Entity entity, Entity component)
    {
        ArgumentNullException.ThrowIfNull(worldRef);
        _worldRef = worldRef;
        _entity = entity;
        _component = worldRef.Current.GetComponentInfo(component)?.Name ?? throw new ArgumentException("not a registered component", nameof(component));
    }

    public string Name => $"Remove {_component}";

    public void Apply()
    {
        World world = _worldRef.Current;
        Entity id = world.FindComponent(_component);
        _value = !id.IsNull && world.Has(_entity, id) ? world.CaptureValue(id, SetComponentCommand.Read(world, _entity, id, world.GetComponentInfo(id)!.Size)) : null;
        Remove(world, _entity, _component);
    }

    public void Undo()
    {
        if (_value is { } value)
        {
            _worldRef.Current.SetValue(_entity, value);
        }
    }

    // A world that has not registered the component has no entity with it.
    internal static void Remove(World world, Entity entity, string component)
    {
        if (world.FindComponent(component) is { IsNull: false } id)
        {
            world.Remove(entity, id);
        }
    }

    public bool TryMerge(IEditCommand following) => false;
}

/// <summary>
/// Makes an entity (with <paramref name="create"/>: a new one, a clone, a model dropped into the viewport) and removes it again on undo. Redoing brings it back under the id it had.
/// </summary>
public sealed class CreateEntityCommand(WorldRef worldRef, string name, Func<Entity> create) : IEditCommand
{
    private World world => worldRef.Current;

    private WorldSnapshot? _made;

    /// <summary>The entity this made (set by the first <see cref="Apply"/>).</summary>
    public Entity Entity { get; private set; }

    public string Name => name;

    public void Apply()
    {
        if (_made is null)
        {
            Entity = create();
            _made = world.SnapshotTree(Entity);
        }
        else
        {
            world.RestoreEntities(_made);
        }
    }

    public void Undo()
    {
        if (world.IsAlive(Entity))
        {
            world.Destroy(Entity);
        }
    }

    public bool TryMerge(IEditCommand following) => false;
}

/// <summary>Deletes an entity and its branch, and brings them back under the same ids on undo.</summary>
public sealed class DestroyEntityCommand(WorldRef worldRef, Entity entity) : IEditCommand
{
    private World world => worldRef.Current;

    private readonly string _name = $"Delete {worldRef.Current.GetName(entity) ?? "entity"}";
    private WorldSnapshot? _branch;

    public string Name => _name;

    public void Apply()
    {
        _branch ??= world.SnapshotTree(entity);
        if (world.IsAlive(entity))
        {
            world.Destroy(entity);
        }
    }

    public void Undo() => world.RestoreEntities(_branch!);

    public bool TryMerge(IEditCommand following) => false;
}

/// <summary>Gives an entity a new parent (none: a root), keeping it where it is in the world by default.</summary>
public sealed class ReparentCommand(WorldRef worldRef, Entity entity, Entity newParent, bool keepWorldTransform = true) : IEditCommand
{
    private World world => worldRef.Current;

    private Entity _oldParent;
    private byte[]? _oldTransform;
    private byte[]? _newTransform;
    private bool _first = true;
    private readonly string _name = $"Move {worldRef.Current.GetName(entity) ?? "entity"}";

    public string Name => _name;

    /// <summary>
    /// Whether <paramref name="entity"/> may go under <paramref name="parent"/>: not under itself or one of its own descendants, the parent has to be a user entity (or none), and the entity is not a
    /// member of a prefab instance (<see cref="World.IsPrefabMember"/>: an entity of an instance is named by its place there, so it stays where its prefab puts it; the instance itself can move).
    /// </summary>
    public static bool IsAllowed(World world, Entity entity, Entity parent) => !world.IsPrefabMember(entity) && world.ReparentProblem(entity, parent) is null;

    public unsafe void Apply()
    {
        if (!IsAllowed(world, entity, newParent))
        {
            throw new InvalidOperationException("An entity cannot become a child of itself or of one of its descendants, and a member of a prefab instance cannot be moved out of it.");
        }

        Entity transformId = world.Component<Transform>();
        if (_first)
        {
            _first = false;
            _oldParent = world.GetParent(entity);
            _oldTransform = world.Has<Transform>(entity) ? SetComponentCommand.Read(world, entity, transformId, sizeof(Transform)) : null;
            if (keepWorldTransform && _oldTransform is not null)
            {
                Trs placed = world.ComputeWorldTransform(entity);
                Trs inParent = newParent.IsNull ? Trs.Identity : world.ComputeWorldTransform(newParent);
                var local = Transform.From(placed.InLocalOf(inParent, world.Get<Transform>(entity).ToTrs()));
                _newTransform = new byte[sizeof(Transform)];
                new ReadOnlySpan<byte>(&local, sizeof(Transform)).CopyTo(_newTransform);
            }
            else
            {
                _newTransform = _oldTransform;
            }
        }

        world.SetParent(entity, newParent);
        Write(transformId, _newTransform);
    }

    public void Undo()
    {
        world.SetParent(entity, _oldParent);
        Write(world.Component<Transform>(), _oldTransform);
    }

    private unsafe void Write(Entity transformId, byte[]? bytes)
    {
        if (bytes is null)
        {
            return;
        }

        fixed (byte* data = bytes)
        {
            world.SetPointer(entity, transformId, bytes.Length, data);
        }
    }

    public bool TryMerge(IEditCommand following) => false;
}

/// <summary>Renames an entity. Names have to be unique among siblings, so the caller checks <see cref="IsFree"/>.</summary>
public sealed class RenameCommand(WorldRef worldRef, Entity entity, string newName) : IEditCommand
{
    private World world => worldRef.Current;

    private string? _old;

    public string Name => "Rename";

    /// <summary>Whether no other child of <paramref name="entity"/>'s parent (or no other root) has this name.</summary>
    public static bool IsFree(World world, Entity entity, string name)
    {
        Entity parent = world.GetParent(entity);
        IEnumerable<Entity> siblings = parent.IsNull ? world.Roots() : world.Children(parent);
        return !siblings.Any(s => s != entity && world.GetName(s) == name);
    }

    public void Apply()
    {
        _old = world.GetName(entity);
        world.SetName(entity, newName);
    }

    public void Undo()
    {
        if (_old is not null)
        {
            world.SetName(entity, _old);
        }
    }

    public bool TryMerge(IEditCommand following) => false;
}
