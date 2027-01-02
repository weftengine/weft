using System;
using Weft.Native.Luau;
using Weft.Reflection;

namespace Weft.Scripting;

public sealed unsafe partial class LuauVm
{
    /// <summary>How deep a table posted to a page may go.</summary>
    private const int PostDepth = 64;

    /// <summary><c>document:post(name, value)</c>: native, because the value may be a table of named fields, which the registry cannot describe.</summary>
    internal static void RegisterPageNatives()
    {
        ScriptNatives.Register("UiElement", "post", &PostBody, "function post(self, name: string, value: any): ()");
        ScriptNatives.Register("UiClassList", "add", &ClassListAddBody, "function add(self, ...: string): ()");
        ScriptNatives.Register("UiClassList", "remove", &ClassListRemoveBody, "function remove(self, ...: string): ()");
    }

    private const int MaxClassListArguments = 64;

    private static int ClassListAddBody(State* L) => CallClassListVariadic(L, "add");

    private static int ClassListRemoveBody(State* L) => CallClassListVariadic(L, "remove");

    private static int CallClassListVariadic(State* L, string method)
    {
        LuauVm vm = VmOf(L);
        EngineObject target = vm.GetObject(L, 1);
        int argCount = Lua.Gettop(L) - 1;
        if (argCount > MaxClassListArguments)
        {
            throw new ValueException($"class_list:{method} takes at most {MaxClassListArguments} arguments");
        }

        int count = argCount;
        if (target is not IVariadicCalls calls)
        {
            throw new ValueException($"expected class_list:{method}(...)");
        }

        var arguments = new Value[count];
        for (int i = 0; i < count; i++)
        {
            arguments[i] = vm.ReadValue(L, i + 2, TypeRef.String);
        }

        using (ScriptCaller.Enter(vm.CallerOf(L)))
        {
            calls.CallVariadic(method, arguments);
        }

        return 0;
    }

    private static int PostBody(State* L)
    {
        LuauVm vm = VmOf(L);
        EngineObject target = vm.GetObject(L, 1);
        int count = Lua.Gettop(L) - 1;
        if (target is not IVariadicCalls calls || count is < 1 or > 2)
        {
            throw new ValueException("expected document:post(name, value)");
        }

        var arguments = new Value[count];
        for (int i = 0; i < count; i++)
        {
            arguments[i] = vm.ReadCallValue(L, i + 2, 0, PostDepth, context: "to a UI page", allowBuffer: false);
        }

        using (ScriptCaller.Enter(vm.CallerOf(L)))
        {
            calls.CallVariadic("post", arguments);
        }

        return 0;
    }
}
