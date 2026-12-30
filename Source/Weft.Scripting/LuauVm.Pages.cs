using System;
using Weft.Native.Luau;
using Weft.Reflection;

namespace Weft.Scripting;

public sealed unsafe partial class LuauVm
{
    /// <summary>How deep a table posted to a page may go.</summary>
    private const int PostDepth = 64;

    /// <summary><c>document:post(name, value)</c>: native, because the value may be a table of named fields, which the registry cannot describe.</summary>
    internal static void RegisterPageNatives() => ScriptNatives.Register("UiElement", "post", &PostBody, "function post(self, name: string, value: any): ()");

    private static int PostBody(State* L)
    {
        LuauVm vm = VmOf(L);
        EngineObject target = vm.GetObject(L, 1);
        int count = Lua.Gettop(L) - 1;
        if (target is not IVariadicCalls calls || count > 2)
        {
            throw new ValueException("expected document:post(name, value)");
        }

        var arguments = new Value[count];
        for (int i = 0; i < count; i++)
        {
            arguments[i] = vm.ReadCallValue(L, i + 2, 0, PostDepth);
        }

        using (ScriptCaller.Enter(vm.CallerOf(L)))
        {
            calls.CallVariadic("post", arguments);
        }

        return 0;
    }
}
