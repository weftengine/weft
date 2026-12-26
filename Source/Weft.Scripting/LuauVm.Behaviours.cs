using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Weft.Interop;
using Weft.Native.Luau;
using Weft.Reflection;
using EcsWorld = Weft.Ecs.World;
using LuaType = Weft.Native.Luau.Type;

namespace Weft.Scripting;

public sealed unsafe partial class LuauVm
{
    private BehaviourModules? _behaviours;
    private readonly ConditionalWeakTable<EcsWorld, BehaviourHost> _behaviourHosts = [];

    /// <summary>The script modules that are behaviours (<see cref="BehaviourModule"/>) in this VM: what an editor loads to show a module's properties, and the runtime to run it.</summary>
    public BehaviourModules Behaviours => _behaviours ??= new BehaviourModules(this);

    internal BehaviourHost? HostOf(EcsWorld world) => _behaviourHosts.TryGetValue(world, out BehaviourHost? host) ? host : null;

    internal void SetHost(EcsWorld world, BehaviourHost? host)
    {
        _ = _behaviourHosts.Remove(world);
        if (host is not null)
        {
            _behaviourHosts.Add(world, host);
        }
    }

    /// <summary>The owner a module of this path runs as (the package's, or the base game's).</summary>
    internal ScriptOwner OwnerOfPath(string path) => _options.OwnerOfModule?.Invoke(path) ?? BaseOwner;

    /// <summary>
    /// Pushes what the module file at <paramref name="path"/> returns, loading it as its own owner when it is not loaded yet. Used for what the engine attaches to entities, not for a script's
    /// <c>require</c>; the module is the same one a <c>require</c> of the file gets.
    /// </summary>
    internal void PushModuleAt(State* L, string path)
    {
        string normalized = ModuleResolver.Normalize(path);
        ScriptOwner owner = OwnerOfPath(normalized);
        if (_options.CanLoadModule is { } canLoad && !canLoad(owner, normalized))
        {
            throw new ValueException($"module '{normalized}' is not one that may be loaded");
        }

        if (!_resolver.IsInsideRoots(normalized))
        {
            throw new ScriptException(ScriptErrorKind.Runtime, $"module '{normalized}' is outside the folders scripts may load from");
        }

        if (!_options.Files.FileExists(normalized))
        {
            throw new ScriptException(ScriptErrorKind.Runtime, $"module not found: {normalized}");
        }

        PushRequired(L, new ResolvedModule(normalized, "@" + normalized, normalized, null));
    }

    // ---- The Luau API: world:add_behaviour and the rest ------------------------------------------------------------------------------------------------

    private const string ModuleType = "string | { [string]: any }";

    internal static void RegisterBehaviourNatives()
    {
        ScriptNatives.Register("World", "add_behaviour", &WorldAddBehaviourBody,
            $"function add_behaviour(self, entity: number, module: {ModuleType}, properties: {{ [string]: any }}?): {{ [string]: any }}");
        ScriptNatives.Register("World", "get_behaviour", &WorldGetBehaviourBody,
            $"function get_behaviour(self, entity: number, module: {ModuleType}): {{ [string]: any }}?");
        ScriptNatives.Register("World", "remove_behaviour", &WorldRemoveBehaviourBody,
            $"function remove_behaviour(self, entity: number, module: {ModuleType}): ()");
        ScriptNatives.Register("World", "set_behaviour_enabled", &WorldSetBehaviourEnabledBody,
            $"function set_behaviour_enabled(self, entity: number, module: {ModuleType}, enabled: boolean): ()");
    }

    private (EcsWorld World, BehaviourHost Host) BehaviourWorld(State* L)
    {
        EcsWorld world = GetWorld(L, 1);
        return (world, HostOf(world) ?? throw new ValueException("behaviours do not run in this world: they run while a game runs"));
    }

    // The module a script names: the path of its file, or the table require returned.
    private BehaviourModule BehaviourModuleArgument(State* L, int index)
    {
        string path;
        if (Stack.Is(L, index, LuaType.Tstring))
        {
            path = Stack.ReadString(L, index);
            if (!path.EndsWith(".luau", StringComparison.OrdinalIgnoreCase))
            {
                path += ".luau";
            }

            // As for require: a path does not reach what the caller could not load. (Who has the module's table was given it.)
            if (_options.CanLoadModule is { } canLoad && !canLoad(CallerOf(L), ModuleResolver.Normalize(path)))
            {
                throw new ValueException($"module '{path}' is not one that this script may load");
            }
        }
        else if (Stack.Is(L, index, LuaType.Ttable))
        {
            path = Behaviours.PathOfTable(L, index) ?? throw new ValueException("that table is not a module: pass the table a require of the behaviour's file returned, or its path");
        }
        else
        {
            throw new ValueException($"a behaviour is a module's path or the module (a table), got {Stack.TypeName(L, index)}");
        }

        try
        {
            return Behaviours.Load(path);
        }
        catch (ScriptException e)
        {
            throw new ValueException(e.Message);
        }
    }

    private static int WorldAddBehaviourBody(State* L)
    {
        LuauVm vm = VmOf(L);
        (EcsWorld _, BehaviourHost host) = vm.BehaviourWorld(L);
        Entity entity = ReadEntity(L, 2);
        BehaviourModule module = vm.BehaviourModuleArgument(L, 3);
        var properties = new List<(string Name, Value Value)>();
        if (Lua.Type(L, 4) > (int)LuaType.Tnil)
        {
            if (!Stack.Is(L, 4, LuaType.Ttable))
            {
                throw new ValueException($"the properties are a table of name = value, got {Stack.TypeName(L, 4)}");
            }

            Stack.Reserve(L, 4);
            for (int iterator = 0; (iterator = Lua.Rawiter(L, 4, iterator)) >= 0;)
            {
                try
                {
                    string name = Stack.Is(L, -2, LuaType.Tstring) ? Stack.ReadString(L, -2) : throw new ValueException("the properties are named by strings");
                    properties.Add((name, vm.ReadValue(L, -1, TypeRef.Any)));
                }
                finally
                {
                    Lua.Settop(L, -3);
                }
            }
        }

        BehaviourHost.Instance? instance = host.Add(entity, module, properties);
        if (instance is null || instance.SelfRef == BehaviourModule.NoRef)
        {
            Lua.Pushnil(L);
        }
        else
        {
            BehaviourHost.PushSelf(L, instance);
        }

        return 1;
    }

    private static int WorldGetBehaviourBody(State* L)
    {
        LuauVm vm = VmOf(L);
        (EcsWorld _, BehaviourHost host) = vm.BehaviourWorld(L);
        Entity entity = ReadEntity(L, 2);
        BehaviourModule module = vm.BehaviourModuleArgument(L, 3);
        if (host.Find(entity, module) is { } instance && instance.SelfRef != BehaviourModule.NoRef)
        {
            BehaviourHost.PushSelf(L, instance);
        }
        else
        {
            Lua.Pushnil(L);
        }

        return 1;
    }

    private static int WorldRemoveBehaviourBody(State* L)
    {
        LuauVm vm = VmOf(L);
        (EcsWorld _, BehaviourHost host) = vm.BehaviourWorld(L);
        host.Remove(ReadEntity(L, 2), vm.BehaviourModuleArgument(L, 3));
        return 0;
    }

    private static int WorldSetBehaviourEnabledBody(State* L)
    {
        LuauVm vm = VmOf(L);
        (EcsWorld _, BehaviourHost host) = vm.BehaviourWorld(L);
        if (!Stack.Is(L, 4, LuaType.Tboolean))
        {
            throw new ValueException($"enabled is true or false, got {Stack.TypeName(L, 4)}");
        }

        host.SetEnabled(ReadEntity(L, 2), vm.BehaviourModuleArgument(L, 3), Lua.Toboolean(L, 4) != 0);
        return 0;
    }
}
