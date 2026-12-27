using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Weft.Core.Diagnostics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Interop;
using Weft.Native.Luau;
using Weft.Reflection;
using LuaType = Weft.Native.Luau.Type;

namespace Weft.Scripting;

/// <summary>
/// Runs the behaviours of one world: the script modules attached to entities (see <c>docs/manual/scripting/behaviours.md</c>). It is a thin layer over the ECS: a behaviour is a component (<see cref="BehaviourModules.Define"/>), and
/// the host keeps one <i>instance</i> (a Luau table, <c>self</c>) for each entity that has one, made when the component appears and dropped when it goes. Three tasks in the world's frame call the instances that define
/// <c>on_update</c> (<see cref="Phase.OnUpdate"/>) and <c>on_late_update</c> (<see cref="Phase.PostUpdate"/>, after the world transforms); the host calls <c>on_fixed_update</c> and the contact callbacks itself
/// (<see cref="FixedUpdate"/>, <see cref="ContactBegan"/>…), which the session connects to the physics world. Only a world that runs a game has a host: editing a scene runs nothing.
/// </summary>
public sealed unsafe class BehaviourHost : IDisposable
{
    internal readonly record struct Key(ulong Entity, ulong Component);

    // A behaviour component of the world: its observers, and the module it belongs to once that is loaded.
    internal sealed class Watched(Entity component, ComponentInfo info)
    {
        public Entity Component { get; } = component;

        public ComponentInfo Info { get; set; } = info;

        public Entity SetObserver { get; set; }

        public Entity RemoveObserver { get; set; }

        public BehaviourModule? Module { get; set; }

        public bool Reconciled { get; set; }

        public bool Failed { get; set; }
    }

    internal sealed class Instance(Entity entity, Watched watched, BehaviourModule module, long sequence)
    {
        public Entity Entity { get; } = entity;

        public Watched Watched { get; set; } = watched;

        public BehaviourModule Module { get; } = module;

        public long Sequence { get; } = sequence;

        public State* Thread { get; set; }

        public int SelfRef { get; set; } = BehaviourModule.NoRef;

        public byte[]? Last { get; set; }

        public bool Enabled { get; set; }

        /// <summary>What the last of on_enable and on_disable said (false: neither was called yet).</summary>
        public bool ToldEnabled { get; set; }

        public bool Awoken { get; set; }

        public bool Started { get; set; }

        public bool Failed { get; set; }

        public bool Dead { get; set; }
    }

    private readonly LuauVm _vm;
    private readonly World _world;
    private readonly Dictionary<Key, Instance> _instances = [];
    private readonly Dictionary<ulong, List<Instance>> _byEntity = [];
    private readonly Dictionary<Entity, Watched> _watched = [];
    private readonly Dictionary<BehaviourModule, (int Revision, Entity Component)> _defined = [];
    private readonly List<Instance> _all = [];
    private readonly List<Instance> _fixed = [];
    private readonly List<Instance> _update = [];
    private readonly List<Instance> _late = [];
    private readonly List<Instance> _unstarted = [];
    private readonly List<Key> _pending = [];
    private readonly List<Key> _flushing = [];
    private readonly List<Entity> _tasks = [];
    private long _sequence;
    private bool _dirty;
    private bool _closed;
    private bool _flushingNow;

    /// <summary>Makes the host of <paramref name="world"/>: the world's behaviour components (and the ones it defines later) are watched, and its frame runs the instances. Dispose it before the world.</summary>
    /// <param name="vm">The VM whose modules the behaviours are.</param>
    /// <param name="world">The world the behaviours' entities are in. One host per world.</param>
    public BehaviourHost(LuauVm vm, World world)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(world);
        _vm = vm;
        _world = world;
        if (vm.HostOf(world) is not null)
        {
            throw new InvalidOperationException("The world has a behaviour host already.");
        }

        vm.SetHost(world, this);
        world.BehaviourComponentDefined += OnComponentDefined;
        world.BehaviourComponentReplacing += OnComponentReplacing;
        world.BehaviourComponentReplaced += OnComponentReplaced;
        vm.Behaviours.Changed += OnModuleChanged;
        vm.Behaviours.FileChanged += RetryFailed;
        foreach (ComponentInfo info in world.Components)
        {
            if (info.IsBehaviour && world.FindComponent(info.Name) is { IsNull: false } id)
            {
                Watch(id, info);
            }
        }

        // Immediate tasks: the scripts they call change the world right away, as scripts expect.
        _tasks.Add(world.AddTask("BehavioursFlush", Phase.PreUpdate, _ => Flush()));
        _tasks.Add(world.AddTask("BehavioursUpdate", Phase.OnUpdate, dt => RunUpdate(dt)));
        _tasks.Add(world.AddTask("BehavioursLateUpdate", Phase.PostUpdate, dt => RunLateUpdate(dt)));
    }

    /// <summary>How many instances are alive (enabled or not, failed or not).</summary>
    public int InstanceCount => _instances.Count;

    /// <summary>
    /// Raised with an entity whose behaviours changed in a way that matters to who reports collisions: one was made or removed, or its module was reloaded. The session connects it to
    /// <c>PhysicsWorld.RefreshEvents</c>, which switches the reporting of the entity's contacts on or off to match <see cref="WantsContactEvents"/>.
    /// </summary>
    public event Action<Entity>? ContactInterestChanged;

    /// <summary>
    /// Whether a live behaviour on the entity has a callback for collisions (<c>on_collision_enter</c>, <c>on_collision_exit</c>, <c>on_contact_began</c> or <c>on_contact_ended</c>), so that the physics reports the
    /// contacts of its body. The trigger callbacks need none of this: a trigger always reports.
    /// </summary>
    public bool WantsContactEvents(Entity entity)
    {
        if (_closed || !_byEntity.TryGetValue(entity.Id, out List<Instance>? list))
        {
            return false;
        }

        foreach (Instance instance in list)
        {
            if (!instance.Dead && HasCollisionCallback(instance.Module))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasCollisionCallback(BehaviourModule module)
        => module.Has(BehaviourCallback.CollisionEnter) || module.Has(BehaviourCallback.CollisionExit)
        || module.Has(BehaviourCallback.ContactBegan) || module.Has(BehaviourCallback.ContactEnded);

    /// <summary>How many instances an <c>on_update</c> call is made for each frame (alive, enabled, not failed).</summary>
    public int UpdateCount
    {
        get
        {
            Rebuild();
            int count = 0;
            foreach (Instance instance in _update)
            {
                if (!instance.Dead && !instance.Failed && instance.Enabled)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>Whether the entity has a live instance of the module's behaviour (it may be disabled or failed).</summary>
    public bool Has(Entity entity, BehaviourModule module)
    {
        Flush();
        Entity component = FindComponent(module);
        return !component.IsNull && _instances.ContainsKey(new Key(entity.Id, component.Id));
    }

    /// <summary>Whether the instance of the module's behaviour on the entity was disabled by an error (<see cref="BehaviourModules.Changed"/>, a reload of its module, enables it again).</summary>
    public bool HasFailed(Entity entity, BehaviourModule module)
    {
        Flush();
        Entity component = FindComponent(module);
        return !component.IsNull && _instances.TryGetValue(new Key(entity.Id, component.Id), out Instance? instance) && instance.Failed;
    }

    // ---- Watching components -----------------------------------------------------------------------------------------------------------------------

    private void OnComponentDefined(Entity component, ComponentInfo info) => Watch(component, info);

    private void Watch(Entity component, ComponentInfo info)
    {
        if (_closed || _watched.ContainsKey(component))
        {
            return;
        }

        var watched = new Watched(component, info);
        int size = info.Size;
        string suffix = component.Id.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        watched.SetObserver = _world.AddObserver("BehavioursSet_" + suffix, [new QueryTerm(component)], ObserverEvent.OnSet, (in TableView view) =>
        {
            byte* data = view.FieldPointer(0, size);
            ReadOnlySpan<Entity> entities = view.Entities;
            for (int i = 0; i < entities.Length; i++)
            {
                OnSet(entities[i], component, data + ((long)i * size));
            }
        });
        watched.RemoveObserver = _world.AddObserver("BehavioursRemove_" + suffix, [new QueryTerm(component)], ObserverEvent.OnRemove, (in TableView view) =>
        {
            ReadOnlySpan<Entity> entities = view.Entities;
            for (int i = 0; i < entities.Length; i++)
            {
                OnRemoved(entities[i], component);
            }
        });
        _watched[component] = watched;
    }

    // The old component of a replaced module goes: its observers are dropped before the entities leave it, so that leaving is not a removal.
    private void OnComponentReplacing(Entity component, ComponentInfo info)
    {
        if (_watched.TryGetValue(component, out Watched? watched))
        {
            DropObservers(watched);
        }
    }

    private void OnComponentReplaced(Entity old, Entity replacement)
    {
        if (!_watched.Remove(old, out Watched? before) || !_watched.TryGetValue(replacement, out Watched? now))
        {
            return;
        }

        now.Module = before.Module;
        now.Reconciled = true;
        foreach (Instance instance in new List<Instance>(_instances.Values))
        {
            if (instance.Watched != before)
            {
                continue;
            }

            _ = _instances.Remove(new Key(instance.Entity.Id, old.Id));
            instance.Watched = now;
            _instances[new Key(instance.Entity.Id, replacement.Id)] = instance;
            byte* data = _world.GetPointer(instance.Entity, replacement);
            if (data is not null)
            {
                // Properties the module no longer has leave self; the rest, and the new ones, are written from the new component.
                foreach (FieldDef field in before.Info.Fields)
                {
                    if (field.Name != BehaviourModules.EnabledField && now.Info.FindField(field.Name) is null)
                    {
                        SetSelf(instance, field.Name, default);
                    }
                }

                instance.Last = null;
                Refresh(instance, data);
            }
        }
    }

    private void DropObservers(Watched watched)
    {
        if (!_world.IsDestroyed)
        {
            if (!watched.SetObserver.IsNull && _world.IsAlive(watched.SetObserver))
            {
                _world.Destroy(watched.SetObserver);
            }

            if (!watched.RemoveObserver.IsNull && _world.IsAlive(watched.RemoveObserver))
            {
                _world.Destroy(watched.RemoveObserver);
            }
        }

        watched.SetObserver = default;
        watched.RemoveObserver = default;
    }

    private void OnSet(Entity entity, Entity component, byte* data)
    {
        if (_closed)
        {
            return;
        }

        if (_instances.TryGetValue(new Key(entity.Id, component.Id), out Instance? instance))
        {
            Refresh(instance, data);
        }
        else
        {
            _pending.Add(new Key(entity.Id, component.Id));
        }
    }

    private void OnRemoved(Entity entity, Entity component)
    {
        if (!_closed && _instances.TryGetValue(new Key(entity.Id, component.Id), out Instance? instance))
        {
            Destroy(instance, callbacks: true);
        }
    }

    private void OnModuleChanged(BehaviourModule module)
    {
        if (_closed)
        {
            return;
        }

        // What the module declares may have changed: the component follows it (moving the entities to a new layout if it must), and an instance an error disabled is tried again.
        _ = _defined.Remove(module);
        foreach (Watched watched in new List<Watched>(_watched.Values))
        {
            if (watched.Module == module)
            {
                _ = ComponentOf(module);
            }
        }

        foreach (Instance instance in _instances.Values)
        {
            if (instance.Module == module)
            {
                instance.Failed = false;
                AddConstants(instance);
            }
        }

        foreach (Instance instance in new List<Instance>(_instances.Values))
        {
            if (instance.Module == module)
            {
                ContactInterestChanged?.Invoke(instance.Entity); // the new version may have collision callbacks the old one had not, or none any more
            }
        }

        _dirty = true;
        Log.Info("Behaviours", $"{module.Path}: reloaded; its behaviours use the new functions");
    }

    // A file changed that is not a module which runs: it may be what kept a behaviour module from loading (the module itself, or one it requires).
    private void RetryFailed()
    {
        foreach (Watched watched in _watched.Values)
        {
            if (watched.Failed)
            {
                watched.Reconciled = false;
                Revive(watched);
            }
        }
    }

    // The module of the component could not be loaded and now it can, or may: the entities that have the component get their instances with the next flush.
    private void Revive(Watched watched)
    {
        watched.Failed = false;
        using Query query = _world.CreateQuery([new QueryTerm(watched.Component)]);
        query.ForEachTable((in TableView view) =>
        {
            foreach (Entity entity in view.Entities)
            {
                _pending.Add(new Key(entity.Id, watched.Component.Id));
            }
        });
    }

    // The component of a module in this world, made to match what the module declares now (once per reading of the module).
    private Entity ComponentOf(BehaviourModule module)
    {
        if (_defined.TryGetValue(module, out (int Revision, Entity Component) known) && known.Revision == module.Revision && _world.IsAlive(known.Component))
        {
            return known.Component;
        }

        Entity component = BehaviourModules.Define(_world, module);
        _defined[module] = (module.Revision, component);
        if (_watched.TryGetValue(component, out Watched? watched))
        {
            watched.Module = module;
            watched.Reconciled = true;
            watched.Info = _world.GetComponentInfo(component) ?? watched.Info;
            if (watched.Failed)
            {
                Revive(watched);
            }
        }

        return component;
    }

    // The component the module has in this world, or null: found by its name only when this host has not made or met it.
    private Entity FindComponent(BehaviourModule module) =>
        _defined.TryGetValue(module, out (int Revision, Entity Component) known) && known.Revision == module.Revision && _world.IsAlive(known.Component)
            ? known.Component
            : BehaviourModules.FindComponent(_world, module);

    // ---- Making and dropping instances ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Makes the instances of behaviours that were added since (a scene loaded, a prefab instantiated, a script's <c>world:set</c>): <c>on_awake</c> and <c>on_enable</c> run now. The frame does it before its systems and every
    /// call of the Luau API does it first, so that a script sees an instance as soon as it has added the behaviour.
    /// </summary>
    public void Flush()
    {
        if (_closed || _flushingNow || (_pending.Count == 0 && !HasUnreconciled()))
        {
            return;
        }

        _flushingNow = true;
        try
        {
            ReconcileWatched();
            while (_pending.Count > 0)
            {
                _flushing.Clear();
                _flushing.AddRange(_pending);
                _pending.Clear();
                foreach (Key key in _flushing)
                {
                    Create(new Entity(key.Entity), new Entity(key.Component));
                }
            }
        }
        finally
        {
            _flushingNow = false;
        }
    }

    private bool HasUnreconciled()
    {
        foreach (Watched watched in _watched.Values)
        {
            if (!watched.Reconciled && !watched.Failed)
            {
                return true;
            }
        }

        return false;
    }

    // Reads the module of every component that has none yet and makes the component match it (a scene saved before a property was added is moved to the new layout, with the defaults).
    private void ReconcileWatched()
    {
        foreach (Watched watched in new List<Watched>(_watched.Values))
        {
            if (watched.Reconciled || watched.Failed || !_watched.ContainsKey(watched.Component))
            {
                continue;
            }

            watched.Reconciled = true;
            try
            {
                string path = BehaviourModules.PathOf(_world, watched.Info);
                BehaviourModule module = _vm.Behaviours.Load(path);
                watched.Module = module;
                _ = ComponentOf(module);
            }
            catch (Exception e) when (e is ScriptException or ValueException)
            {
                watched.Failed = true;
                Log.Error("Behaviours", $"{watched.Info.Name}: the module {watched.Info.Module} cannot be loaded, its behaviours do not run: {e.Message}");
            }
        }
    }

    private void Create(Entity entity, Entity component)
    {
        if (!_world.IsAlive(entity) || !_world.Has(entity, component) || !_watched.TryGetValue(component, out Watched? watched) || watched.Failed)
        {
            return;
        }

        var key = new Key(entity.Id, component.Id);
        byte* data = _world.GetPointer(entity, component);
        if (_instances.TryGetValue(key, out Instance? existing))
        {
            if (data is not null)
            {
                Refresh(existing, data);
            }

            return;
        }

        if (watched.Module is null || data is null)
        {
            return;
        }

        BehaviourModule module = watched.Module;
        var instance = new Instance(entity, watched, module, ++_sequence)
        {
            Thread = _vm.CallThread(module.Owner),
        };

        // self: the properties' values, the entity and the world; the instance's own fields come after.
        State* L = instance.Thread;
        int top = Lua.Gettop(L);
        try
        {
            Stack.Reserve(L, 8);
            Lua.Createtable(L, 0, watched.Info.Fields.Count + module.Constants.Count + 2);
            Lua.Pushnumber(L, entity.Id);
            RawSetField(L, "entity");
            _vm.PushValue(L, Value.Object(_world));
            RawSetField(L, "world");
            instance.SelfRef = Lua.Ref(L, -1);
            AddConstants(instance);
        }
        finally
        {
            Lua.Settop(L, top);
        }

        _instances[key] = instance;
        if (!_byEntity.TryGetValue(entity.Id, out List<Instance>? list))
        {
            _byEntity[entity.Id] = list = [];
        }

        list.Add(instance);
        _all.Add(instance);
        _unstarted.Add(instance);
        _dirty = true;
        if (HasCollisionCallback(module))
        {
            ContactInterestChanged?.Invoke(entity);
        }

        Refresh(instance, data);
        instance.Awoken = true;
        Call(instance, BehaviourCallback.Awake);
        CallEnabled(instance);
    }

    // on_enable or on_disable, when the instance is enabled and has not been told, or the other way round: every on_disable has an on_enable before it, also when on_awake switches the behaviour or removes it.
    private void CallEnabled(Instance instance)
    {
        if (instance.Awoken && !instance.Dead && !instance.Failed && instance.Enabled != instance.ToldEnabled)
        {
            instance.ToldEnabled = instance.Enabled;
            Call(instance, instance.Enabled ? BehaviourCallback.Enable : BehaviourCallback.Disable);
        }
    }

    // The strings the module declares, for a self that has none of that name yet.
    private void AddConstants(Instance instance)
    {
        State* L = instance.Thread;
        int top = Lua.Gettop(L);
        try
        {
            Stack.Reserve(L, 6);
            _ = Stack.RawGetI(L, Lua.Registryindex, instance.SelfRef);
            foreach (KeyValuePair<string, Value> constant in instance.Module.Constants)
            {
                fixed (byte* key = Utf8.ToZeroTerminated(constant.Key))
                {
                    bool missing = Lua.Rawgetfield(L, top + 1, key) == (int)LuaType.Tnil;
                    Lua.Settop(L, top + 1);
                    if (missing)
                    {
                        _vm.PushValue(L, constant.Value);
                        Lua.Rawsetfield(L, top + 1, key);
                    }
                }
            }
        }
        finally
        {
            Lua.Settop(L, top);
        }
    }

    private void Destroy(Instance instance, bool callbacks)
    {
        if (instance.Dead)
        {
            return;
        }

        _ = _instances.Remove(new Key(instance.Entity.Id, instance.Watched.Component.Id));
        if (_byEntity.TryGetValue(instance.Entity.Id, out List<Instance>? list))
        {
            _ = list.Remove(instance);
            if (list.Count == 0)
            {
                _ = _byEntity.Remove(instance.Entity.Id);
            }
        }

        if (callbacks && instance.Awoken && !instance.Failed)
        {
            instance.Enabled = false;
            CallEnabled(instance);
            Call(instance, BehaviourCallback.Destroy);
        }

        instance.Dead = true;
        _dirty = true;
        if (HasCollisionCallback(instance.Module))
        {
            ContactInterestChanged?.Invoke(instance.Entity);
        }

        if (instance.SelfRef != BehaviourModule.NoRef)
        {
            _ = Lua.Unref(_vm.Main, instance.SelfRef);
            instance.SelfRef = BehaviourModule.NoRef;
        }
    }

    // The component changed (the Inspector, a script's world:set, a scene update): the values that differ go into self, and a change of `enabled` is on_enable or on_disable.
    private void Refresh(Instance instance, byte* data)
    {
        ComponentInfo info = instance.Watched.Info;
        byte[] last = instance.Last ?? [];
        bool first = instance.Last is null;
        bool enabled = instance.Enabled;
        bool changedEnabled = false;
        State* L = instance.Thread;
        int top = Lua.Gettop(L);
        try
        {
            Stack.Reserve(L, 6);
            foreach (FieldDef field in info.Fields)
            {
                int size = field.Kind.SizeOf();
                bool same = !first && last.Length >= field.Offset + size && new ReadOnlySpan<byte>(data + field.Offset, size).SequenceEqual(new ReadOnlySpan<byte>(last, field.Offset, size));
                if (same)
                {
                    continue;
                }

                if (field.Name == BehaviourModules.EnabledField)
                {
                    bool now = *(data + field.Offset) != 0;
                    changedEnabled = !first && now != instance.Enabled;
                    enabled = now;
                    continue;
                }

                if (instance.SelfRef == BehaviourModule.NoRef)
                {
                    continue;
                }

                _ = Stack.RawGetI(L, Lua.Registryindex, instance.SelfRef);
                _vm.PushValue(L, FieldAccess.Read(data, field));
                RawSetField(L, field.Name);
                Lua.Settop(L, top);
            }
        }
        finally
        {
            Lua.Settop(L, top);
        }

        instance.Last = new ReadOnlySpan<byte>(data, info.Size).ToArray();
        if (first)
        {
            instance.Enabled = enabled;
        }
        else if (changedEnabled)
        {
            SetEnabled(instance, enabled);
        }
    }

    private void SetEnabled(Instance instance, bool enabled)
    {
        if (instance.Dead || instance.Enabled == enabled)
        {
            return;
        }

        instance.Enabled = enabled;
        CallEnabled(instance);
    }

    private void SetSelf(Instance instance, string name, in Value value)
    {
        State* L = instance.Thread;
        int top = Lua.Gettop(L);
        try
        {
            Stack.Reserve(L, 4);
            _ = Stack.RawGetI(L, Lua.Registryindex, instance.SelfRef);
            _vm.PushValue(L, value);
            RawSetField(L, name);
        }
        finally
        {
            Lua.Settop(L, top);
        }
    }

    private static void RawSetField(State* L, string name)
    {
        fixed (byte* key = Utf8.ToZeroTerminated(name))
        {
            Lua.Rawsetfield(L, -2, key);
        }
    }

    // ---- The Luau API ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Attaches <paramref name="module"/> to the entity, with the given property values over its defaults, and returns the instance: null where the world holds changes back (inside an iteration, a system or an observer), when the instance is made after it.</summary>
    internal Instance? Add(Entity entity, BehaviourModule module, IReadOnlyList<(string Name, Value Value)> properties)
    {
        if (_closed)
        {
            throw new ValueException("the behaviours of this world have ended");
        }

        if (_world.ChangeProblem(entity) is { } problem)
        {
            throw new ValueException(problem);
        }

        Flush();
        Entity component = ComponentOf(module);
        if (_world.Has(entity, component))
        {
            throw new ValueException($"entity {entity.Id} has {module.Path} already");
        }

        ComponentInfo info = _world.GetComponentInfo(component)!;
        byte[] data = module.DefaultsFor(info);
        fixed (byte* bytes = data)
        {
            foreach ((string name, Value value) in properties)
            {
                FieldDef field = info.FindField(name) is { } found && name != BehaviourModules.EnabledField
                    ? found
                    : throw new ValueException($"{module.Path} has no property '{name}'");
                try
                {
                    FieldAccess.Write(bytes, field, value);
                }
                catch (ValueException e)
                {
                    throw new ValueException($"{module.Path}: {name}: {e.Message}");
                }
            }

            _world.SetPointer(entity, component, info.Size, bytes);
        }

        Flush();
        Create(entity, component); // a flush that is going on (this is called from an on_awake or on_enable) does it only later
        return _instances.GetValueOrDefault(new Key(entity.Id, component.Id));
    }

    /// <summary>The live instance of the module on the entity, or null.</summary>
    internal Instance? Find(Entity entity, BehaviourModule module)
    {
        Flush();
        Entity component = FindComponent(module);
        return component.IsNull ? null : _instances.GetValueOrDefault(new Key(entity.Id, component.Id));
    }

    internal void Remove(Entity entity, BehaviourModule module)
    {
        Flush();
        Entity component = FindComponent(module);
        if (!component.IsNull && _world.IsAlive(entity) && _world.Has(entity, component))
        {
            _world.Remove(entity, component);
        }
    }

    internal void SetEnabled(Entity entity, BehaviourModule module, bool enabled)
    {
        Flush();
        Entity component = FindComponent(module);
        if (component.IsNull || !_world.IsAlive(entity) || !_world.Has(entity, component))
        {
            throw new ValueException($"entity {entity.Id} has no {module.Path}");
        }

        ComponentInfo info = _world.GetComponentInfo(component)!;
        byte* data = _world.GetPointer(entity, component);
        *(data + info.FindField(BehaviourModules.EnabledField)!.Offset) = enabled ? (byte)1 : (byte)0;
        _world.Modified(entity, component);
    }

    /// <summary>Pushes the instance's <c>self</c> on the stack of <paramref name="L"/>.</summary>
    internal static void PushSelf(State* L, Instance instance) => _ = Stack.RawGetI(L, Lua.Registryindex, instance.SelfRef);

    // ---- Calling ---------------------------------------------------------------------------------------------------------------------------------------

    private void EnsureStarted(Instance instance)
    {
        if (instance.Started || instance.Dead || instance.Failed)
        {
            return;
        }

        instance.Started = true;
        if (instance.Module.Has(BehaviourCallback.Start))
        {
            Call(instance, BehaviourCallback.Start);
        }
    }

    // The callbacks with no arguments but self.
    private void Call(Instance instance, BehaviourCallback callback)
    {
        if (!instance.Module.Has(callback))
        {
            return;
        }

        Invoke(instance, callback, 0, 0, 0, default, default);
    }

    // mode: 0 = self only, 1 = self and dt, 2 = self and other, 3 = self, other, point and normal, 4 = self, other and a contact table (point, normal, speed, surface),
    // 5 = self, the input table and dt.
    private bool Invoke(Instance instance, BehaviourCallback callback, int mode, float dt, ulong other, Vector3 point, Vector3 normal, float speed = 0, string? surface = null, ScriptRecord? input = null)
    {
        State* L = instance.Thread;
        int top = Lua.Gettop(L);
        ScriptOwner owner = instance.Module.Owner;
        long start = owner.HasFrameLimit ? Stopwatch.GetTimestamp() : 0;
        try
        {
            if (!Stack.Reserve(L, 8))
            {
                throw new ScriptException(ScriptErrorKind.Runtime, "the stack is full");
            }

            _ = Stack.RawGetI(L, Lua.Registryindex, instance.Module.FunctionRef(callback));
            _ = Stack.RawGetI(L, Lua.Registryindex, instance.SelfRef);
            int arguments = 1;
            switch (mode)
            {
                case 1:
                    Lua.Pushnumber(L, dt);
                    arguments = 2;
                    break;
                case 2:
                    Lua.Pushnumber(L, other);
                    arguments = 2;
                    break;
                case 3:
                    Lua.Pushnumber(L, other);
                    Lua.Pushvector(L, point.X, point.Y, point.Z);
                    Lua.Pushvector(L, normal.X, normal.Y, normal.Z);
                    arguments = 4;
                    break;
                case 4:
                    Lua.Pushnumber(L, other);
                    Lua.Createtable(L, 0, 4);
                    Lua.Pushvector(L, point.X, point.Y, point.Z);
                    RawSetField(L, "point");
                    Lua.Pushvector(L, normal.X, normal.Y, normal.Z);
                    RawSetField(L, "normal");
                    Lua.Pushnumber(L, speed);
                    RawSetField(L, "speed");
                    Stack.PushString(L, surface ?? "");
                    RawSetField(L, "surface");
                    arguments = 3;
                    break;
                case 5:
                    _vm.PushValue(L, Value.Table(input!));
                    Lua.Pushnumber(L, dt);
                    arguments = 3;
                    break;
                default:
                    break;
            }

            LuauVm.ThrowIfFailed(Lua.ProtectedCall(L, arguments, 0, owner.TimeBudgetMilliseconds), L);
            return true;
        }
        catch (ScriptException failure)
        {
            instance.Failed = true;
            string name = _world.IsAlive(instance.Entity) ? _world.GetName(instance.Entity) ?? "" : "";
            Log.Error("Script:" + instance.Module.Owner.Id, $"{instance.Module.Path} on entity {(name.Length > 0 ? $"'{name}' " : "")}(#{instance.Entity.Id & 0xFFFFFFFF}) failed in {BehaviourModules.NameOf(callback)} and is disabled until its module is reloaded: {failure.Message}");
            return false;
        }
        finally
        {
            Lua.Settop(L, top);
            if (start != 0)
            {
                owner.CountInFrame(_world.Frame, start);
            }
        }
    }

    private static bool Runs(Instance instance) => !instance.Dead && !instance.Failed && instance.Enabled;

    // The lists the phases walk: only the instances whose module has the callback, in the order of entity and then of when the behaviour was added.
    private void Rebuild()
    {
        if (!_dirty)
        {
            return;
        }

        _dirty = false;
        _all.RemoveAll(static i => i.Dead);
        _all.Sort(static (a, b) => a.Entity.Id != b.Entity.Id ? a.Entity.Id.CompareTo(b.Entity.Id) : a.Sequence.CompareTo(b.Sequence));
        _fixed.Clear();
        _update.Clear();
        _late.Clear();
        foreach (Instance instance in _all)
        {
            if (instance.Module.Has(BehaviourCallback.FixedUpdate))
            {
                _fixed.Add(instance);
            }

            if (instance.Module.Has(BehaviourCallback.Update))
            {
                _update.Add(instance);
            }

            if (instance.Module.Has(BehaviourCallback.LateUpdate))
            {
                _late.Add(instance);
            }
        }
    }

    // on_start for the instances that have not had it: before any on_update of the frame.
    private void StartPending()
    {
        if (_unstarted.Count == 0)
        {
            return;
        }

        int left = 0;
        for (int i = 0; i < _unstarted.Count; i++) // an on_start may add to the list
        {
            Instance instance = _unstarted[i];
            if (Runs(instance))
            {
                EnsureStarted(instance);
            }
            else if (!instance.Dead && !instance.Started)
            {
                _unstarted[left++] = instance;
            }
        }

        _unstarted.RemoveRange(left, _unstarted.Count - left);
    }

    /// <summary>
    /// Calls <c>on_fixed_update(self, dt)</c> of every enabled instance that has it: once per physics step, before the step (the session connects it to <see cref="Weft.Reflection.Signal{T}"/> <c>Stepping</c>).
    /// </summary>
    /// <param name="dt">The length of the step in seconds.</param>
    public void FixedUpdate(float dt)
    {
        if (_closed)
        {
            return;
        }

        using ProfilerZone zone = Profiler.Zone(s_fixedUpdateZone);
        Flush();
        Rebuild();
        for (int i = 0; i < _fixed.Count; i++)
        {
            Instance instance = _fixed[i];
            if (Runs(instance) && instance.Module.Owner.HasTimeInFrame(_world.Frame))
            {
                EnsureStarted(instance);
                if (Runs(instance))
                {
                    _ = Invoke(instance, BehaviourCallback.FixedUpdate, 1, dt, 0, default, default);
                }
            }
        }
    }

    private static readonly ProfilerSite s_fixedUpdateZone = Profiler.Site("Behaviours on_fixed_update");

    private void RunUpdate(float dt)
    {
        if (_closed)
        {
            return;
        }

        Flush();
        Rebuild();
        StartPending();
        Rebuild();
        for (int i = 0; i < _update.Count; i++)
        {
            Instance instance = _update[i];
            if (Runs(instance) && instance.Module.Owner.HasTimeInFrame(_world.Frame))
            {
                EnsureStarted(instance);
                if (Runs(instance))
                {
                    _ = Invoke(instance, BehaviourCallback.Update, 1, dt, 0, default, default);
                }
            }
        }
    }

    private void RunLateUpdate(float dt)
    {
        if (_closed)
        {
            return;
        }

        Rebuild();
        bool ran = false;
        for (int i = 0; i < _late.Count; i++)
        {
            Instance instance = _late[i];
            if (Runs(instance) && instance.Module.Owner.HasTimeInFrame(_world.Frame))
            {
                EnsureStarted(instance);
                if (Runs(instance))
                {
                    _ = Invoke(instance, BehaviourCallback.LateUpdate, 1, dt, 0, default, default);
                    ran = true;
                }
            }
        }

        if (ran)
        {
            _world.PropagateTransforms();   // what on_late_update moved is in the transforms this frame is drawn with
        }
    }

    // ---- Prediction ----------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Whether an enabled behaviour of the entity has <c>on_net_tick</c>: such an entity is stepped by the server and predicted by its owner.</summary>
    public bool HasNetTick(Entity entity)
    {
        if (_closed)
        {
            return false;
        }

        Flush();
        if (_byEntity.TryGetValue(entity.Id, out List<Instance>? list))
        {
            foreach (Instance instance in list)
            {
                if (Runs(instance) && instance.Module.Has(BehaviourCallback.NetTick))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Calls <c>on_net_tick(self, input, dt)</c> of each enabled behaviour of the entity that has it, in the order they were added.</summary>
    public void NetTick(Entity entity, ScriptRecord input, float dt)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (_closed || !_byEntity.TryGetValue(entity.Id, out List<Instance>? list))
        {
            return;
        }

        foreach (Instance instance in list.ToArray())
        {
            if (Runs(instance) && instance.Module.Has(BehaviourCallback.NetTick))
            {
                EnsureStarted(instance);
                if (Runs(instance))
                {
                    _ = Invoke(instance, BehaviourCallback.NetTick, 5, dt, 0, default, default, input: input);
                }
            }
        }
    }

    // ---- Physics events ------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Two bodies started touching: <c>on_contact_began(self, other, point, normal)</c> and <c>on_collision_enter(self, other, contact)</c> on the behaviours of each entity (the normal points from <c>self</c> toward
    /// <c>other</c>). <paramref name="speed"/> is how fast they came together, and each surface is the other's material's surface name.
    /// </summary>
    public void ContactBegan(Entity first, Entity second, Double3 point, Vector3 normal, float speed = 0, string firstSurface = "", string secondSurface = "")
    {
        Vector3 at = (Vector3)point;
        Dispatch(first, second, BehaviourCallback.ContactBegan, 3, BehaviourCallback.CollisionEnter, 4, at, normal, speed, secondSurface);
        Dispatch(second, first, BehaviourCallback.ContactBegan, 3, BehaviourCallback.CollisionEnter, 4, at, -normal, speed, firstSurface);
    }

    /// <summary>Two bodies stopped touching: <c>on_contact_ended(self, other)</c> and <c>on_collision_exit(self, other)</c> on the behaviours of each entity.</summary>
    public void ContactEnded(Entity first, Entity second)
    {
        Dispatch(first, second, BehaviourCallback.ContactEnded, 2, BehaviourCallback.CollisionExit, 2, default, default, 0, null);
        Dispatch(second, first, BehaviourCallback.ContactEnded, 2, BehaviourCallback.CollisionExit, 2, default, default, 0, null);
    }

    /// <summary>A body came into a sensor: <c>on_sensor_entered(self, other)</c> and <c>on_trigger_enter(self, other)</c> on the behaviours of the sensor's entity and of the body's.</summary>
    public void SensorEntered(Entity sensor, Entity other)
    {
        Dispatch(sensor, other, BehaviourCallback.SensorEntered, 2, BehaviourCallback.TriggerEnter, 2, default, default, 0, null);
        Dispatch(other, sensor, BehaviourCallback.SensorEntered, 2, BehaviourCallback.TriggerEnter, 2, default, default, 0, null);
    }

    /// <summary>A body left a sensor: <c>on_sensor_exited(self, other)</c> and <c>on_trigger_exit(self, other)</c> on the behaviours of the sensor's entity and of the body's.</summary>
    public void SensorExited(Entity sensor, Entity other)
    {
        Dispatch(sensor, other, BehaviourCallback.SensorExited, 2, BehaviourCallback.TriggerExit, 2, default, default, 0, null);
        Dispatch(other, sensor, BehaviourCallback.SensorExited, 2, BehaviourCallback.TriggerExit, 2, default, default, 0, null);
    }

    // Calls the two callbacks (the older name, and the one with the contact table) of each behaviour of `self` that has them.
    private void Dispatch(Entity self, Entity other, BehaviourCallback first, int firstMode, BehaviourCallback second, int secondMode, Vector3 point, Vector3 normal, float speed, string? surface)
    {
        if (_closed)
        {
            return;
        }

        Flush();
        if (!_byEntity.TryGetValue(self.Id, out List<Instance>? list))
        {
            return;
        }

        // A callback can remove itself or a neighbour, which shifts the live list: the recipients are copied first (into a pooled array: dispatch can be re-entered from a callback), and the ones that died meanwhile are skipped.
        int count = list.Count;
        Instance[] snapshot = ArrayPool<Instance>.Shared.Rent(count);
        try
        {
            list.CopyTo(snapshot, 0);
            for (int i = 0; i < count; i++)
            {
                Instance instance = snapshot[i];
                if (Runs(instance) && (instance.Module.Has(first) || instance.Module.Has(second)))
                {
                    EnsureStarted(instance);
                    if (Runs(instance) && instance.Module.Has(first))
                    {
                        _ = Invoke(instance, first, firstMode, 0, other.Id, point, normal, speed, surface);
                    }

                    if (Runs(instance) && instance.Module.Has(second))
                    {
                        _ = Invoke(instance, second, secondMode, 0, other.Id, point, normal, speed, surface);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<Instance>.Shared.Return(snapshot, clearArray: true);
        }
    }

    // ---- Ending ------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Ends every behaviour: each instance that is alive gets <c>on_disable</c> (when enabled) and <c>on_destroy</c>, and nothing runs after. The session calls it when the game ends, while the VM and the world are still there.
    /// </summary>
    public void Shutdown()
    {
        if (_closed)
        {
            return;
        }

        // What waits for its on_awake is not made any more: the session may be ending because it could not start.
        _pending.Clear();
        foreach (Instance instance in new List<Instance>(_all))
        {
            Destroy(instance, callbacks: true);
        }

        _closed = true;
    }

    /// <summary>Ends the behaviours (<see cref="Shutdown"/>) and lets go of the world.</summary>
    public void Dispose()
    {
        Shutdown();
        _vm.Behaviours.Changed -= OnModuleChanged;
        _vm.Behaviours.FileChanged -= RetryFailed;
        if (!_world.IsDestroyed)
        {
            _world.BehaviourComponentDefined -= OnComponentDefined;
            _world.BehaviourComponentReplacing -= OnComponentReplacing;
            _world.BehaviourComponentReplaced -= OnComponentReplaced;
            foreach (Watched watched in _watched.Values)
            {
                DropObservers(watched);
            }

            foreach (Entity task in _tasks)
            {
                if (_world.IsAlive(task))
                {
                    _world.Destroy(task);
                }
            }
        }

        _watched.Clear();
        _vm.SetHost(_world, null);
    }
}
