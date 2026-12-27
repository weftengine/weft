using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Weft.Native.Luau;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Host.Tests;

/// <summary>The globals that <see cref="ScriptSession.Globals"/> describes (the Luau definitions and the reference are written from it) are the ones scripts have.</summary>
public sealed unsafe class SessionGlobalsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-globals-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public SessionGlobalsTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Directory.CreateDirectory(_root + "/game/packages/base/scripts");
        Directory.CreateDirectory(_root + "/user");
        File.WriteAllText(_root + "/game/packages/base/mod.wmod", "<Mod id=\"base\" version=\"1.0.0\"><Script path=\"scripts/main.luau\"/></Mod>");
        File.WriteAllText(_root + "/game/packages/base/scripts/main.luau", "return nil");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void EveryGlobalOfASessionIsDescribed()
    {
        using ScriptSession session = ScriptSession.StartGame(_root + "/game", _root + "/user");

        var set = new SortedDictionary<string, string>(StringComparer.Ordinal);
        State* L = session.Vm.Main;
        int top = Lua.Gettop(L);
        for (int iterator = 0; (iterator = Lua.Rawiter(L, Lua.Globalsindex, iterator)) >= 0;)
        {
            if (session.Vm.TryGetObjectUnchecked(L, -1) is { } value)
            {
                set.Add(Stack.ReadString(L, -2), value.Class.Name);
            }

            Lua.Settop(L, top);
        }

        Assert.Equal(set, new SortedDictionary<string, string>(ScriptSession.Globals.ToDictionary(g => g.Name, g => g.Type), StringComparer.Ordinal));
    }

    [Fact]
    public void TheDescriptionsNameMethodsThatExist()
    {
        ScriptSession.RegisterLibraries();
        RuntimeHelpers.RunClassConstructor(typeof(LuauVm).TypeHandle); // registers the methods written by hand
        foreach (HostGlobal global in ScriptSession.Globals.Where(g => g.Name != "world"))
        {
            ClassInfo info = TypeRegistry.GetClass(global.Type);
            foreach (Match call in Regex.Matches(global.Doc!, $@"`{global.Name}:(\w+)"))
            {
                Assert.True(info.Methods.Any(m => m.ScriptName == call.Groups[1].Value) || ScriptNatives.Of(global.Type).Any(m => m.Name == call.Groups[1].Value), $"{global.Name}:{call.Groups[1].Value}");
            }
        }
    }
}
