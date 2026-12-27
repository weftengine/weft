using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Weft.Core.Diagnostics;
using Weft.Core.Numerics;
using Weft.Interop;
using Weft.Native.Flecs;
using Weft.Reflection;
using Flecs = Weft.Native.Flecs.Ecs;
using NativeWorld = Weft.Native.Flecs.World;

namespace Weft.Ecs;

/// <summary>
/// A Flecs world: entities, components, queries and systems. Components are the unmanaged structs marked <c>[Component]</c>
/// (reflected, so Flecs knows their fields too) or ones a script defined at run time. Not thread safe: use it from one thread.
/// </summary>
[WeftClass(Creatable = true)]
public sealed unsafe partial class World : EngineObject, IDisposable
{
    private readonly NativeWorld* _world;
    private readonly Dictionary<string, Entity> _componentsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<Entity, ComponentInfo> _infoById = [];
    private readonly HashSet<Query> _queries = [];
    private readonly List<Exception> _failures = [];
    private Entity[] _byIndex = new Entity[16];
    private Entity _vector3;
    private Entity _double3;
    private Entity _quaternion;
    private readonly Entity _editorOnly;

    // The parent of the engine's own entities (components, systems, the types fields are described with), so that their names are not in the index of the top level, where the user's entities are:
    // an entity may be called Terrain whether the component Terrain is registered before it or after it. Unnamed, so it takes no name of the top level either. Flecs keeps the lookup path's pointer:
    // the array lives as long as the world.
    private readonly Entity _engine;

    // Inside it, the parent of what only the engine refers to by name (the systems and observers, the types fields are described with), so that a component may have one of those names too. Looked in after the components.
    private readonly Entity _internals;
    private readonly ulong* _lookupPath;

    // The entities of the engine (and those Flecs makes for them, like the fields of a component) have the numbers up to LastEngineId and everyone else's the ones after, so that a component registered or a system added after an
    // entity was destroyed does not take its number: the undo of the deletion, or a restored snapshot, brings the entity back under it.
    internal const uint LastEngineId = 0xFFFF;
    private readonly EntityRange* _engineIds;
    private readonly EntityRange* _userIds;
    private int _makingEngine;

    private static readonly System.Threading.Lock s_osLock = new();
    private static bool s_osInitialized;

    /// <summary>
    /// Flecs sets up its operating system layer (the clock, on macOS the timebase) the first time a world is made, and it marks that done before it has finished. A second thread that makes a world
    /// at that moment reads a zero timebase and divides by it: a SIGFPE on Intel Macs. The layer is set up once, under a lock, before any world.
    /// </summary>
    private static NativeWorld* CreateNativeWorld()
    {
        lock (s_osLock)
        {
            if (!s_osInitialized)
            {
                Flecs.OsInit();
                s_osInitialized = true;
            }
        }

        return Flecs.Init();
    }

    public World()
    {
        _world = CreateNativeWorld();
        if (_world is null)
        {
            throw new InvalidOperationException("Flecs could not create a world.");
        }

        _engineIds = Flecs.EntityRangeNew(_world, 1, LastEngineId);
        _userIds = Flecs.EntityRangeNew(_world, LastEngineId + 1, 0);

        // A lookup by name (Lookup("Health")) still finds the engine's entities: after the top level, Flecs reads the array from its end: its own core module as before, the components, then the internals.
        _engine = MakeEntity(null, default);
        _internals = MakeEntity(null, _engine);
        ulong* path = Flecs.GetLookupPath(_world);
        int count = 0;
        while (path != null && path[count] != 0)
        {
            count++;
        }

        _lookupPath = (ulong*)NativeMemory.Alloc((nuint)(count + 3), sizeof(ulong));
        _lookupPath[0] = _internals.Id;
        _lookupPath[1] = _engine.Id;
        for (int i = 0; i < count; i++)
        {
            _lookupPath[i + 2] = path[i];
        }

        _lookupPath[count + 2] = 0;
        _ = Flecs.SetLookupPath(_world, _lookupPath);

        // A script's `vector` is three floats; Flecs needs a struct type for it to describe a component field of that kind.
        _vector3 = CreateEngineEntity("Vector3", _internals);
        var vector = new ComponentDesc { Entity = _vector3.Id, Type = new Weft.Native.Flecs.TypeInfo { Size = 12, Alignment = 4 } };
        Flecs.ComponentInit(_world, &vector);
        DescribeFields(_vector3, [new FieldDef("x", FieldKind.Float32, 0), new FieldDef("y", FieldKind.Float32, 4), new FieldDef("z", FieldKind.Float32, 8)]);

        // The same for a world position (three doubles) and a rotation (four floats).
        _double3 = CreateEngineEntity("Double3", _internals);
        var position = new ComponentDesc { Entity = _double3.Id, Type = new Weft.Native.Flecs.TypeInfo { Size = 24, Alignment = 8 } };
        Flecs.ComponentInit(_world, &position);
        DescribeFields(_double3, [new FieldDef("x", FieldKind.Float64, 0), new FieldDef("y", FieldKind.Float64, 8), new FieldDef("z", FieldKind.Float64, 16)]);

        _quaternion = CreateEngineEntity("Quaternion", _internals);
        var rotation = new ComponentDesc { Entity = _quaternion.Id, Type = new Weft.Native.Flecs.TypeInfo { Size = 16, Alignment = 4 } };
        Flecs.ComponentInit(_world, &rotation);
        DescribeFields(_quaternion, [new FieldDef("x", FieldKind.Float32, 0), new FieldDef("y", FieldKind.Float32, 4), new FieldDef("z", FieldKind.Float32, 8), new FieldDef("w", FieldKind.Float32, 12)]);

        InstallTransforms();

        // Registered now, not on first use: enumerating entities asks for it, and a new entity may move the array being enumerated.
        _editorOnly = Component<EditorOnly>();
        Component<SiblingOrder>();

        RegisterPrefabAssetType();
        Flecs.EntityRangeSet(_world, _userIds);
    }

    /// <summary>The time step of the current <see cref="Progress"/>; what systems read for their delta time.</summary>
    [Property]
    public float DeltaTime { get; private set; }

    /// <summary>The number of frames <see cref="Progress"/> has run.</summary>
    [Property]
    public long Frame { get; private set; }

    internal NativeWorld* Native => _world is null || IsDestroyed ? throw new ObjectDisposedException(nameof(World)) : _world;

    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        StopFollowingPrefabs();
        foreach (Query query in new List<Query>(_queries))
        {
            query.Dispose();
        }

        _ = Flecs.Fini(_world); // frees the contexts of systems and observers through their free callbacks
        NativeMemory.Free(_lookupPath);
    }

    // ---- Entities ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A new entity; with a name, the entity of that name under <paramref name="parent"/> when there is one already (get-or-create: calling it twice with one name and parent gives the same entity back
    /// and makes nothing new), and a new one when there is not. A parent (none or null: a top-level entity) makes the name relative to it. For an entity that is always new, with a free name when a sibling has the
    /// one asked for, see <see cref="CreateUniqueEntity"/>; for a lookup that never makes one, <see cref="FindChild"/>.
    /// </summary>
    /// <param name="name">The name, or null for an entity with none.</param>
    /// <param name="parent">The parent, or null (nil in a script) for a top-level entity. It has to be alive.</param>
    [Method]
    public Entity CreateEntity(string? name = null, Entity? parent = null)
    {
        Entity under = RequireParent(parent);
        Entity made = string.IsNullOrEmpty(name) ? default : ChildToBe(under, name);
        if (made.IsNull || IsEngineEntity(made)) // Flecs's own module is at the top level, and called flecs: not the user's to have, so this is a new one with a free name
        {
            made = MakeEntity(name, under);
        }

        if (!Has<SiblingOrder>(made))
        {
            StampOrder(made);
        }

        return made;
    }

    /// <summary>
    /// A new entity, always: where <see cref="CreateEntity"/> gives back the child of that name when there is one, this one takes a free name (<c>Lamp</c>, <c>Lamp 2</c>, <c>Lamp 3</c>…, as <see cref="SetName"/> does)
    /// when a sibling has the one asked for. <see cref="GetName"/> tells what it got. It is the last of its siblings.
    /// </summary>
    /// <param name="name">The name wanted, or null (or empty) for an entity with none.</param>
    /// <param name="parent">The parent, or null (nil in a script) for a top-level entity. It has to be alive.</param>
    [Method]
    public Entity CreateUniqueEntity(string? name = null, Entity? parent = null)
    {
        Entity made = CreateEntity(null, parent);
        if (!string.IsNullOrEmpty(name))
        {
            SetName(made, name);
        }

        return made;
    }

    /// <summary>The child of <paramref name="parent"/> (a top-level entity when it is null) that has this name, or null when there is none. It makes nothing, and does not read a path (<see cref="Lookup"/> does).</summary>
    /// <param name="parent">The parent, or null (nil in a script) to look among the top-level entities, where the engine's own entities (components, systems) are not found.</param>
    /// <param name="name">The name, as written ("Lamp" and "lamp" are two names).</param>
    [Method]
    public Entity? FindChild(Entity? parent, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Entity under = parent ?? default;
        if (!under.IsNull && !IsAlive(under))
        {
            return null;
        }

        Entity found = FindChildNamed(under, name);
        return IsUserEntity(found) ? found : null;
    }

    // The parent given for a new entity, a scene or a prefab: none for null or the null entity, or an alive entity that is not the engine's.
    private Entity RequireParent(Entity? parent)
    {
        Entity under = parent ?? default;
        if (!under.IsNull && ChangeProblem(under) is { } problem)
        {
            throw new InvalidOperationException(IsAlive(under) ? $"{problem}: it cannot be a parent." : $"{under.Id} is not a live entity: it cannot be a parent.");
        }

        RequireDepth(under, 1);
        return under;
    }

    // Flecs is built without its own checks: given an entity that is not alive it reads memory that is not there. Everything here that reads an entity asks IsAlive first, and what changes one asks this.
    private void RequireAlive(Entity entity)
    {
        if (!IsAlive(entity))
        {
            throw new InvalidOperationException($"entity {entity} is not alive");
        }
    }

    // While it lives, entities that are made get the numbers of the engine's own (see LastEngineId).
    private readonly ref struct EngineIds : IDisposable
    {
        private readonly World _world;

        public EngineIds(World world)
        {
            _world = world;
            if (world._makingEngine++ == 0)
            {
                Flecs.EntityRangeSet(world.Native, world._engineIds);
            }
        }

        public void Dispose()
        {
            if (--_world._makingEngine == 0)
            {
                Flecs.EntityRangeSet(_world.Native, _world._userIds);
            }
        }
    }

    // One of the engine's own entities, always a new one, in one of their two scopes (see _engine and _internals); a second system of a name is "name 2". Made inside an EngineIds.
    private Entity CreateEngineEntity(string name, Entity scope)
    {
        Entity made = MakeEntity(name, scope);
        if ((uint)made.Id > LastEngineId - 64)      // room for what Flecs makes for one of them: a component has at most 32 fields
        {
            Flecs.Delete(Native, made.Id);
            throw new InvalidOperationException($"{name} is one component, system or observer too many for this world.");
        }

        return made;
    }

    // A new entity under the parent (none: at the top level). The name is given as SetName does, as plain text and free among the siblings: ecs_entity_init reads one as an id ("#700" is entity 700), a path ("a.b") or one of
    // Flecs's own ("*").
    private Entity MakeEntity(string? name, Entity parent)
    {
        var made = new Entity(Flecs.New(Native));
        if (!parent.IsNull)
        {
            Flecs.AddId(Native, made.Id, Flecs.MakePair(Flecs.ChildOf, parent.Id));
            HoldParent(made, parent);
        }

        if (!string.IsNullOrEmpty(name))
        {
            SetName(made, name);
        }

        return made;
    }

    [Method]
    public bool IsAlive(Entity entity) => Flecs.IsAlive(Native, entity.Id);

    /// <summary>Deletes the entity with its components; its id is never alive again, even when Flecs reuses the number. Nothing happens when it is not alive.</summary>
    public void Destroy(Entity entity)
    {
        if (HoldsChangesBack())
        {
            _heldDestroyed.Add(entity);
        }

        Flecs.Delete(Native, entity.Id);
    }

    /// <summary>Finds an entity by name or path (<c>"parent.child"</c>); the null entity (id 0, which scripts see as the number 0) when there is none.</summary>
    [Method]
    public Entity Lookup(string path)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(path))
        {
            return new Entity(Flecs.Lookup(Native, text));
        }
    }

    /// <summary>The entity's name, or null when it has none or is not alive (Flecs does not check, and a dead entity's memory is gone).</summary>
    [Method]
    public string? GetName(Entity entity) => IsAlive(entity) ? Utf8.FromPointer(Flecs.GetName(Native, entity.Id)) : null;

    /// <summary>
    /// Names the entity. A name is unique among the children of one parent (and among the top-level entities): when a sibling has it, the entity gets "name 2", "name 3"… (see <see cref="UniqueName"/>),
    /// and <see cref="GetName"/> tells what it got. An empty name takes the name away. Nothing happens when the entity is not alive.
    /// </summary>
    public void SetName(Entity entity, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!IsAlive(entity))
        {
            return;
        }

        Entity parent = ParentToBe(entity);
        name = UniqueName(name, parent, entity);
        HoldName(entity, parent, name);
        if (name.Length == 0)
        {
            Flecs.RemoveId(Native, entity.Id, Flecs.MakePair(Flecs.IdentifierId, Flecs.Name));
            return;
        }

        fixed (byte* text = Utf8.ToZeroTerminated(name))
        {
            Flecs.SetName(Native, entity.Id, text);
        }
    }

    /// <summary>The parent of the entity, or the null entity (<see cref="Entity.IsNull"/>) when it has none.</summary>
    public Entity GetParent(Entity entity) => IsAlive(entity) ? new(Flecs.GetParent(Native, entity.Id)) : default;

    /// <summary>The parent of the entity; nil when it is a root (it has none) or is not alive. The id 0 means nothing in a script, where every number is true: this is why it is nil.</summary>
    [Method(Name = "get_parent")]
    public Entity? GetParentOrNull(Entity entity)
    {
        if (!IsAlive(entity))
        {
            return null;
        }

        Entity parent = GetParent(entity);
        return parent.IsNull ? null : parent;
    }

    /// <summary>
    /// Why <paramref name="entity"/> may not go under <paramref name="parent"/> (none: a root), or null when it may: both have to be user entities, and not under itself or one of its own descendants. What
    /// <see cref="Reparent"/> checks. The editor's move also keeps the members of a prefab instance where their prefab puts them (<see cref="IsPrefabMember"/>); a script may move one, and a scene that is
    /// saved afterwards holds it as removed from the instance and added where it went. <see cref="SetParent"/> checks only that both are alive.
    /// </summary>
    public string? ReparentProblem(Entity entity, Entity parent)
    {
        if (!IsUserEntity(entity))
        {
            return $"{entity.Id} is not a live entity of the world's: it cannot be moved.";
        }

        if (parent.IsNull)
        {
            return null;
        }

        if (!IsUserEntity(parent))
        {
            return $"{parent.Id} is not a live entity of the world's: it cannot be a parent.";
        }

        return IsOrWillBeAbove(entity, parent) ? "An entity cannot become a child of itself or of one of its descendants (that would be a cycle)."
            : FitsUnder(parent, Levels(entity)) ? null : s_tooDeep;
    }

    /// <summary>
    /// Makes <paramref name="parent"/> the parent of <paramref name="entity"/> (nil or null: a root; the entity becomes the last of the new siblings, and gets a free name, "name 2"…, when a child of the
    /// parent has its name). Throws when it may not (see <see cref="ReparentProblem"/>: a cycle, or an entity that is not alive, or more than <see cref="MaxDepth"/> levels). The <see cref="Transform"/> is the entity's local one, so by default
    /// it stays as it is and the entity moves in the world with its new parent; <paramref name="keepWorldTransform"/> changes the Transform so that the entity stays where it is in the world.
    /// </summary>
    /// <param name="entity">The entity to move.</param>
    /// <param name="parent">The new parent, or null (nil in a script) for none.</param>
    /// <param name="keepWorldTransform">Recompute the local <see cref="Transform"/> (if the entity has one) so that its world placement does not change. False by default.</param>
    [Method(Name = "set_parent")]
    public void Reparent(Entity entity, Entity? parent = null, bool keepWorldTransform = false)
    {
        Entity under = parent ?? default;
        if (ReparentProblem(entity, under) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        Transform? local = null;
        if (keepWorldTransform && ParentToBe(entity) != under && TryGet(entity, out Transform now))
        {
            Trs placed = ComputeWorldTransform(entity);
            Trs inParent = under.IsNull ? Trs.Identity : ComputeWorldTransform(under);
            local = Transform.From(placed.InLocalOf(inParent, now.ToTrs()));
        }

        SetParent(entity, under);
        if (local is { } value)
        {
            Set(entity, value);
        }
    }

    /// <summary>
    /// Makes <paramref name="parent"/> the parent of <paramref name="entity"/> (its <see cref="Transform"/> becomes local to it), or with no parent (0) a root. It does not change the transform: set it
    /// to keep the entity where it is. An entity whose name a child of the new parent has already gets a free one, as <see cref="SetName"/> gives.
    /// </summary>
    public void SetParent(Entity entity, Entity parent)
    {
        RequireAlive(entity);
        if (!parent.IsNull)
        {
            RequireAlive(parent);
        }

        Entity current = ParentToBe(entity);
        if (current.Id == parent.Id)
        {
            return;
        }

        if (!parent.IsNull)
        {
            RequireDepth(parent, Levels(entity));
        }

        // The name is given up for the move and taken again after it: on the way the entity is a top-level one, and if one of its name is there, Flecs would take that one's place in its name index and
        // lose it when the entity goes on (two entities of one name in a scope are one entry). It gets a free name under the new parent if that has its name.
        string? name = NameToBe(entity);
        if (!string.IsNullOrEmpty(name))
        {
            Flecs.RemoveId(Native, entity.Id, Flecs.MakePair(Flecs.IdentifierId, Flecs.Name));
        }

        // Its place among the siblings it leaves means nothing among the new ones: it goes last (SetChildOrder places it).
        if (Has<SiblingOrder>(entity))
        {
            StampOrder(entity);
        }

        // So does the place it hung from in the parent it leaves.
        if (Has<ParentAnchor>(entity))
        {
            Remove<ParentAnchor>(entity);
        }

        if (current.Id != 0)
        {
            Flecs.RemoveId(Native, entity.Id, Flecs.MakePair(Flecs.ChildOf, current.Id));
        }

        if (parent.Id != 0)
        {
            Flecs.AddId(Native, entity.Id, Flecs.MakePair(Flecs.ChildOf, parent.Id));
        }

        HoldParent(entity, parent);
        if (!string.IsNullOrEmpty(name))
        {
            SetName(entity, name);
        }

        ParentChanged?.Invoke(entity, current, parent);
    }

    /// <summary>Raised after <see cref="SetParent"/> (and so <see cref="Reparent"/>) moved an entity to another parent: the entity, its old parent and its new one (null for none). Not raised for an entity made under a parent.</summary>
    public event Action<Entity, Entity, Entity>? ParentChanged;

    /// <summary>The id that says "<paramref name="first"/> with <paramref name="second"/>": a relationship such as <c>(ChildOf, parent)</c>.</summary>
    public static Entity Pair(Entity first, Entity second) => new(Flecs.MakePair(first.Id, second.Id));

    // ---- Components, by id ----------------------------------------------------------------------------------------------------------
    // Here and in the typed ones below, an entity that is not alive has nothing (Has, TryGet, GetPointer), and changing it throws InvalidOperationException.

    /// <summary>Adds a component (zeroed), a tag or a <see cref="Pair"/> to the entity.</summary>
    /// <exception cref="InvalidOperationException">The entity is not alive, or the id is not one that can be added.</exception>
    public void Add(Entity entity, Entity id)
    {
        RequireAlive(entity);
        RequireId(id);
        Flecs.AddId(Native, entity.Id, id.Id);
    }

    /// <summary>Removes a component, a tag or a <see cref="Pair"/> from the entity; nothing happens when it does not have it.</summary>
    /// <exception cref="InvalidOperationException">The entity is not alive, or the id is not one an entity can have.</exception>
    public void Remove(Entity entity, Entity id)
    {
        RequireAlive(entity);
        RequireId(id);
        Flecs.RemoveId(Native, entity.Id, id.Id);
    }

    /// <summary>Whether the entity has the component, tag or <see cref="Pair"/>; false when it is not alive.</summary>
    [Method]
    public bool Has(Entity entity, Entity id) => IsAlive(entity) && Flecs.HasId(Native, entity.Id, id.Id);

    /// <summary>The component's memory on the entity, or null; valid until the next structural change.</summary>
    public byte* GetPointer(Entity entity, Entity component) => IsAlive(entity) ? (byte*)Flecs.GetId(Native, entity.Id, component.Id) : null;

    /// <summary>The component's memory on the entity, added (zeroed) when missing. Call <see cref="Modified"/> after writing.</summary>
    public byte* EnsurePointer(Entity entity, Entity component, int size)
    {
        RequireAlive(entity);
        return (byte*)Flecs.EnsureId(Native, entity.Id, component.Id, (nuint)size);
    }

    public void Modified(Entity entity, Entity component)
    {
        RequireAlive(entity);
        Flecs.ModifiedId(Native, entity.Id, component.Id);
    }

    /// <summary>
    /// Sets the component from <paramref name="data"/> (copied) and adds it when missing. The data must not be a pointer into a component of this world (<see cref="GetPointer"/>): adding the component
    /// moves the entity to another table, which can move that memory before it is read; copy the bytes out first.
    /// </summary>
    public void SetPointer(Entity entity, Entity component, int size, void* data)
    {
        RequireAlive(entity);
        Flecs.SetId(Native, entity.Id, component.Id, (nuint)size, data);
    }

    // ---- Components, typed -------------------------------------------------------------------------------------------------------------

    /// <summary>How many entities have the component <typeparamref name="T"/> (<c>Count&lt;WorldTransform&gt;()</c> is how many things are placed in the scene).</summary>
    public int Count<T>()
        where T : unmanaged => Flecs.CountId(Native, Component<T>().Id);

    /// <summary>The id of the component <typeparamref name="T"/>, registering it (and its fields, for Flecs' reflection) on first use.</summary>
    public Entity Component<T>()
        where T : unmanaged
    {
        int index = ComponentIndex<T>.Value;
        if (index < _byIndex.Length && !_byIndex[index].IsNull)
        {
            return _byIndex[index];
        }

        Entity id = RegisterComponent(TypeRegistry.GetComponent<T>());
        if (index >= _byIndex.Length)
        {
            System.Array.Resize(ref _byIndex, Math.Max(index + 1, _byIndex.Length * 2));
        }

        _byIndex[index] = id;
        return id;
    }

    public void Set<T>(Entity entity, in T value)
        where T : unmanaged
    {
        Entity id = Component<T>();
        RequireAlive(entity);
        fixed (T* data = &value)
        {
            Flecs.SetId(Native, entity.Id, id.Id, (nuint)sizeof(T), data);
        }
    }

    /// <summary>The component's value; a reference into the world's memory, valid until the next structural change.</summary>
    public ref readonly T Get<T>(Entity entity)
        where T : unmanaged
    {
        void* data = GetPointer(entity, Component<T>());
        if (data is null)
        {
            throw new KeyNotFoundException($"Entity {entity} has no {typeof(T).Name}.");
        }

        return ref *(T*)data;
    }

    public bool TryGet<T>(Entity entity, out T value)
        where T : unmanaged
    {
        void* data = GetPointer(entity, Component<T>());
        value = data is null ? default : *(T*)data;
        return data is not null;
    }

    /// <summary>A writable reference to the component, added (zeroed) when missing. Call <see cref="Modified{T}"/> after writing for observers to see it.</summary>
    public ref T Ensure<T>(Entity entity)
        where T : unmanaged =>
        ref *(T*)EnsurePointer(entity, Component<T>(), sizeof(T));

    public void Modified<T>(Entity entity)
        where T : unmanaged =>
        Modified(entity, Component<T>());

    public void Add<T>(Entity entity)
        where T : unmanaged =>
        Add(entity, Component<T>());

    public void Remove<T>(Entity entity)
        where T : unmanaged =>
        Remove(entity, Component<T>());

    public bool Has<T>(Entity entity)
        where T : unmanaged =>
        Has(entity, Component<T>());

    // ---- Registering components ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Registers a component: an entity with the component's name, its size and alignment, and its fields as Flecs reflection
    /// data. Registering the same name again returns the same entity when the layout is the same and fails when it is not.
    /// </summary>
    public Entity RegisterComponent(ComponentInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        // A scene file writes a child entity as <Entity> and a component as an element named after it, so a component called Entity would be ambiguous.
        // InvalidOperationException like the other refusals here: the script loader and the scene loader already turn it into a script error or a warning.
        if (info.Name == "Entity")
        {
            throw new InvalidOperationException("Entity is not a component name: scene files use <Entity> for entities.");
        }

        // The same for the element that holds a prefab instance's changes to the entities it came from.
        if (info.Name == "Override")
        {
            throw new InvalidOperationException("Override is not a component name: scene files use <Override> for the changes an instance of a prefab makes.");
        }

        if (_componentsByName.TryGetValue(info.Name, out Entity existing))
        {
            ComponentInfo known = _infoById[existing];
            if (!SameLayout(known, info))
            {
                throw new InvalidOperationException($"Component {info.Name} is already registered with another layout.");
            }

            return existing;
        }

        if (info.Fields.Count > 32)
        {
            throw new NotSupportedException($"Component {info.Name} has {info.Fields.Count} fields; Flecs describes at most 32.");
        }

        using var ids = new EngineIds(this);
        Entity id = CreateEngineEntity(info.Name, _engine);
        if (!info.IsTag)
        {
            var desc = new ComponentDesc { Entity = id.Id, Type = new Weft.Native.Flecs.TypeInfo { Size = info.Size, Alignment = info.Alignment } };
            Flecs.ComponentInit(Native, &desc);
            DescribeFields(id, info.Fields);
        }

        _componentsByName[info.Name] = id;
        _infoById[id] = info;
        if (info.IsBehaviour)
        {
            BehaviourComponentDefined?.Invoke(id, info);
        }

        return id;
    }

    /// <summary>What the registry knows about a component of this world, or null for an id that is not one.</summary>
    public ComponentInfo? GetComponentInfo(Entity component) => _infoById.GetValueOrDefault(component);

    /// <summary>The component of that name registered in this world, or null.</summary>
    public Entity FindComponent(string name) => _componentsByName.GetValueOrDefault(name);

    /// <summary>
    /// Defines a component at run time (what a script does): the fields are laid out in name order, so a schema always gives the same
    /// layout. The same name and fields again return the same component; other fields under a known name fail.
    /// </summary>
    /// <param name="name">The component's name (not <c>Entity</c>, which a scene file uses for a child entity).</param>
    /// <param name="fields">The fields and their kinds.</param>
    /// <param name="meta">Inspector hints per field name, or null.</param>
    /// <param name="assetTypes">For the <see cref="FieldKind.AssetRef"/> fields, the asset type each names (<c>model</c>), by field name, or null. It is not part of the layout: a component defined again keeps the types it was first given.</param>
    /// <param name="module">For a behaviour, the script module it belongs to (<see cref="ComponentInfo.Module"/>); null for any other component.</param>
    public Entity DefineComponent(string name, IReadOnlyList<(string Name, FieldKind Kind)> fields, IReadOnlyDictionary<string, InspectorMeta>? meta = null, IReadOnlyDictionary<string, string>? assetTypes = null, string? module = null) =>
        RegisterComponent(LayOut(name, fields, meta, assetTypes, module));

    // The layout of a script-defined component: the fields in name order, each aligned to its kind.
    public static ComponentInfo LayOut(string name, IReadOnlyList<(string Name, FieldKind Kind)> fields, IReadOnlyDictionary<string, InspectorMeta>? meta, IReadOnlyDictionary<string, string>? assetTypes, string? module)
    {
        var sorted = new List<(string Name, FieldKind Kind)>(fields);
        sorted.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        var layout = new List<FieldDef>();
        int offset = 0;
        int alignment = 1;
        foreach ((string fieldName, FieldKind kind) in sorted)
        {
            int fieldAlignment = kind.AlignmentOf();
            offset = (offset + fieldAlignment - 1) / fieldAlignment * fieldAlignment;
            string? assetType = kind == FieldKind.AssetRef && assetTypes is not null && assetTypes.TryGetValue(fieldName, out string? named) ? named : null;
            layout.Add(new FieldDef(fieldName, kind, offset, null, meta is not null && meta.TryGetValue(fieldName, out InspectorMeta? hints) ? hints : null, assetType));
            offset += kind.SizeOf();
            alignment = Math.Max(alignment, fieldAlignment);
        }

        int size = layout.Count == 0 ? 0 : (offset + alignment - 1) / alignment * alignment;
        return new ComponentInfo(name, null, size, alignment, layout, null, module);
    }

    private static bool SameLayout(ComponentInfo a, ComponentInfo b)
    {
        if (a.Size != b.Size || a.Alignment != b.Alignment || a.Fields.Count != b.Fields.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Fields.Count; i++)
        {
            if (a.Fields[i].Name != b.Fields[i].Name || a.Fields[i].Kind != b.Fields[i].Kind || a.Fields[i].Offset != b.Fields[i].Offset)
            {
                return false;
            }
        }

        return true;
    }

    private void DescribeFields(Entity component, IReadOnlyList<FieldDef> fields)
    {
        if (fields.Count == 0)
        {
            return;
        }

        // Flecs copies the names (ecs_os_strset), so they only have to live for the call.
        var names = new string[fields.Count];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = fields[i].Name;
        }

        using var utf8 = new Utf8Array(names);
        var desc = new StructDesc { Entity = component.Id };
        for (int i = 0; i < fields.Count; i++)
        {
            desc.Members[i] = new EcsMember { Name = utf8.Items[i], Type = MemberType(fields[i].Kind), Offset = fields[i].Offset, UseOffset = true };
        }

        if (Flecs.StructInit(Native, &desc) == 0)
        {
            throw new InvalidOperationException($"Flecs could not describe the fields of {Utf8.FromPointer(Flecs.GetName(Native, component.Id))}.");
        }
    }

    private ulong MemberType(FieldKind kind) => kind switch
    {
        FieldKind.Bool => Flecs.BoolId,
        FieldKind.Int8 => Flecs.I8Id,
        FieldKind.UInt8 => Flecs.U8Id,
        FieldKind.Int16 => Flecs.I16Id,
        FieldKind.UInt16 => Flecs.U16Id,
        FieldKind.Int32 => Flecs.I32Id,
        FieldKind.UInt32 or FieldKind.AssetRef => Flecs.U32Id, // an asset handle is a uint; the last arm is the 8-byte Entity
        FieldKind.Int64 => Flecs.I64Id,
        FieldKind.UInt64 => Flecs.U64Id,
        FieldKind.Float32 => Flecs.F32Id,
        FieldKind.Float64 => Flecs.F64Id,
        FieldKind.Vector3 => _vector3.Id,
        FieldKind.Double3 => _double3.Id,
        FieldKind.Quaternion => _quaternion.Id,
        _ => Flecs.EntityId,
    };

    /// <summary>A component value as the JSON Flecs' reflection writes (<c>{"x":1,"y":2}</c>); for tools and tests.</summary>
    public string ToJson(Entity component, void* data)
    {
        byte* json = Flecs.PtrToJson(Native, component.Id, data);
        try
        {
            return Utf8.FromPointer(json) ?? "";
        }
        finally
        {
            Flecs.OsApi.Free(json);
        }
    }

    public string ToJson<T>(in T value)
        where T : unmanaged
    {
        fixed (T* data = &value)
        {
            return ToJson(Component<T>(), data);
        }
    }

    // ---- Queries -------------------------------------------------------------------------------------------------------------------------------

    /// <summary>A query for entities that have all of the components.</summary>
    public Query<T1> Query<T1>()
        where T1 : unmanaged =>
        new(this, Component<T1>());

    public Query<T1, T2> Query<T1, T2>()
        where T1 : unmanaged
        where T2 : unmanaged =>
        new(this, Component<T1>(), Component<T2>());

    public Query<T1, T2, T3> Query<T1, T2, T3>()
        where T1 : unmanaged
        where T2 : unmanaged
        where T3 : unmanaged =>
        new(this, Component<T1>(), Component<T2>(), Component<T3>());

    public Query<T1, T2, T3, T4> Query<T1, T2, T3, T4>()
        where T1 : unmanaged
        where T2 : unmanaged
        where T3 : unmanaged
        where T4 : unmanaged =>
        new(this, Component<T1>(), Component<T2>(), Component<T3>(), Component<T4>());

    /// <summary>A query from terms, for callers that do not know the components at compile time (scripts).</summary>
    public Query CreateQuery(ReadOnlySpan<QueryTerm> terms) => new(this, terms);

    internal void Track(Query query) => _queries.Add(query);

    internal void Untrack(Query query) => _queries.Remove(query);

    // ---- Running ---------------------------------------------------------------------------------------------------------------------------------

    private static readonly ProfilerSite s_progressZone = Profiler.Site("ECS Progress");
    private bool _progressing;

    /// <summary>
    /// Runs the systems of one frame in their phases. A system or observer that throws does not stop the others: the exceptions are
    /// collected and thrown together when the frame is done (a single one as itself, several as an <see cref="AggregateException"/>).
    /// What runs in the frame, or iterates a query, cannot call it.
    /// </summary>
    [Method]
    public void Progress(float deltaTime)
    {
        if (_progressing || Flecs.IsDeferred(Native))
        {
            throw new InvalidOperationException("the world is in the middle of a frame or a query: progress cannot be called from a system, a behaviour or an iteration");
        }

        DeltaTime = deltaTime;
        Frame++;
        _progressing = true;
        try
        {
            using ProfilerZone zone = Profiler.Zone(s_progressZone);
            Flecs.Progress(Native, deltaTime);
        }
        finally
        {
            _progressing = false;
        }

        ThrowFailures();
    }

    internal void Record(Exception failure) => _failures.Add(failure);

    internal void ThrowFailures()
    {
        if (_failures.Count == 0)
        {
            return;
        }

        Exception[] failures = [.. _failures];
        _failures.Clear();
        if (failures.Length == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        throw new AggregateException("Systems failed during the frame.", failures);
    }

    private static class ComponentIndex
    {
        private static int s_next;

        public static int Next() => System.Threading.Interlocked.Increment(ref s_next) - 1;
    }

    private static class ComponentIndex<T>
    {
        public static readonly int Value = ComponentIndex.Next();
    }
}
