using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using Weft.Core.Logging;
using Weft.Native.Luau;
using Weft.Reflection;
using LuaDebug = Weft.Native.Luau.Debug;
using LuaType = Weft.Native.Luau.Type;

namespace Weft.Scripting.Debugging;

public sealed unsafe partial class LuauDebugger
{
    private sealed class FrameData(int level, string name, SourceInfo? source, int line, bool native)
    {
        public int Level { get; } = level;

        public string Name { get; } = name;

        public SourceInfo? Source { get; } = source;

        public int Line { get; } = line;

        public bool Native { get; } = native;
    }

    private enum ContainerKind
    {
        Locals,
        Upvalues,
        Table,
        Object,
        Vector,
    }

    private enum KeyKind
    {
        None,
        String,
        Number,
        Other,
    }

    private sealed class Entry
    {
        public string Name { get; init; } = "";

        /// <summary>The number of a local or an upvalue.</summary>
        public int Index { get; init; }

        public KeyKind Key { get; init; }

        public string? KeyString { get; init; }

        public double KeyNumber { get; init; }

        public PropertyDef? Property { get; init; }

        /// <summary>For a table field whose key is not a string or a number: a registry reference to its value.</summary>
        public int ValueReference { get; init; } = Lua.Noref;

        /// <summary>For ordering a table's fields: arrays, other numbers, strings, the rest.</summary>
        public int Group { get; init; }
    }

    private sealed class Container(ContainerKind kind, int frame, int reference)
    {
        public ContainerKind Kind { get; } = kind;

        /// <summary>The frame (index in the stack) of locals and upvalues, or of the top frame for the evaluation of a value that is set.</summary>
        public int Frame { get; } = frame;

        /// <summary>A registry reference to the table or object (or the vector) the container is.</summary>
        public int Reference { get; } = reference;

        public List<Entry>? Entries { get; set; }

        public int IndexedCount { get; set; }
    }

    private const int MaximumFrames = 2000;
    private const int MaximumEntries = 20_000;

    private PauseState RequirePause() => _pause ?? throw new InvalidOperationException("The game is not stopped.");

    private void ReleaseContainers(PauseState pause)
    {
        foreach (Container container in pause.Containers.Values)
        {
            if (container.Reference != Lua.Noref)
            {
                _ = Lua.Unref(_main, container.Reference);
            }

            if (container.Entries is { } entries)
            {
                foreach (Entry entry in entries)
                {
                    if (entry.ValueReference != Lua.Noref)
                    {
                        _ = Lua.Unref(_main, entry.ValueReference);
                    }
                }
            }
        }

        pause.Containers.Clear();
    }

    // ---- The stack ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>The frames of the stopped code, innermost first. For a stop on an error, the engine functions at the top (<c>error</c> itself) are left out.</summary>
    public IReadOnlyList<DebugFrame> GetStack()
    {
        PauseState pause = RequirePause();
        List<FrameData> frames = FramesOf(pause);
        var result = new List<DebugFrame>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            FrameData frame = frames[i];
            result.Add(new DebugFrame(i + 1, frame.Name, frame.Source is null ? null : SourceOf(frame.Source), frame.Line, frame.Native));
        }

        return result;
    }

    private List<FrameData> FramesOf(PauseState pause)
    {
        if (pause.Frames is { } known)
        {
            return known;
        }

        var frames = new List<FrameData>();
        State* thread = pause.Thread;
        for (int level = pause.FirstLevel; level < pause.FirstLevel + MaximumFrames; level++)
        {
            LuaDebug info = default;
            int found;
            fixed (byte* what = "snla\0"u8)
            {
                found = Lua.Getinfo(thread, level, what, &info);
            }

            if (found == 0)
            {
                break;
            }

            string kind = Text(info.What) ?? "";
            bool native = kind == "C";
            if (native && frames.Count == 0 && pause.Reason == StopReason.Exception)
            {
                continue;
            }

            string? name = Text(info.Name);
            if (native)
            {
                frames.Add(new FrameData(level, name is null ? "[C]" : "[C] " + name, null, 0, native: true));
                continue;
            }

            string? chunk = Text(info.Source);
            SourceInfo? source = chunk is not null && (chunk[0] == '@' || chunk[0] == '=') ? SourceFor(chunk) : null;
            // Luau does not call a chunk "main": it is the anonymous vararg function that starts on the first line.
            bool chunk0 = kind == "main" || (name is null && info.Linedefined <= 1 && info.Isvararg != 0);
            string title = name ?? (chunk0 ? "(main chunk)" : $"(function at line {info.Linedefined})");
            frames.Add(new FrameData(level, title, source, info.Currentline, native: false));
        }

        pause.Frames = frames;
        return frames;
    }

    private FrameData FrameOf(PauseState pause, int frameId)
    {
        List<FrameData> frames = FramesOf(pause);
        int index = frameId <= 0 ? 0 : frameId - 1;
        if (index >= frames.Count)
        {
            throw new InvalidOperationException("There is no such frame.");
        }

        return frames[index];
    }

    private int FrameIndex(PauseState pause, int frameId)
    {
        FrameOf(pause, frameId);
        return frameId <= 0 ? 0 : frameId - 1;
    }

    /// <summary>The scopes of a frame (<see cref="DebugFrame.Id"/>): locals, upvalues, the script's globals. None for an engine function.</summary>
    public IReadOnlyList<DebugScope> GetScopes(int frameId)
    {
        PauseState pause = RequirePause();
        FrameData frame = FrameOf(pause, frameId);
        if (frame.Native)
        {
            return [];
        }

        int index = FrameIndex(pause, frameId);
        State* thread = pause.Thread;
        var scopes = new List<DebugScope>
        {
            new("Locals", NewContainer(pause, ContainerKind.Locals, index, Lua.Noref)),
            new("Upvalues", NewContainer(pause, ContainerKind.Upvalues, index, Lua.Noref)),
        };

        if (Stack.Reserve(thread, 4) && Stack.Reserve(_main, 2))
        {
            int top = Lua.Gettop(thread);
            fixed (byte* what = "f\0"u8)
            {
                LuaDebug info = default;
                if (Lua.Getinfo(thread, frame.Level, what, &info) != 0)
                {
                    Lua.Getfenv(thread, -1);
                    Lua.Xmove(thread, _main, 1);
                    int reference = Lua.Ref(_main, -1);
                    Lua.Settop(_main, -2);
                    scopes.Add(new DebugScope("Globals", NewContainer(pause, ContainerKind.Table, index, reference)));
                }
            }

            Lua.Settop(thread, top);
        }

        return scopes;
    }

    private static int NewContainer(PauseState pause, ContainerKind kind, int frame, int reference)
    {
        int id = pause.NextContainer++;
        pause.Containers[id] = new Container(kind, frame, reference);
        return id;
    }

    // ---- Variables ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The children of a scope, table or object. <paramref name="count"/> 0 means all of them up to a limit; <paramref name="filter"/> limits a table to its array part (<c>indexed</c>) or to its other fields
    /// (<c>named</c>).
    /// </summary>
    public IReadOnlyList<DebugVariable> GetVariables(int reference, int start = 0, int count = 0, string? filter = null)
    {
        PauseState pause = RequirePause();
        if (!pause.Containers.TryGetValue(reference, out Container? container))
        {
            throw new InvalidOperationException("There is no such variable reference.");
        }

        return container.Kind switch
        {
            ContainerKind.Locals => ReadFrameVariables(pause, container, upvalues: false),
            ContainerKind.Upvalues => ReadFrameVariables(pause, container, upvalues: true),
            ContainerKind.Table => ReadTable(pause, container, start, count, filter),
            ContainerKind.Object => ReadObject(pause, container, start, count),
            _ => ReadVector(pause, container),
        };
    }

    private List<DebugVariable> ReadFrameVariables(PauseState pause, Container container, bool upvalues)
    {
        State* thread = pause.Thread;
        FrameData frame = FramesOf(pause)[container.Frame];
        var variables = new List<DebugVariable>();
        var entries = new List<Entry>();
        if (!Stack.Reserve(thread, 8))
        {
            return variables;
        }

        int top = Lua.Gettop(thread);
        int function = 0;
        if (upvalues)
        {
            fixed (byte* what = "f\0"u8)
            {
                LuaDebug info = default;
                if (Lua.Getinfo(thread, frame.Level, what, &info) == 0)
                {
                    Lua.Settop(thread, top);
                    return variables;
                }
            }

            function = Lua.Gettop(thread);
        }

        for (int n = 1; n < 256; n++)
        {
            byte* name = upvalues ? Lua.Getupvalue(thread, function, n) : Lua.Getlocal(thread, frame.Level, n);
            if (name is null)
            {
                break;
            }

            string text = Text(name) ?? "";
            if (text.Length > 0 && text[0] != '(')
            {
                variables.Add(Describe(pause, thread, -1, text));
                entries.Add(new Entry { Name = text, Index = n });
            }

            Lua.Settop(thread, -2);
        }

        container.Entries = entries;
        Lua.Settop(thread, top);
        return variables;
    }

    private List<DebugVariable> ReadVector(PauseState pause, Container container)
    {
        var variables = new List<DebugVariable>();
        if (!Stack.Reserve(_main, 2) || Lua.Rawgeti(_main, Lua.Registryindex, container.Reference) != (int)LuaType.Tvector)
        {
            Lua.Settop(_main, -2);
            return variables;
        }

        float* v = Lua.Tovector(_main, -1);
        string[] names = ["x", "y", "z"];
        for (int i = 0; i < 3; i++)
        {
            variables.Add(new DebugVariable(names[i], FormatFloat(v[i]), "number", 0, 0));
        }

        Lua.Settop(_main, -2);
        _ = pause;
        return variables;
    }

    private List<DebugVariable> ReadObject(PauseState pause, Container container, int start, int count)
    {
        var variables = new List<DebugVariable>();
        if (!Stack.Reserve(_main, 2) || Lua.Rawgeti(_main, Lua.Registryindex, container.Reference) != (int)LuaType.Tuserdata)
        {
            Lua.Settop(_main, -2);
            return variables;
        }

        EngineObject? obj = _vm.TryGetObjectUnchecked(_main, -1);
        Lua.Settop(_main, -2);
        if (obj is null)
        {
            return variables;
        }

        var entries = new List<Entry>();
        for (ClassInfo? current = obj.Class; current is not null; current = current.Base)
        {
            foreach (PropertyDef property in current.Properties)
            {
                entries.Add(new Entry { Name = property.ScriptName, Property = property });
            }
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        container.Entries = entries;
        int end = count > 0 ? Math.Min(entries.Count, start + count) : entries.Count;
        for (int i = Math.Max(start, 0); i < end; i++)
        {
            Entry entry = entries[i];
            try
            {
                variables.Add(DescribeValue(pause, entry.Property!.Getter(obj), entry.Name));
            }
#pragma warning disable CA1031 // A property that throws is shown as the error, not a failure of the debugger.
            catch (Exception e)
#pragma warning restore CA1031
            {
                variables.Add(new DebugVariable(entry.Name, $"<{e.Message}>", "error", 0, 0));
            }
        }

        return variables;
    }

    private DebugVariable DescribeValue(PauseState? pause, Value value, string name)
    {
        switch (value.Kind)
        {
            case ValueKind.Object:
                {
                    EngineObject? obj = value.ToObject<EngineObject>();
                    if (obj is null || obj.IsDestroyed)
                    {
                        return new DebugVariable(name, "nil", "nil", 0, 0);
                    }

                    int reference = 0;
                    if (pause is not null && obj.Class.Scriptable && Stack.Reserve(_main, 3))
                    {
                        _vm.PushObject(_main, obj);
                        reference = MakeContainer(pause, ContainerKind.Object, _main, -1);
                        Lua.Settop(_main, -2);
                    }

                    return new DebugVariable(name, obj.Class.Name, obj.Class.Name, reference, reference == 0 ? 0 : CountProperties(obj.Class));
                }

            case ValueKind.String:
                return new DebugVariable(name, Quote(value.ToStringValue()), "string", 0, 0);
            case ValueKind.Bool:
                return new DebugVariable(name, value.ToBool() ? "true" : "false", "boolean", 0, 0);
            case ValueKind.Nil:
                return new DebugVariable(name, "nil", "nil", 0, 0);
            case ValueKind.Int:
            case ValueKind.Float:
                return new DebugVariable(name, Stack.FormatNumber(value.ToDouble()), "number", 0, 0);
            case ValueKind.Vector3:
                Vector3 vector = value.ToVector3();
                return new DebugVariable(name, FormatVector(vector.X, vector.Y, vector.Z), "vector", 0, 0);
            default:
                return new DebugVariable(name, value.ToString(), value.Kind.ToString().ToLowerInvariant(), 0, 0);
        }
    }

    private static int CountProperties(ClassInfo info)
    {
        int count = 0;
        for (ClassInfo? current = info; current is not null; current = current.Base)
        {
            count += current.Properties.Length;
        }

        return count;
    }

    private List<DebugVariable> ReadTable(PauseState pause, Container container, int start, int count, string? filter)
    {
        var variables = new List<DebugVariable>();
        List<Entry> entries = container.Entries ?? BuildTableEntries(container);
        int first = 0;
        int last = entries.Count;
        if (filter == "indexed")
        {
            last = container.IndexedCount;
        }
        else if (filter == "named")
        {
            first = container.IndexedCount;
        }

        first += Math.Max(start, 0);
        last = count > 0 ? Math.Min(last, first + count) : Math.Min(last, first + 1000);
        if (!Stack.Reserve(_main, 6) || Lua.Rawgeti(_main, Lua.Registryindex, container.Reference) != (int)LuaType.Ttable)
        {
            Lua.Settop(_main, -2);
            return variables;
        }

        int table = Lua.Gettop(_main);
        for (int i = first; i < last; i++)
        {
            Entry entry = entries[i];
            switch (entry.Key)
            {
                case KeyKind.String:
                    PushKey(_main, entry);
                    _ = Lua.Rawget(_main, table);
                    break;
                case KeyKind.Number:
                    Lua.Pushnumber(_main, entry.KeyNumber);
                    _ = Lua.Rawget(_main, table);
                    break;
                default:
                    _ = Lua.Rawgeti(_main, Lua.Registryindex, entry.ValueReference);
                    break;
            }

            variables.Add(Describe(pause, _main, -1, entry.Name));
            Lua.Settop(_main, table);
        }

        Lua.Settop(_main, table - 1);
        return variables;
    }

    private static void PushKey(State* thread, Entry entry) => Stack.PushString(thread, entry.KeyString ?? "");

    private List<Entry> BuildTableEntries(Container container)
    {
        var entries = new List<(Entry Entry, double Number)>();
        var result = new List<Entry>();
        if (!Stack.Reserve(_main, 8) || Lua.Rawgeti(_main, Lua.Registryindex, container.Reference) != (int)LuaType.Ttable)
        {
            Lua.Settop(_main, -2);
            container.Entries = result;
            return result;
        }

        int table = Lua.Gettop(_main);
        int border = Lua.Objlen(_main, table);
        for (int iterator = 0; entries.Count < MaximumEntries && (iterator = Lua.Rawiter(_main, table, iterator)) >= 0;)
        {
            // The key is at -2 and the value at -1.
            switch ((LuaType)Lua.Type(_main, -2))
            {
                case LuaType.Tstring:
                    string key = Stack.ReadString(_main, -2);
                    entries.Add((new Entry { Name = key, Key = KeyKind.String, KeyString = key, Group = 2 }, 0));
                    break;
                case LuaType.Tnumber:
                    double number = Lua.Tonumberx(_main, -2, null);
                    bool array = number >= 1 && number == Math.Floor(number) && number <= border;
                    entries.Add((new Entry { Name = "[" + Stack.FormatNumber(number) + "]", Key = KeyKind.Number, KeyNumber = number, Group = array ? 0 : 1 }, number));
                    break;
                default:
                    string name = "[" + Stack.Describe(_main, -2) + "]";
                    Lua.Pushvalue(_main, -1);
                    int valueReference = Lua.Ref(_main, -1);
                    Lua.Settop(_main, -2);
                    entries.Add((new Entry { Name = name, Key = KeyKind.Other, ValueReference = valueReference, Group = 3 }, 0));
                    break;
            }

            Lua.Settop(_main, table);
        }

        Lua.Settop(_main, table - 1);
        entries.Sort(static (a, b) =>
        {
            int byGroup = a.Entry.Group.CompareTo(b.Entry.Group);
            if (byGroup != 0)
            {
                return byGroup;
            }

            return a.Entry.Group is 0 or 1 ? a.Number.CompareTo(b.Number) : string.CompareOrdinal(a.Entry.Name, b.Entry.Name);
        });

        int indexed = 0;
        foreach ((Entry entry, _) in entries)
        {
            result.Add(entry);
            if (entry.Group == 0)
            {
                indexed++;
            }
        }

        container.Entries = result;
        container.IndexedCount = indexed;
        return result;
    }

    // ---- One value as a line ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Describes the value at <paramref name="index"/> of <paramref name="thread"/>. With a <paramref name="pause"/> a table, an engine object or a vector gets a reference to expand it by; without
    /// (a breakpoint's condition or log message) only its text matters.
    /// </summary>
    private DebugVariable Describe(PauseState? pause, State* thread, int index, string name)
    {
        index = Lua.Absindex(thread, index);
        switch ((LuaType)Lua.Type(thread, index))
        {
            case LuaType.Tnil:
                return new DebugVariable(name, "nil", "nil", 0, 0);
            case LuaType.Tboolean:
                return new DebugVariable(name, Lua.Toboolean(thread, index) != 0 ? "true" : "false", "boolean", 0, 0);
            case LuaType.Tnumber:
                return new DebugVariable(name, Stack.FormatNumber(Lua.Tonumberx(thread, index, null)), "number", 0, 0);
            case LuaType.Tinteger:
                int valid;
                return new DebugVariable(name, Lua.Tointeger64(thread, index, &valid).ToString(CultureInfo.InvariantCulture), "integer", 0, 0);
            case LuaType.Tvector:
                float* v = Lua.Tovector(thread, index);
                int vectorReference = pause is null ? 0 : MakeContainer(pause, ContainerKind.Vector, thread, index);
                return new DebugVariable(name, FormatVector(v[0], v[1], v[2]), "vector", vectorReference, vectorReference == 0 ? 0 : 3);
            case LuaType.Tstring:
                return new DebugVariable(name, Quote(Stack.ReadString(thread, index)), "string", 0, 0);
            case LuaType.Ttable:
                int tableReference = pause is null ? 0 : MakeContainer(pause, ContainerKind.Table, thread, index);
                int entries = CountEntries(thread, index);
                return new DebugVariable(name, $"table ({(entries > 1000 ? "1000+" : entries.ToString(CultureInfo.InvariantCulture))})", "table", entries == 0 ? 0 : tableReference, entries, Math.Min(Lua.Objlen(thread, index), entries));
            case LuaType.Tfunction:
                return new DebugVariable(name, DescribeFunction(thread, index), "function", 0, 0);
            case LuaType.Tuserdata:
                return DescribeUserdata(pause, thread, index, name);
            case LuaType.Tthread:
                return new DebugVariable(name, $"thread: 0x{(nint)Lua.Topointer(thread, index):x}", "thread", 0, 0);
            case LuaType.Tbuffer:
                return new DebugVariable(name, "buffer", "buffer", 0, 0);
            default:
                return new DebugVariable(name, Stack.Describe(thread, index), Stack.TypeName(thread, index), 0, 0);
        }
    }

    private DebugVariable DescribeUserdata(PauseState? pause, State* thread, int index, string name)
    {
        switch (Lua.Userdatatag(thread, index))
        {
            case LuauVm.ObjectTag:
                EngineObject? obj = _vm.TryGetObjectUnchecked(thread, index);
                if (obj is null)
                {
                    return new DebugVariable(name, "destroyed object", "object", 0, 0);
                }

                int reference = pause is null || !obj.Class.Scriptable ? 0 : MakeContainer(pause, ContainerKind.Object, thread, index);
                return new DebugVariable(name, obj.Class.Name, obj.Class.Name, reference, reference == 0 ? 0 : CountProperties(obj.Class));
            case LuauVm.SignalTag:
                return new DebugVariable(name, "signal", "signal", 0, 0);
            case LuauVm.ConnectionTag:
                return new DebugVariable(name, "connection", "connection", 0, 0);
            case LuauVm.ViewTag:
                return new DebugVariable(name, "component", "component", 0, 0);
            case LuauVm.QuatTag:
                return new DebugVariable(name, LuauVm.DescribeQuat(LuauVm.ReadQuat(thread, index)), "Quat", 0, 0);
            default:
                return new DebugVariable(name, $"userdata: 0x{(nint)Lua.Topointer(thread, index):x}", "userdata", 0, 0);
        }
    }

    private int MakeContainer(PauseState pause, ContainerKind kind, State* thread, int index)
    {
        if (!Stack.Reserve(thread, 2) || !Stack.Reserve(_main, 2))
        {
            return 0;
        }

        Lua.Pushvalue(thread, index);
        Lua.Xmove(thread, _main, 1);
        int reference = Lua.Ref(_main, -1);
        Lua.Settop(_main, -2);
        return NewContainer(pause, kind, -1, reference);
    }

    // How many fields a table has, up to a thousand and one.
    private static int CountEntries(State* thread, int index)
    {
        int count = 0;
        if (!Stack.Reserve(thread, 3))
        {
            return 0;
        }

        for (int iterator = 0; count <= 1000 && (iterator = Lua.Rawiter(thread, index, iterator)) >= 0;)
        {
            count++;
            Lua.Settop(thread, -3);
        }

        return count;
    }

    private static string DescribeFunction(State* thread, int index)
    {
        LuaDebug info = default;
        int found;
        fixed (byte* what = "sn\0"u8)
        {
            found = Lua.Getinfo(thread, index - Lua.Gettop(thread) - 1, what, &info);
        }

        if (found == 0)
        {
            return "function";
        }

        string? name = Text(info.Name);
        string where = Text(info.What) == "C" ? "[C]" : $"{ShortSource(Text(info.Source))}:{info.Linedefined}";
        return name is null ? $"function ({where})" : $"function {name} ({where})";
    }

    private static string ShortSource(string? source)
    {
        if (source is null)
        {
            return "?";
        }

        string path = source.StartsWith('@') || source.StartsWith('=') ? source[1..] : source;
        int slash = path.LastIndexOf('/');
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static string FormatFloat(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string FormatVector(float x, float y, float z) => $"Vector3({FormatFloat(x)}, {FormatFloat(y)}, {FormatFloat(z)})";

    private static string Quote(string text)
    {
        const int MaximumLength = 300;
        bool cut = text.Length > MaximumLength;
        var quoted = new StringBuilder("\"");
        foreach (char c in cut ? text[..MaximumLength] : text)
        {
            _ = c switch
            {
                '\n' => quoted.Append("\\n"),
                '\r' => quoted.Append("\\r"),
                '\t' => quoted.Append("\\t"),
                '"' => quoted.Append("\\\""),
                '\\' => quoted.Append("\\\\"),
                _ => quoted.Append(c),
            };
        }

        return quoted.Append(cut ? "…\"" : "\"").ToString();
    }
}
