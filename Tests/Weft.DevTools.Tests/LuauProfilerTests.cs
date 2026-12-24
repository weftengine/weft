using System;
using System.Collections.Generic;
using Weft.Core.Diagnostics;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;

namespace Weft.DevTools.Tests;

/// <summary>The <c>profiler</c> table of Luau. No viewer is connected in a test, so what is checked is the API: the balance of zones, the errors, and that every function is safe when nothing is recorded.</summary>
public sealed class LuauProfilerTests : IDisposable
{
    private readonly LuauVm _vm;
    private readonly List<string> _printed = [];

    public LuauProfilerTests()
    {
        NativeRequirements.Require(typeof(Weft.Native.Luau.Lua).Assembly, "luau");
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(ProfilerLibrary).Module.ModuleHandle);
        _vm = new LuauVm(new LuauVmOptions { Output = (_, text, _) => _printed.Add(text) });
        ProfilerLibrary.EndFrame(); // another test's open zones
    }

    public void Dispose() => _vm.Dispose();

    private IReadOnlyList<Value> Run(string script) => _vm.Execute(_vm.BaseOwner, "=test", script);

    [Fact]
    public void EveryFunctionIsSafeWhenNothingIsRecorded()
    {
        IReadOnlyList<Value> result = Run("""
            local count = 0
            profiler.zone('work', function() count = count + 1 end)
            profiler.plot('enemies', 12)
            profiler.plot('enemies', 13.5)
            profiler.message('wave 3 began')
            return count, profiler.enabled()
            """);

        Assert.Equal(1, result[0].ToDouble());
        Assert.Equal(Profiler.Enabled, result[1].ToBool());
    }

    [Fact]
    public void ZonesNestAndAnEndOrAFinishWithoutABeginIsAnError()
    {
        Run("profiler.begin('outer'); profiler.begin('inner'); profiler['end'](); profiler.finish()"); // finish is end under a name that is not a keyword

        Assert.Contains("profiler.end has no profiler.begin", Assert.Throws<ScriptException>(() => Run("profiler['end']()")).Message);
        Assert.Contains("no profiler.begin", Assert.Throws<ScriptException>(() => Run("profiler.finish()")).Message);
    }

    [Fact]
    public void AnErrorInAZoneGoesOnAndTheZoneEnds()
    {
        IReadOnlyList<Value> result = Run("""
            local ok, message = pcall(profiler.zone, 'failing', function() error('boom') end)
            profiler.begin('after')
            profiler['end']()
            return ok, message
            """);
        Assert.False(result[0].ToBool());
        Assert.Contains("boom", result[1].ToStringValue());
    }

    [Fact]
    public void AZoneLeftOpenIsEndedAtTheEndOfTheFrame()
    {
        Run("profiler.begin('left open')");
        ProfilerLibrary.EndFrame();
        ProfilerLibrary.EndFrame(); // nothing left: no second warning, no error
        Assert.Throws<ScriptException>(() => Run("profiler['end']()"));
    }
}
