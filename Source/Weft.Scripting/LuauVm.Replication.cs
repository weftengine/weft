using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Native.Luau;
using Weft.Reflection;
using LuaType = Weft.Native.Luau.Type;

namespace Weft.Scripting;

public sealed unsafe partial class LuauVm
{
    /// <summary>How deep a table in the arguments of a remote call may go (the wire format has the same limit).</summary>
    private const int CallDepth = 8;

    /// <summary>
    /// The calls of <c>replication</c> that take a name and then any values (<c>replication:call_all(name, ...)</c>). The registry cannot describe a variable number of arguments, so they are native methods that read the stack
    /// and give the values to the object (<see cref="IVariadicCalls"/>), which checks them and does the call.
    /// </summary>
    internal static void RegisterReplicationNatives()
    {
        const string Class = "ReplicationSystem";
        ScriptNatives.Register(Class, "call_server", &CallServerBody, "function call_server(self, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_server_unreliable", &CallServerUnreliableBody, "function call_server_unreliable(self, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_client", &CallClientBody, "function call_client(self, connection: ReplicationPeer, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_client_unreliable", &CallClientUnreliableBody, "function call_client_unreliable(self, connection: ReplicationPeer, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_all", &CallAllBody, "function call_all(self, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_all_unreliable", &CallAllUnreliableBody, "function call_all_unreliable(self, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_all_except", &CallAllExceptBody, "function call_all_except(self, except: ReplicationPeer, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_all_except_unreliable", &CallAllExceptUnreliableBody, "function call_all_except_unreliable(self, except: ReplicationPeer, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_owner", &CallOwnerBody, "function call_owner(self, entity: number, name: string, ...: any): ()");
        ScriptNatives.Register(Class, "call_owner_unreliable", &CallOwnerUnreliableBody, "function call_owner_unreliable(self, entity: number, name: string, ...: any): ()");
    }

    private static int CallServerBody(State* L) => VariadicCall(L, "call_server");

    private static int CallServerUnreliableBody(State* L) => VariadicCall(L, "call_server_unreliable");

    private static int CallClientBody(State* L) => VariadicCall(L, "call_client");

    private static int CallClientUnreliableBody(State* L) => VariadicCall(L, "call_client_unreliable");

    private static int CallAllBody(State* L) => VariadicCall(L, "call_all");

    private static int CallAllUnreliableBody(State* L) => VariadicCall(L, "call_all_unreliable");

    private static int CallAllExceptBody(State* L) => VariadicCall(L, "call_all_except");

    private static int CallAllExceptUnreliableBody(State* L) => VariadicCall(L, "call_all_except_unreliable");

    private static int CallOwnerBody(State* L) => VariadicCall(L, "call_owner");

    private static int CallOwnerUnreliableBody(State* L) => VariadicCall(L, "call_owner_unreliable");

    private static int VariadicCall(State* L, string method)
    {
        LuauVm vm = VmOf(L);
        EngineObject target = vm.GetObject(L, 1);
        if (target is not IVariadicCalls calls)
        {
            throw new ValueException($"{target.Class.Name}.{method} is not a call of this object");
        }

        int count = Lua.Gettop(L) - 1;
        var arguments = new Value[count];
        for (int i = 0; i < count; i++)
        {
            arguments[i] = vm.ReadCallValue(L, i + 2, 0);
        }

        using (ScriptCaller.Enter(vm.CallerOf(L)))
        {
            calls.CallVariadic(method, arguments);
        }

        return 0;
    }

    /// <summary>
    /// A value of a remote call's arguments: nil, a boolean, a number, a string, a vector, a Quat, a buffer, an engine object (only as the connection that some calls take first), and tables that are either lists (keys 1 to n)
    /// or records (string keys) of those. A table with other keys, a function or a thread is an error that says which argument.
    /// </summary>
    private Value ReadCallValue(State* L, int index, int depth, int maxDepth = CallDepth, string context = "in a remote call", bool allowBuffer = true)
    {
        switch ((LuaType)Lua.Type(L, index))
        {
            case LuaType.Tbuffer:
                if (!allowBuffer)
                {
                    throw new ValueException($"a buffer cannot be sent {context}");
                }

                nuint length;
                byte* data = (byte*)Lua.Tobuffer(L, index, &length);
                CountCopied(depth, (int)Math.Min((nuint)int.MaxValue, length));
                return Value.Buffer(new ReadOnlySpan<byte>(data, (int)length).ToArray());
            case LuaType.Tuserdata when !IsQuat(L, index):
                return Value.Object(GetObject(L, index));
            case LuaType.Ttable:
                return ReadCallTable(L, index, depth, maxDepth, context, allowBuffer);
            case LuaType.Tfunction:
            case LuaType.Tthread:
                throw new ValueException($"a {Stack.TypeName(L, index)} cannot be sent {context}");
            default:
                return Stack.ReadValue(L, index);
        }
    }

    private Value ReadCallTable(State* L, int index, int depth, int maxDepth, string context, bool allowBuffer)
    {
        if (depth >= maxDepth)
        {
            throw new ValueException($"a table {context} is nested deeper than {maxDepth} levels (is it a cycle?)");
        }

        int table = Lua.Absindex(L, index);
        Stack.Reserve(L, 6);
        int length = Lua.Objlen(L, table);
        CountCopied(depth, length + 1);
        var items = new List<Value>(length);
        ScriptRecord? record = null;
        int entries = 0;
        for (int iterator = 0; (iterator = Lua.Rawiter(L, table, iterator)) >= 0;)
        {
            try
            {
                entries++;
                if (Stack.Is(L, -2, LuaType.Tstring))
                {
                    CountCopied(1, 1);
                    CountCopiedText(L, -1);
                    record ??= new ScriptRecord();
                    _ = record.With(Stack.ReadText(L, -2), ReadCallValue(L, -1, depth + 1, maxDepth) is { IsNil: false } field ? field : throw new ValueException("a record in a remote call cannot hold nil"));
                }
                else if (!Stack.Is(L, -2, LuaType.Tnumber))
                {
                    throw new ValueException($"a table in a remote call has a key that is a {Stack.TypeName(L, -2)}: a table is a list (keys 1, 2, 3...) or a record (string keys)");
                }
            }
            finally
            {
                Lua.Settop(L, -3);
            }
        }

        if (record is not null)
        {
            if (entries != record.Fields.Count())
            {
                throw new ValueException("a table in a remote call mixes string keys and numbers: it is a list (keys 1, 2, 3...) or a record (string keys)");
            }

            return Value.Table(record);
        }

        if (entries != length)
        {
            throw new ValueException("a table in a remote call is a list with holes or keys that are not 1, 2, 3...: it is a list (keys 1 to n) or a record (string keys)");
        }

        for (int i = 1; i <= length; i++)
        {
            _ = Stack.RawGetI(L, table, i);
            try
            {
                CountCopiedText(L, -1);
                items.Add(ReadCallValue(L, -1, depth + 1, maxDepth));
            }
            finally
            {
                Lua.Settop(L, -2);
            }
        }

        return Value.List(items);
    }
}
