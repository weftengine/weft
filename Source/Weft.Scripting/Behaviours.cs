using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Interop;
using Weft.Native.Luau;
using Weft.Reflection;
using LuaType = Weft.Native.Luau.Type;

namespace Weft.Scripting;

/// <summary>What a behaviour module can define: the functions the engine calls on an instance.</summary>
public enum BehaviourCallback
{
    /// <summary><c>on_awake(self)</c>: once, when the instance is made.</summary>
    Awake,

    /// <summary><c>on_enable(self)</c>: the instance is enabled (and right after <c>on_awake</c> when it starts enabled).</summary>
    Enable,

    /// <summary><c>on_disable(self)</c>: the instance is disabled, or about to be destroyed while enabled.</summary>
    Disable,

    /// <summary><c>on_start(self)</c>: once, before the first <c>on_fixed_update</c> or <c>on_update</c> the instance gets.</summary>
    Start,

    /// <summary><c>on_fixed_update(self, dt)</c>: at the physics step rate, before each step.</summary>
    FixedUpdate,

    /// <summary><c>on_update(self, dt)</c>: every frame.</summary>
    Update,

    /// <summary><c>on_late_update(self, dt)</c>: every frame, after every <c>on_update</c> and the world transforms.</summary>
    LateUpdate,

    /// <summary><c>on_destroy(self)</c>: the entity is destroyed, the behaviour removed, or the game ended.</summary>
    Destroy,

    /// <summary><c>on_contact_began(self, other, point, normal)</c>.</summary>
    ContactBegan,

    /// <summary><c>on_contact_ended(self, other)</c>.</summary>
    ContactEnded,

    /// <summary><c>on_sensor_entered(self, other)</c>.</summary>
    SensorEntered,

    /// <summary><c>on_sensor_exited(self, other)</c>.</summary>
    SensorExited,

    /// <summary><c>on_collision_enter(self, other, contact)</c>: <c>contact</c> is a table with <c>point</c>, <c>normal</c>, <c>speed</c> and <c>surface</c>.</summary>
    CollisionEnter,

    /// <summary><c>on_collision_exit(self, other)</c>.</summary>
    CollisionExit,

    /// <summary><c>on_trigger_enter(self, other)</c>.</summary>
    TriggerEnter,

    /// <summary><c>on_trigger_exit(self, other)</c>.</summary>
    TriggerExit,

    /// <summary><c>on_net_tick(self, input, dt)</c>: one tick of replication for an entity, on the server with its owner's input and on the owning client as prediction.</summary>
    NetTick,
}

/// <summary>One property of a behaviour module: what <c>Module.properties</c> declares.</summary>
/// <param name="Name">The property's name: the field of the component and the field of <c>self</c>.</param>
/// <param name="Kind">How it is stored (and saved in scenes): a number is <see cref="FieldKind.Float32"/>, a boolean <see cref="FieldKind.Bool"/>, a vector or a colour <see cref="FieldKind.Vector3"/>.</param>
/// <param name="Default">The value a new behaviour starts with.</param>
/// <param name="Meta">What the Inspector shows besides the value (range, step, category, a colour picker), or null.</param>
/// <param name="AssetType">For <see cref="FieldKind.AssetRef"/>: the kind of asset (<c>model</c>).</param>
/// <remarks>Whether replication sends the property is in <c>Meta.Replicated</c> (what a component field carries its hints in).</remarks>
public sealed record BehaviourProperty(string Name, FieldKind Kind, Value Default, InspectorMeta? Meta, string? AssetType);

/// <summary>
/// A script module that is a behaviour: a table with <c>properties</c> and callbacks (see <c>docs/manual/scripting/behaviours.md</c>), as the VM loaded it. Read again when its file is reloaded.
/// </summary>
public sealed unsafe class BehaviourModule
{
    internal const int NoRef = int.MinValue;

    private readonly int[] _functions = new int[BehaviourModules.CallbackCount];

    internal BehaviourModule(string path, ScriptOwner owner)
    {
        Path = path;
        Owner = owner;
        Array.Fill(_functions, NoRef);
    }

    /// <summary>The module's file, as a virtual path (<c>res://scripts/spinner.luau</c>).</summary>
    public string Path { get; }

    /// <summary>Whose code the module is: its calls get this owner's time budget and memory limit.</summary>
    public ScriptOwner Owner { get; }

    /// <summary>The properties the module declares, by name. They are the fields of its component, and of <c>self</c>.</summary>
    public IReadOnlyList<BehaviourProperty> Properties { get; internal set; } = [];

    /// <summary>The plain values of <c>properties</c> that are not saved or edited (strings): copied into <c>self</c> as they are.</summary>
    public IReadOnlyDictionary<string, Value> Constants { get; internal set; } = new Dictionary<string, Value>();

    /// <summary>The name its component has when nothing else has it (<c>Spinner</c> for <c>spinner.luau</c>).</summary>
    public string BaseName => BehaviourModules.ComponentNameOf(Path, 0);

    /// <summary>Whether the module defines the callback.</summary>
    public bool Has(BehaviourCallback callback) => _functions[(int)callback] != NoRef;

    internal int FunctionRef(BehaviourCallback callback) => _functions[(int)callback];

    internal void SetFunction(BehaviourCallback callback, int reference) => _functions[(int)callback] = reference;

    /// <summary>The registry slot of the module's table.</summary>
    internal int TableRef { get; set; } = NoRef;

    /// <summary>Raised work counter: how many times the module was read (loaded or reloaded).</summary>
    public int Revision { get; internal set; }

    /// <summary>The component layout of the module's properties plus <c>enabled</c>: names, kinds and offsets, with the hints an inspector shows.</summary>
    public ComponentInfo Layout(string componentName, string? reference = null) =>
        World.LayOut(componentName, FieldsOf(), MetaOf(), AssetTypesOf(), reference ?? Path);

    internal List<(string Name, FieldKind Kind)> FieldsOf()
    {
        var fields = new List<(string Name, FieldKind Kind)> { (BehaviourModules.EnabledField, FieldKind.Bool) };
        foreach (BehaviourProperty property in Properties)
        {
            fields.Add((property.Name, property.Kind));
        }

        return fields;
    }

    internal Dictionary<string, InspectorMeta> MetaOf()
    {
        var meta = new Dictionary<string, InspectorMeta>(StringComparer.Ordinal);
        foreach (BehaviourProperty property in Properties)
        {
            if (property.Meta is not null)
            {
                meta[property.Name] = property.Meta;
            }
        }

        return meta;
    }

    internal Dictionary<string, string> AssetTypesOf()
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (BehaviourProperty property in Properties)
        {
            if (property.AssetType is not null)
            {
                types[property.Name] = property.AssetType;
            }
        }

        return types;
    }

    /// <summary>The memory of a component of <paramref name="layout"/> holding the module's default values and enabled.</summary>
    public byte[] DefaultsFor(ComponentInfo layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        byte[] data = new byte[Math.Max(layout.Size, 1)];
        fixed (byte* bytes = data)
        {
            FieldAccess.Write(bytes, layout.FindField(BehaviourModules.EnabledField)!, Value.Bool(true));
            foreach (BehaviourProperty property in Properties)
            {
                if (layout.FindField(property.Name) is { } field && !property.Default.IsNil)
                {
                    FieldAccess.Write(bytes, field, property.Default);
                }
            }
        }

        return data;
    }
}

/// <summary>
/// The behaviour modules of one VM: loads a module file, reads its <c>properties</c> and callbacks, and makes the component that holds its saved state in a world (<see cref="Define"/>). The runtime (<see cref="BehaviourHost"/>)
/// and an editor use it alike; an editor only defines components (nothing runs).
/// </summary>
public sealed unsafe class BehaviourModules
{
    /// <summary>The component field that says whether the behaviour is enabled.</summary>
    public const string EnabledField = "enabled";

    internal const int CallbackCount = 17;

    private static readonly string[] s_names =
    [
        "on_awake", "on_enable", "on_disable", "on_start", "on_fixed_update", "on_update", "on_late_update", "on_destroy",
        "on_contact_began", "on_contact_ended", "on_sensor_entered", "on_sensor_exited",
        "on_collision_enter", "on_collision_exit", "on_trigger_enter", "on_trigger_exit", "on_net_tick",
    ];

    private static readonly HashSet<string> s_reserved = new(StringComparer.Ordinal) { EnabledField, "entity", "world" };

    private readonly LuauVm _vm;
    private readonly Dictionary<string, BehaviourModule> _modules = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, BehaviourModule> _byTable = []; // the address of a module's table, which TableRef keeps alive

    /// <summary>
    /// True for the modules of a VM that only reads declarations (an editing session's): it has no world, physics, audio, UI or saves, so a module's top-level code that uses one fails to read, with a message that
    /// says to move it into a callback.
    /// </summary>
    public bool Bare { get; set; }

    internal BehaviourModules(LuauVm vm)
    {
        _vm = vm;
        vm.ModuleReloaded += OnModuleReloaded;
    }

    /// <summary>Raised after a loaded module's file was reloaded and its functions and properties were read again.</summary>
    public event Action<BehaviourModule>? Changed;

    // Raised when a script file changed that is not a behaviour module which was read: one that could not be loaded may load now.
    internal event Action? FileChanged;

    internal void NotifyFileChanged() => FileChanged?.Invoke();

    /// <summary>The name of a callback as a script writes it (<c>on_update</c>).</summary>
    public static string NameOf(BehaviourCallback callback) => s_names[(int)callback];

    /// <summary>The callbacks of a behaviour module, in the order of one instance's life.</summary>
    public static IReadOnlyList<string> CallbackNames => s_names;

    /// <summary>The modules loaded so far.</summary>
    public IReadOnlyCollection<BehaviourModule> Loaded => _modules.Values;

    /// <summary>The module of <paramref name="path"/> if it is loaded, else null.</summary>
    public BehaviourModule? Find(string path) => _modules.GetValueOrDefault(ModuleResolver.Normalize(path));

    /// <summary>
    /// Loads the module file at <paramref name="path"/> (the same module a <c>require</c> of it gets) and reads what it declares. Loaded once; <see cref="Changed"/> says when its file was reloaded.
    /// </summary>
    /// <exception cref="ScriptException">The file is missing, fails to run, or does not return a table.</exception>
    public BehaviourModule Load(string path)
    {
        string key = ModuleResolver.Normalize(path);
        if (_modules.TryGetValue(key, out BehaviourModule? known))
        {
            return known;
        }

        var module = new BehaviourModule(key, _vm.OwnerOfPath(key));
        Read(module);
        _modules[key] = module;
        return module;
    }

    /// <summary>The path of the module a table is (the table <c>require</c> returned), or null when it is not a module the VM has loaded.</summary>
    internal string? PathOfTable(State* L, int index)
    {
        int table = Lua.Absindex(L, index);
        if (_byTable.TryGetValue((nint)Lua.Topointer(L, table), out BehaviourModule? known))
        {
            return known.Path;
        }

        Stack.Reserve(L, 6);
        fixed (byte* name = "weft.modules\0"u8)
        {
            if (Lua.Rawgetfield(L, Lua.Registryindex, name) != (int)LuaType.Ttable)
            {
                Lua.Settop(L, -2);
                return null;
            }
        }

        string? found = null;
        int cache = Lua.Gettop(L);
        for (int iterator = 0; (iterator = Lua.Rawiter(L, cache, iterator)) >= 0;)
        {
            try
            {
                if (found is null && Stack.Is(L, -2, LuaType.Tstring) && Lua.Rawequal(L, -1, table) != 0)
                {
                    found = Stack.ReadString(L, -2);
                }
            }
            finally
            {
                Lua.Settop(L, -3);
            }
        }

        Lua.Settop(L, -2);
        return found;
    }

    // Runs (or finds) the module and reads its callbacks and properties into `module`. A failure leaves what it had.
    private void Read(BehaviourModule module)
    {
        LuauVm vm = _vm;
        State* thread = vm.NewThread(module.Owner, out int threadRef);
        var functions = new int[CallbackCount];
        Array.Fill(functions, BehaviourModule.NoRef);
        bool taken = false;
        try
        {
            Stack.Reserve(thread, 12);
            try
            {
                vm.PushModuleAt(thread, module.Path);
            }
            catch (ScriptException e) when (Bare && e.Kind == ScriptErrorKind.Runtime)
            {
                throw new ScriptException(ScriptErrorKind.Runtime, $"{module.Path}: {e.Message}\nThe top-level code of a behaviour module runs in the editor without a world: move it into on_awake (or another callback).");
            }

            if (!Stack.Is(thread, -1, LuaType.Ttable))
            {
                throw new ScriptException(ScriptErrorKind.Runtime, $"{module.Path} is a behaviour module: it must return a table, it returned a {Stack.TypeName(thread, -1)}");
            }

            int table = Lua.Gettop(thread);
            for (int i = 0; i < CallbackCount; i++)
            {
                int type = ReadField(thread, table, s_names[i]);
                if (type == (int)LuaType.Tfunction)
                {
                    functions[i] = Lua.Ref(thread, -1);
                }
                else if (type != (int)LuaType.Tnil)
                {
                    throw new ScriptException(ScriptErrorKind.Runtime, $"{module.Path}: {s_names[i]} must be a function, it is a {Stack.TypeName(thread, -1)}");
                }

                Lua.Settop(thread, table);
            }

            (List<BehaviourProperty> properties, Dictionary<string, Value> constants) = ReadProperties(thread, table, module.Path);

            // Everything was read: take over.
            for (int i = 0; i < CallbackCount; i++)
            {
                if (module.FunctionRef((BehaviourCallback)i) != BehaviourModule.NoRef)
                {
                    _ = Lua.Unref(vm.Main, module.FunctionRef((BehaviourCallback)i));
                }

                module.SetFunction((BehaviourCallback)i, functions[i]);
            }

            if (module.TableRef != BehaviourModule.NoRef)
            {
                _ = Stack.RawGetI(thread, Lua.Registryindex, module.TableRef);
                _ = _byTable.Remove((nint)Lua.Topointer(thread, -1));
                Lua.Settop(thread, table);
                _ = Lua.Unref(vm.Main, module.TableRef);
            }

            Lua.Pushvalue(thread, table);
            module.TableRef = Lua.Ref(thread, -1);
            _byTable[(nint)Lua.Topointer(thread, table)] = module;
            module.Properties = properties;
            module.Constants = constants;
            module.Revision++;
            taken = true;
        }
        finally
        {
            if (!taken)
            {
                // A callback or the properties were not valid: the references taken so far are not the module's.
                foreach (int reference in functions)
                {
                    if (reference != BehaviourModule.NoRef)
                    {
                        _ = Lua.Unref(vm.Main, reference);
                    }
                }
            }

            _ = Lua.Unref(vm.Main, threadRef);
        }
    }

    private (List<BehaviourProperty> Properties, Dictionary<string, Value> Constants) ReadProperties(State* L, int table, string path)
    {
        var properties = new List<BehaviourProperty>();
        var constants = new Dictionary<string, Value>(StringComparer.Ordinal);
        fixed (byte* field = "properties\0"u8)
        {
            int type = Lua.Rawgetfield(L, table, field);
            if (type == (int)LuaType.Tnil)
            {
                Lua.Settop(L, -2);
                return (properties, constants);
            }

            if (type != (int)LuaType.Ttable)
            {
                string got = Stack.TypeName(L, -1);
                Lua.Settop(L, -2);
                throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: properties must be a table of name = default value, it is a {got}");
            }
        }

        int declared = Lua.Gettop(L);
        var entries = new List<(string Name, int Reference)>();
        try
        {
            for (int iterator = 0; (iterator = Lua.Rawiter(L, declared, iterator)) >= 0;)
            {
                try
                {
                    if (!Stack.Is(L, -2, LuaType.Tstring))
                    {
                        throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: the properties are named by strings");
                    }

                    string name = Stack.ReadString(L, -2);
                    if (s_reserved.Contains(name))
                    {
                        throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: '{name}' is not a property name: self has it already ({string.Join(", ", s_reserved.Order(StringComparer.Ordinal))} are reserved)");
                    }

                    if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_') || !name.All(static c => char.IsLetterOrDigit(c) || c == '_'))
                    {
                        throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: '{name}' is not a property name (letters, digits and _, not starting with a digit)");
                    }

                    Lua.Pushvalue(L, -1);
                    entries.Add((name, Lua.Ref(L, -1)));
                    Lua.Settop(L, -2);
                }
                finally
                {
                    Lua.Settop(L, -3);
                }
            }

            // In name order, so that the same module always gives the same component.
            entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach ((string name, int reference) in entries)
            {
                int mark = Lua.Gettop(L);
                _ = Stack.RawGetI(L, Lua.Registryindex, reference);
                ReadProperty(L, name, path, properties, constants);
                Lua.Settop(L, mark);
            }
        }
        finally
        {
            foreach ((string _, int reference) in entries)
            {
                _ = Lua.Unref(_vm.Main, reference);
            }

            Lua.Settop(L, declared - 1);
        }

        return (properties, constants);
    }

    // The value at the top is what the module declares for `name`: a default value, or a table { type = "...", default = ..., min = ..., max = ..., step = ..., category = ..., asset = "...", read_only = ..., hidden = ... }.
    private void ReadProperty(State* L, string name, string path, List<BehaviourProperty> properties, Dictionary<string, Value> constants)
    {
        int top = Lua.Gettop(L);
        LuaType luaType = (LuaType)Lua.Type(L, top);
        string? typeName = null;
        string? assetType = null;
        string? category = null;
        double min = double.NaN;
        double max = double.NaN;
        double step = double.NaN;
        bool hidden = false;
        bool readOnly = false;
        bool replicated = false;
        int defaultAt = top;
        bool hasDefault = true;

        if (luaType == LuaType.Ttable)
        {
            // A table is a declaration. (A table default would be shared by every instance, so it is not one.)
            if (ReadField(L, top, "type") != (int)LuaType.Tstring)
            {
                throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: the property '{name}' is a table, so it must say its type: {{ type = \"number\" | \"int\" | \"bool\" | \"vector\" | \"color\" | \"entity\" | \"asset\", default = ... }}");
            }

            typeName = Stack.ReadString(L, -1);
            Lua.Settop(L, -2);
            for (int iterator = 0; (iterator = Lua.Rawiter(L, top, iterator)) >= 0;)
            {
                try
                {
                    string key = Stack.Is(L, -2, LuaType.Tstring) ? Stack.ReadString(L, -2) : "";
                    switch (key)
                    {
                        case "type":
                        case "default":
                            break;
                        case "min":
                            min = ReadNumber(L, path, name, key);
                            break;
                        case "max":
                            max = ReadNumber(L, path, name, key);
                            break;
                        case "step":
                            step = ReadNumber(L, path, name, key);
                            break;
                        case "category":
                            category = Stack.Is(L, -1, LuaType.Tstring) ? Stack.ReadString(L, -1) : throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: {name}.category must be a string");
                            break;
                        case "asset":
                            assetType = Stack.Is(L, -1, LuaType.Tstring) ? Stack.ReadString(L, -1) : throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: {name}.asset must be a string");
                            break;
                        case "hidden":
                            hidden = Lua.Toboolean(L, -1) != 0;
                            break;
                        case "read_only":
                            readOnly = Lua.Toboolean(L, -1) != 0;
                            break;
                        case "replicated":
                            replicated = Lua.Toboolean(L, -1) != 0;
                            break;
                        default:
                            throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: the property '{name}' has an unknown entry '{key}' (type, default, min, max, step, category, asset, hidden, read_only, replicated)");
                    }
                }
                finally
                {
                    Lua.Settop(L, -3);
                }
            }

            hasDefault = ReadField(L, top, "default") != (int)LuaType.Tnil;
            defaultAt = Lua.Gettop(L);
        }

        FieldKind kind;
        bool color = false;
        switch (typeName)
        {
            case null:
                switch (luaType)
                {
                    case LuaType.Tnumber:
                        kind = FieldKind.Float32;
                        break;
                    case LuaType.Tboolean:
                        kind = FieldKind.Bool;
                        break;
                    case LuaType.Tvector:
                        kind = FieldKind.Vector3;
                        break;
                    case LuaType.Tstring:
                        constants[name] = Value.String(Stack.ReadString(L, top));
                        return;
                    default:
                        throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: the property '{name}' is a {Stack.TypeName(L, top)}: a default is a number, a boolean, a vector or a string (declare anything else with a type)");
                }

                break;
            case "number":
            case "float":
                kind = FieldKind.Float32;
                break;
            case "int":
            case "integer":
                kind = FieldKind.Int32;
                break;
            case "bool":
            case "boolean":
                kind = FieldKind.Bool;
                break;
            case "vector":
            case "vec3":
                kind = FieldKind.Vector3;
                break;
            case "color":
            case "colour":
                kind = FieldKind.Vector3;
                color = true;
                break;
            case "entity":
                kind = FieldKind.Entity;
                break;
            case "asset":
                kind = FieldKind.AssetRef;
                if (assetType is null)
                {
                    throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: the property '{name}' is an asset: say which kind (asset = \"model\")");
                }

                break;
            case "string":
                if (hasDefault && Stack.Is(L, defaultAt, LuaType.Tstring))
                {
                    constants[name] = Value.String(Stack.ReadString(L, defaultAt));
                }

                return;
            default:
                throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: the property '{name}' has the type '{typeName}': number, int, bool, vector, color, entity, asset or string");
        }

        Value value = default;
        if (hasDefault)
        {
            try
            {
                value = _vm.ReadValue(L, defaultAt, TypeRef.Any);
                value = kind switch
                {
                    FieldKind.Float32 => Value.Float(value.ToDouble()),
                    FieldKind.Int32 => Value.Int(value.ToInt32()),
                    FieldKind.Bool => Value.Bool(value.ToBool()),
                    FieldKind.Vector3 => Value.Vector(value.ToVector3()),
                    FieldKind.Entity => Value.Entity(LuauVm.ReadEntity(L, defaultAt)),
                    _ => Value.Int(value.ToUInt32()),
                };
            }
            catch (ValueException e)
            {
                throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: the default of '{name}' is not a {typeName ?? kind.ToString()}: {e.Message}");
            }
        }

        bool any = !double.IsNaN(min) || !double.IsNaN(max) || !double.IsNaN(step) || category is not null || hidden || readOnly || color || replicated;
        properties.Add(new BehaviourProperty(name, kind, value, any ? new InspectorMeta(min, max, step, category, hidden, readOnly, color, replicated) : null, kind == FieldKind.AssetRef ? assetType : null));
    }

    private static int ReadField(State* L, int table, string field)
    {
        fixed (byte* key = Utf8.ToZeroTerminated(field))
        {
            return Lua.Rawgetfield(L, table, key);
        }
    }

    private static double ReadNumber(State* L, string path, string name, string key) =>
        Stack.Is(L, -1, LuaType.Tnumber) ? Lua.Tonumberx(L, -1, null) : throw new ScriptException(ScriptErrorKind.Runtime, $"{path}: {name}.{key} must be a number");

    private void OnModuleReloaded(string path)
    {
        if (!_modules.TryGetValue(path, out BehaviourModule? module))
        {
            NotifyFileChanged();
            return;
        }

        try
        {
            Read(module);
        }
        catch (ScriptException e)
        {
            // The module's own functions are the new ones already (the table was updated in place), but what they declare could not be read: the old functions and properties stay, and the callbacks that
            // referred to the old ones keep working as they were.
            Log.Error("Script:" + module.Owner.Id, $"{path}: reloaded, but not as a behaviour: {e.Message}");
            return;
        }

        Changed?.Invoke(module);
    }

    // ---- Components ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The name a module's component gets: the file's name in PascalCase (<c>door_opener.luau</c> is <c>DoorOpener</c>), with the package's id in front for a module of a package. <paramref name="attempt"/> 1 adds the folder, 2 and up a number.</summary>
    public static string ComponentNameOf(string path, int attempt)
    {
        string normalized = ModuleResolver.Normalize(path);
        string scheme = "";
        string rest = normalized;
        int colon = normalized.IndexOf("://", StringComparison.Ordinal);
        if (colon >= 0)
        {
            scheme = normalized[..colon];
            rest = normalized[(colon + 3)..];
        }

        string[] parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string file = parts.Length > 0 ? parts[^1] : "behaviour";
        if (file.EndsWith(".luau", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^".luau".Length];
        }

        var name = new StringBuilder();
        if (scheme == "mod" && parts.Length > 1)
        {
            name.Append(Pascal(parts[0]));
            parts = parts[1..];
        }

        if (file == "init" && parts.Length > 1)
        {
            file = parts[^2];   // a module that is a folder's init.luau is named after the folder
        }

        if (attempt >= 1 && parts.Length > 1)
        {
            name.Append(Pascal(parts[^2]));
        }

        name.Append(Pascal(file));
        if (attempt >= 2)
        {
            name.Append(attempt.ToString(CultureInfo.InvariantCulture));
        }

        string result = name.ToString();
        if (result.Length == 0 || !char.IsLetter(result[0]))
        {
            result = "Behaviour" + result;
        }

        return result is "Entity" or "Override" ? result + "Behaviour" : result;
    }

    private static string Pascal(string text)
    {
        var result = new StringBuilder();
        bool upper = true;
        foreach (char c in text)
        {
            if (!char.IsLetterOrDigit(c))
            {
                upper = true;
                continue;
            }

            _ = result.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }

        return result.ToString();
    }

    /// <summary>The module path a behaviour component's reference names (<c>res://x.luau|uid://…</c> is <c>res://x.luau</c>), through the world's asset database when it has one (a moved file is found by its UID).</summary>
    public static string PathOf(World world, ComponentInfo info)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(info);
        string text = info.Module ?? throw new ArgumentException("The component is not a behaviour.", nameof(info));
        if (Weft.Core.Assets.AssetRef.TryParse(text, out Weft.Core.Assets.AssetRef reference))
        {
            return world.Assets?.Resolve(reference) is { } resolved ? resolved : reference.Path;
        }

        return text;
    }

    /// <summary>The behaviour component a module has in the world, or null while it has none (<see cref="Define"/> makes it).</summary>
    public static Entity FindComponent(World world, BehaviourModule module)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(module);
        for (int attempt = 0; attempt < 100; attempt++)
        {
            Entity id = world.FindComponent(ComponentNameOf(module.Path, attempt));
            if (id.IsNull)
            {
                return default;
            }

            if (world.GetComponentInfo(id) is { IsBehaviour: true } info && PathOf(world, info) == module.Path)
            {
                return id;
            }
        }

        return default;
    }

    /// <summary>
    /// Makes the component that holds the saved state of the module's behaviours in <paramref name="world"/>, or makes the one it has match what the module declares now (a property added or removed is a
    /// new layout: <see cref="World.UpdateBehaviourComponent"/> moves the entities to it, giving the new properties their defaults).
    /// </summary>
    /// <returns>The component.</returns>
    public static Entity Define(World world, BehaviourModule module)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(module);

        // Its name: the file's, unless another module (or something else) has it in this world.
        string name = "";
        for (int attempt = 0; attempt < 100; attempt++)
        {
            name = ComponentNameOf(module.Path, attempt);
            Entity existing = world.FindComponent(name);
            if (existing.IsNull || (world.GetComponentInfo(existing) is { IsBehaviour: true } info && PathOf(world, info) == module.Path))
            {
                break;
            }
        }

        string reference = world.Assets is { } assets ? assets.RefOf(module.Path).ToString() : module.Path;
        ComponentInfo layout = module.Layout(name, reference);
        return world.UpdateBehaviourComponent(name, module.FieldsOf(), module.MetaOf(), module.AssetTypesOf(), reference, module.DefaultsFor(layout));
    }

    /// <summary>
    /// Makes every behaviour component the world has match its module as it is now: loads the module of each (a module that fails is logged and left as it is) and <see cref="Define"/>s it. What an editor does after a
    /// scene is opened (its components know their fields, not the hints an inspector shows) and after a module's file changed.
    /// </summary>
    /// <returns>How many components were looked at.</returns>
    public int Refresh(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        int count = 0;
        foreach (ComponentInfo info in world.Components.Where(static c => c.IsBehaviour).ToList())
        {
            count++;
            string path = PathOf(world, info);
            try
            {
                _ = Define(world, Load(path));
            }
            catch (ScriptException e)
            {
                Log.Error("Scripting", $"{path}: the behaviour {info.Name} cannot be read: {e.Message}");
            }
            catch (ValueException e)
            {
                Log.Error("Scripting", $"{path}: the behaviour {info.Name} cannot be read: {e.Message}");
            }
        }

        return count;
    }
}
