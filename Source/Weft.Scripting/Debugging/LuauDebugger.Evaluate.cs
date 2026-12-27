using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Interop;
using Weft.Native.Luau;
using Weft.Reflection;
using LuaDebug = Weft.Native.Luau.Debug;
using LuaType = Weft.Native.Luau.Type;

namespace Weft.Scripting.Debugging;

public sealed unsafe partial class LuauDebugger
{
    private delegate void ValueConsumer(State* thread);

    private const int EvaluationBudgetMilliseconds = 3000;

    /// <summary>
    /// Evaluates a Luau expression in a frame of the stopped game: <c>return (expression)</c>, with the frame's locals, then its upvalues, then the script's globals in reach (<c>self</c>-like engine
    /// objects, the engine's libraries). When it is not an expression it runs as statements (a call, an assignment: an assigned local or upvalue is changed in the frame, an assigned global in
    /// the script's globals). It runs with a time limit of its own, not the script's.
    /// </summary>
    /// <param name="frameId">A <see cref="DebugFrame.Id"/>; 0 for the innermost frame of Luau code.</param>
    /// <param name="expression">The Luau source.</param>
    public DebugEvaluation Evaluate(int frameId, string expression)
    {
        PauseState pause = RequirePause();
        List<FrameData> frames = FramesOf(pause);
        int index = frameId > 0 ? frameId - 1 : frames.FindIndex(static f => !f.Native);
        if (index < 0 || index >= frames.Count)
        {
            return new DebugEvaluation(false, "There is no frame of Luau code to evaluate in.", "", 0);
        }

        return EvaluateAt(pause.Thread, frames[index].Level, expression, allowStatements: true, keepValue: true, out _);
    }

    /// <summary>Evaluates <paramref name="source"/> at a level of the stack of <paramref name="thread"/>; see <see cref="Evaluate"/>.</summary>
    private DebugEvaluation EvaluateAt(State* thread, int level, string source, bool allowStatements, bool keepValue, out bool truthy)
    {
        bool truth = false;
        DebugEvaluation result = Run(thread, level, source, allowStatements, consume: eval =>
        {
            truth = Lua.Toboolean(eval, -1) != 0;
        }, keepValue, out DebugVariable? value);
        truthy = truth;
        return value is null ? result : new DebugEvaluation(true, value.Value, value.Type, value.Reference);
    }

    // Compiles and runs the source in a thread of its own over an environment that holds the frame's variables. The result is on the top of the stack of that thread while `consume` runs.
    private DebugEvaluation Run(State* frameThread, int level, string source, bool allowStatements, ValueConsumer consume, bool keepValue, out DebugVariable? value)
    {
        value = null;
        ScriptOwner owner = _vm.OwnerOf(frameThread);
        State* thread = _vm.NewThread(owner, out int threadReference);
        int top = Lua.Gettop(frameThread);
        try
        {
            if (!Stack.Reserve(frameThread, 16) || !Stack.Reserve(thread, 8))
            {
                return Failure("the stack is full");
            }

            Lua.Createtable(frameThread, 0, 8);
            int environment = Lua.Gettop(frameThread);
            Lua.Createtable(frameThread, 0, 8);
            int copied = Lua.Gettop(frameThread);
            var variables = new Dictionary<string, Variable>(StringComparer.Ordinal);
            int function = CopyVariables(frameThread, level, environment, copied, variables);
            Lua.Pushvalue(frameThread, environment);
            Lua.Xmove(frameThread, thread, 1); // the environment is the first value of the evaluation thread

            string? error = Compile(thread, "return (" + source + ")");
            bool statements = false;
            if (error is not null && allowStatements)
            {
                string? asStatements = Compile(thread, source);
                if (asStatements is null)
                {
                    error = null;
                    statements = true;
                }
            }

            if (error is not null)
            {
                return Failure(error);
            }

            CallResult called = Lua.ProtectedCall(thread, 0, 1, EvaluationBudgetMilliseconds);

            // What the code assigned: locals and upvalues are changed in the frame, other names in the globals of the script.
            if (called == CallResult.Ok || statements)
            {
                WriteBack(frameThread, level, environment, copied, function, variables);
            }

            if (called != CallResult.Ok)
            {
                string message = Stack.Is(thread, -1, LuaType.Tstring) ? Stack.ReadString(thread, -1) : Stack.Describe(thread, -1);
                int traceback = message.IndexOf("\nstack traceback", StringComparison.Ordinal);
                return Failure(traceback >= 0 ? message[..traceback] : message);
            }

            consume(thread);
            if (statements)
            {
                return new DebugEvaluation(true, "", "nil", 0);
            }

            value = Describe(keepValue ? _pause : null, thread, -1, "result");
            return new DebugEvaluation(true, value.Value, value.Type, value.Reference);
        }
        finally
        {
            Lua.Settop(frameThread, top);
            _ = Lua.Unref(_main, threadReference);
        }

        static DebugEvaluation Failure(string message) => new(false, message, "", 0);
    }

    // Compiles the source with the evaluation environment (the value at index 1) as a function on the top of the stack; the compile error, or null.
    private static string? Compile(State* thread, string source)
    {
        byte[] name = "=eval\0"u8.ToArray();
        byte[] text = System.Text.Encoding.UTF8.GetBytes(source);
        fixed (byte* namePointer = name)
        fixed (byte* textPointer = text)
        {
            CallResult result = Lua.LoadSource(thread, namePointer, textPointer, (nuint)text.Length, 1);
            if (result == CallResult.Ok)
            {
                return null;
            }
        }

        string message = Stack.ReadString(thread, -1);
        Lua.Settop(thread, -2);
        return message;
    }

    // Where the value of a name in the evaluation environment came from: the local or upvalue `Index` of the frame.
    private readonly record struct Variable(bool IsUpvalue, int Index);

    /// <summary>
    /// Copies what the names of the frame stand for (its locals, an inner one over an outer one of the same name, then the upvalues that no local hides) into the table at <paramref name="environment"/> and the one at
    /// <paramref name="copied"/>, which stays as it is, and makes the function's own environment (its script's globals) what the first falls back on. Returns the stack index of the function, which stays pushed.
    /// </summary>
    private int CopyVariables(State* thread, int level, int environment, int copied, Dictionary<string, Variable> variables)
    {
        var registers = new Dictionary<string, int>();
        for (int n = 1; n < 256; n++)
        {
            byte* name = Lua.Getlocal(thread, level, n);
            if (name is null)
            {
                break;
            }

            string text = Text(name) ?? "";
            int register = Lua.LocalRegister(thread, level, n);
            if (registers.TryGetValue(text, out int other) && other > register)
            {
                Lua.Settop(thread, -2);
                continue;
            }

            registers[text] = register;
            Copy(name, new Variable(false, n));
        }

        int function;
        fixed (byte* what = "f\0"u8)
        {
            LuaDebug info = default;
            if (Lua.Getinfo(thread, level, what, &info) == 0)
            {
                return 0;
            }

            function = Lua.Gettop(thread);
        }

        for (int n = 1; n < 256; n++)
        {
            byte* name = Lua.Getupvalue(thread, function, n);
            if (name is null)
            {
                break;
            }

            if (variables.TryGetValue(Text(name) ?? "", out Variable known) && !known.IsUpvalue)
            {
                Lua.Settop(thread, -2);
                continue;
            }

            Copy(name, new Variable(true, n));
        }

        // environment -> metatable { __index = a function that knows which names are variables that hold nil, and looks for the others in the function's environment }
        Lua.Createtable(thread, 0, 1);
        Lua.Createtable(thread, 0, variables.Count);
        foreach (string name in variables.Keys)
        {
            fixed (byte* key = Utf8.ToZeroTerminated(name))
            {
                Lua.Pushboolean(thread, 1);
                Lua.Rawsetfield(thread, -2, key);
            }
        }

        Lua.Getfenv(thread, function);
        Lua.PushManagedFunction(thread, &EvaluationIndex, _vm.NativeName("evaluation"), 2);
        fixed (byte* index = "__index\0"u8)
        {
            Lua.Rawsetfield(thread, -2, index);
        }

        _ = Lua.Setmetatable(thread, environment);
        return function;

        // The value on the top goes into both tables under the name.
        void Copy(byte* name, Variable variable)
        {
            string text = Text(name) ?? "";
            if (text.Length == 0 || text[0] == '(')
            {
                Lua.Settop(thread, -2);
                return;
            }

            variables[text] = variable;
            Lua.Pushvalue(thread, -1);
            Lua.Rawsetfield(thread, environment, name);
            Lua.Rawsetfield(thread, copied, name);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EvaluationIndex(State* L)
    {
        const int Variables = Lua.Globalsindex - 2; // upvalue 1 is the native layer's
        const int Globals = Lua.Globalsindex - 3;
        Lua.Settop(L, 2);
        Lua.Pushvalue(L, 2);
        if (Lua.Rawget(L, Variables) != (int)LuaType.Tnil)
        {
            Lua.Pushnil(L); // a local that holds nil, not the global of that name
            return 1;
        }

        // The script's own globals, then the ones all scripts share.
        Lua.Settop(L, 2);
        Lua.Pushvalue(L, Globals);
        fixed (byte* index = "__index\0"u8)
        {
            while (true)
            {
                Lua.Pushvalue(L, 2);
                if (Lua.Rawget(L, 3) != (int)LuaType.Tnil)
                {
                    return 1;
                }

                Lua.Settop(L, 3);
                if (Lua.Getmetatable(L, 3) == 0 || Lua.Rawgetfield(L, 4, index) != (int)LuaType.Ttable)
                {
                    Lua.Pushnil(L);
                    return 1;
                }

                Lua.Replace(L, 3);
                Lua.Settop(L, 3);
            }
        }
    }

    // After code ran in the environment: what it assigned goes where it belongs. Only what differs from the copy was assigned: the variable itself may have another value by now (a function that was called changed it).
    private static void WriteBack(State* thread, int level, int environment, int copied, int function, Dictionary<string, Variable> variables)
    {
        if (!Stack.Reserve(thread, 8))
        {
            return;
        }

        foreach ((string text, Variable variable) in variables)
        {
            fixed (byte* name = Utf8.ToZeroTerminated(text))
            {
                _ = Lua.Rawgetfield(thread, copied, name);
                _ = Lua.Rawgetfield(thread, environment, name);
            }

            bool assigned = Lua.Rawequal(thread, -1, -2) == 0;
            Lua.Remove(thread, -2);
            if (!assigned)
            {
                Lua.Settop(thread, -2);
            }
            else if (variable.IsUpvalue)
            {
                _ = Lua.Setupvalue(thread, function, variable.Index);
            }
            else
            {
                _ = Lua.Setlocal(thread, level, variable.Index);
            }
        }

        if (function != 0)
        {
            // Names that are neither: globals of the script.
            Lua.Getfenv(thread, function);
            int globals = Lua.Gettop(thread);
            if (Lua.Getreadonly(thread, globals) == 0)
            {
                for (int iterator = 0; (iterator = Lua.Rawiter(thread, environment, iterator)) >= 0;)
                {
                    if (Stack.Is(thread, -2, LuaType.Tstring) && !variables.ContainsKey(Stack.ReadString(thread, -2)))
                    {
                        Lua.Pushvalue(thread, -2);
                        Lua.Pushvalue(thread, -2);
                        Lua.Rawset(thread, globals);
                    }

                    Lua.Settop(thread, -3);
                }
            }

            Lua.Settop(thread, globals - 1);
        }
    }

    // ---- Setting a variable -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sets a local, an upvalue, a table's field or an engine object's property of the stopped game to the value of a Luau expression (evaluated in the frame the variable is of, the innermost
    /// one for a table or an object). The names are the ones <see cref="GetVariables"/> gave.
    /// </summary>
    public DebugEvaluation SetVariable(int reference, string name, string valueSource)
    {
        PauseState pause = RequirePause();
        if (!pause.Containers.TryGetValue(reference, out Container? container))
        {
            return new DebugEvaluation(false, "There is no such variable reference.", "", 0);
        }

        if (container.Entries is null)
        {
            _ = GetVariables(reference);
        }

        Entry? entry = container.Entries?.Find(e => e.Name == name);
        if (entry is null)
        {
            return new DebugEvaluation(false, $"There is no variable '{name}' here.", "", 0);
        }

        List<FrameData> frames = FramesOf(pause);
        int frameIndex = container.Frame >= 0 && container.Frame < frames.Count ? container.Frame : frames.FindIndex(static f => !f.Native);
        if (frameIndex < 0)
        {
            return new DebugEvaluation(false, "There is no frame of Luau code to evaluate in.", "", 0);
        }

        FrameData frame = frames[frameIndex];
        string? problem = null;
        State* thread = pause.Thread;
        DebugEvaluation evaluated = Run(thread, frame.Level, valueSource, allowStatements: false, consume: eval => problem = Assign(pause, container, entry, frame, eval), keepValue: true, out DebugVariable? value);
        if (!evaluated.Success)
        {
            return evaluated;
        }

        if (problem is not null)
        {
            return new DebugEvaluation(false, problem, "", 0);
        }

        return evaluated;
    }

    // The value on the top of `eval` becomes the variable; the problem, or null.
    private string? Assign(PauseState pause, Container container, Entry entry, FrameData frame, State* eval)
    {
        State* thread = pause.Thread;
        if (!Stack.Reserve(thread, 6))
        {
            return "the stack is full";
        }

        int top = Lua.Gettop(thread);
        try
        {
            switch (container.Kind)
            {
                case ContainerKind.Locals:
                    Lua.Pushvalue(eval, -1);
                    Lua.Xmove(eval, thread, 1);
                    return Lua.Setlocal(thread, frame.Level, entry.Index) is null ? "the variable is gone" : null;
                case ContainerKind.Upvalues:
                    fixed (byte* what = "f\0"u8)
                    {
                        LuaDebug info = default;
                        if (Lua.Getinfo(thread, frame.Level, what, &info) == 0)
                        {
                            return "the function is gone";
                        }
                    }

                    int function = Lua.Gettop(thread);
                    Lua.Pushvalue(eval, -1);
                    Lua.Xmove(eval, thread, 1);
                    return Lua.Setupvalue(thread, function, entry.Index) is null ? "the upvalue is gone" : null;
                case ContainerKind.Table:
                    if (Lua.Rawgeti(thread, Lua.Registryindex, container.Reference) != (int)LuaType.Ttable)
                    {
                        return "the table is gone";
                    }

                    int table = Lua.Gettop(thread);
                    if (Lua.Getreadonly(thread, table) != 0)
                    {
                        return "the table is read only";
                    }

                    switch (entry.Key)
                    {
                        case KeyKind.String:
                            PushKey(thread, entry);
                            break;
                        case KeyKind.Number:
                            Lua.Pushnumber(thread, entry.KeyNumber);
                            break;
                        default:
                            return "only a field with a name or a number as its key can be set";
                    }

                    Lua.Pushvalue(eval, -1);
                    Lua.Xmove(eval, thread, 1);
                    Lua.Rawset(thread, table);
                    return null;
                case ContainerKind.Object:
                    if (Lua.Rawgeti(thread, Lua.Registryindex, container.Reference) != (int)LuaType.Tuserdata || _vm.TryGetObjectUnchecked(thread, -1) is not { } obj)
                    {
                        return "the object is gone";
                    }

                    PropertyDef property = entry.Property!;
                    if (property.Setter is null)
                    {
                        return $"{obj.Class.Name}.{entry.Name} is read only";
                    }

                    try
                    {
                        Value converted = _vm.ReadValue(eval, -1, property.Type);
                        property.Setter(obj, in converted);
                        return null;
                    }
                    catch (ValueException e)
                    {
                        return e.Message;
                    }

                default:
                    return "this value cannot be set";
            }
        }
        finally
        {
            Lua.Settop(thread, top);
        }
    }

    /// <summary>The text of the error that stopped the game (a stop with <see cref="StopReason.Exception"/>), the traceback excluded.</summary>
    public string? ExceptionText => _pause is { Reason: StopReason.Exception } pause ? pause.Text : null;
}
