using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Reflection;
using Weft.Scripting.Debugging;
using Xunit;

namespace Weft.Scripting.Tests;

/// <summary>A VM with a debugger whose stops are handled by a script of actions: each stop runs the next one (with the debugger stopped), and goes on when it does not choose a step.</summary>
public sealed class DebugRun : IDisposable
{
    public DebugRun(IDebugPauseHost? host = null, int timeBudget = 0)
    {
        Fixture = new VmFixture(timeBudget: timeBudget);
        Folder = new ScriptFolder(Fixture);
        Debugger = Fixture.Vm.AttachDebugger(host);
        Debugger.Stopped += OnStopped;
        Debugger.Output += (category, text) => Console.Add(text);
    }

    public VmFixture Fixture { get; }

    public ScriptFolder Folder { get; }

    public LuauDebugger Debugger { get; }

    public List<StopInfo> Stops { get; } = [];

    public List<string> Console { get; } = [];

    /// <summary>A stop whose action chose no way of going on continues (false: it stays stopped until something else does, from another thread).</summary>
    public bool AutoContinue { get; set; } = true;

    /// <summary>What to do at the stops, in order; a stop past the end continues.</summary>
    public List<Action<LuauDebugger, StopInfo>> Actions { get; } = [];

    public string Path(string relative) => Folder.Root + "/" + relative;

    public void Write(string relative, string source) => Folder.Write(relative, source);

    public IReadOnlyList<BreakpointInfo> Break(string relative, params int[] lines) =>
        Debugger.SetBreakpoints(Path(relative), [.. lines.Select(line => new SourceBreakpoint(line))]);

    public IReadOnlyList<Value> Run(string relative = "main.luau") => Folder.RunMain(relative);

    public void On(params Action<LuauDebugger, StopInfo>[] actions) => Actions.AddRange(actions);

    private void OnStopped(StopInfo stop)
    {
        int index = Stops.Count;
        Stops.Add(stop);
        if (index < Actions.Count)
        {
            Actions[index](Debugger, stop);
        }

        if (AutoContinue && !Debugger.HasResumeChoice)
        {
            Debugger.Continue();
        }
    }

    public int TopLine() => Debugger.GetStack().First(f => !f.IsNative).Line;

    public IReadOnlyDictionary<string, string> Locals(int frame = 0)
    {
        IReadOnlyList<DebugScope> scopes = Debugger.GetScopes(frame == 0 ? Debugger.GetStack().First(f => !f.IsNative).Id : frame);
        return Debugger.GetVariables(scopes.First(s => s.Name == "Locals").Reference).ToDictionary(v => v.Name, v => v.Value);
    }

    public void Dispose()
    {
        Debugger.Dispose();
        Folder.Dispose();
        Fixture.Dispose();
    }
}

public class DebuggerTests
{
    private static Action<LuauDebugger, StopInfo> Go(Action<LuauDebugger> choose) => (d, _) => choose(d);

    [Fact]
    public void ABreakpointStopsOnItsLineAndTheLocalsAreThere()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "local x = 1\nlocal y = x + 2\nprint(y)\n");
        IReadOnlyList<BreakpointInfo> set = run.Break("main.luau", 3);
        Assert.False(set[0].Verified); // not loaded yet

        int line = 0;
        IReadOnlyDictionary<string, string>? locals = null;
        run.On((d, stop) =>
        {
            line = run.TopLine();
            locals = run.Locals();
        });
        run.Run();

        StopInfo stop = Assert.Single(run.Stops);
        Assert.Equal(StopReason.Breakpoint, stop.Reason);
        Assert.Equal(3, line);
        Assert.Equal("1", locals!["x"]);
        Assert.Equal("3", locals["y"]);
        Assert.Equal(["3"], run.Fixture.Output.Select(o => o.Text)); // continued: the script ran to its end
        Assert.True(run.Debugger.Breakpoints.Single().Verified);
    }

    [Fact]
    public void ABreakpointSetBeforeTheScriptLoadsBecomesVerifiedAndALineWithoutCodeMovesToTheNext()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "-- a comment\n\nlocal x = 1\nprint(x)\n");
        var changes = new List<BreakpointInfo>();
        run.Debugger.BreakpointChanged += (info, source) => changes.Add(info);
        BreakpointInfo before = run.Break("main.luau", 1).Single();
        Assert.False(before.Verified);
        Assert.Equal(1, before.Line);

        int line = 0;
        run.On(Go(d => line = run.TopLine()));
        run.Run();

        BreakpointInfo change = Assert.Single(changes);
        Assert.True(change.Verified);
        Assert.Equal(3, change.Line); // the first line with code at or after the one asked for
        Assert.Equal(before.Id, change.Id);
        Assert.Equal(3, line);
    }

    [Fact]
    public void ABreakpointInALoadedScriptIsVerifiedAtOnce()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "local function f()\n    return 1\nend\nreturn f\n");
        _ = run.Run();

        BreakpointInfo set = run.Break("main.luau", 2).Single();

        Assert.True(set.Verified);
        Assert.Equal(2, set.Line);
    }

    [Fact]
    public void AConditionAndAHitCountDecideWhichHitsStop()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "local total = 0\nfor i = 1, 10 do\n    total = total + i\nend\nprint(total)\n");
        var seen = new List<string>();
        run.Debugger.SetBreakpoints(run.Path("main.luau"),
        [
            new SourceBreakpoint(3, Condition: "i == 5"),
            new SourceBreakpoint(3, HitCondition: "==3"),
            new SourceBreakpoint(3, HitCondition: "%4"),
        ]);
        run.Actions.AddRange(Enumerable.Repeat(Go(d => seen.Add(run.Locals()["i"])), 10));
        run.Run();

        // the condition: i = 5. The third hit: i = 3. Every fourth hit: i = 4 and 8 (each hit is counted by every breakpoint that has it, a condition that fails does not count).
        Assert.Equal(["3", "4", "5", "8"], seen.OrderBy(int.Parse));
        Assert.Equal(["55"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void ALogPointPrintsItsMessageAndDoesNotStop()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "for i = 1, 3 do\n    local sq = i * i\n    print(sq)\nend\n");
        _ = run.Debugger.SetBreakpoints(run.Path("main.luau"), [new SourceBreakpoint(3, LogMessage: "i is {i} and sq is {sq}, {1 +}")]);

        run.Run();

        Assert.Empty(run.Stops);
        Assert.Equal(3, run.Console.Count);
        Assert.StartsWith("i is 1 and sq is 1, <", run.Console[0]);
        Assert.StartsWith("i is 3 and sq is 9, ", run.Console[2]);
        Assert.Equal(["1", "4", "9"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void HitConditionsAreRead()
    {
        Assert.True(LuauDebugger.HitConditionHolds("3", 3));
        Assert.True(LuauDebugger.HitConditionHolds("3", 4));
        Assert.False(LuauDebugger.HitConditionHolds("3", 2));
        Assert.True(LuauDebugger.HitConditionHolds("==3", 3));
        Assert.False(LuauDebugger.HitConditionHolds("==3", 4));
        Assert.True(LuauDebugger.HitConditionHolds("> 3", 4));
        Assert.True(LuauDebugger.HitConditionHolds("<= 3", 3));
        Assert.True(LuauDebugger.HitConditionHolds("%2", 4));
        Assert.False(LuauDebugger.HitConditionHolds("%2", 5));
        Assert.True(LuauDebugger.HitConditionHolds("nonsense", 1));
    }

    [Fact]
    public void ABreakpointInARequiredModuleStopsThereAndTheStackHasBothScripts()
    {
        using var run = new DebugRun();
        run.Write("lib.luau", "local M = {}\nfunction M.double(n)\n    local r = n * 2\n    return r\nend\nreturn M\n");
        run.Write("main.luau", "local lib = require('./lib')\nprint(lib.double(21))\n");
        _ = run.Break("lib.luau", 4);

        List<string> names = [];
        string? source = null;
        run.On(Go(d =>
        {
            IReadOnlyList<DebugFrame> stack = d.GetStack();
            names.AddRange(stack.Select(f => f.Name));
            source = stack[0].Source!.Path;
        }));
        run.Run();

        Assert.Equal(run.Path("lib.luau"), source);
        Assert.Equal("double", names[0]);
        Assert.Contains("(main chunk)", names);
        Assert.Equal(["42"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void StepOverInAndOutFollowTheCalls()
    {
        const string Script = "local function add(a, b)\n    local s = a + b\n    return s\nend\nlocal x = add(1, 2)\nlocal y = x * 2\nprint(y)\n";

        // Over: the call is one step.
        using (var run = new DebugRun())
        {
            run.Write("main.luau", Script);
            _ = run.Break("main.luau", 5);
            var lines = new List<(StopReason, int)>();
            void Record(LuauDebugger d, StopInfo s) => lines.Add((s.Reason, run.TopLine()));
            run.On((d, s) => { Record(d, s); d.StepOver(); }, (d, s) => { Record(d, s); d.StepOver(); }, (d, s) => { Record(d, s); });
            _ = run.Run();
            Assert.Equal([(StopReason.Breakpoint, 5), (StopReason.Step, 6), (StopReason.Step, 7)], lines);
            Assert.Equal(["6"], run.Fixture.Output.Select(o => o.Text));
        }

        // In, then out: into the function, and back to the line after the call.
        using (var run = new DebugRun())
        {
            run.Write("main.luau", Script);
            _ = run.Break("main.luau", 5);
            var lines = new List<(StopReason, int, string)>();
            void Record(LuauDebugger d, StopInfo s) => lines.Add((s.Reason, run.TopLine(), run.Debugger.GetStack()[0].Name));
            run.On((d, s) => { Record(d, s); d.StepIn(); }, (d, s) => { Record(d, s); d.StepOver(); }, (d, s) => { Record(d, s); d.StepOut(); }, (d, s) => Record(d, s));
            _ = run.Run();
            Assert.Equal([(StopReason.Breakpoint, 5, "(main chunk)"), (StopReason.Step, 2, "add"), (StopReason.Step, 3, "add"), (StopReason.Step, 6, "(main chunk)")], lines);
        }

        // Out of the function from its first line, and over its return.
        using (var run = new DebugRun())
        {
            run.Write("main.luau", Script);
            _ = run.Break("main.luau", 2);
            var lines = new List<(StopReason, int)>();
            void Record(LuauDebugger d, StopInfo s) => lines.Add((s.Reason, run.TopLine()));
            run.On((d, s) => { Record(d, s); d.StepOut(); }, (d, s) => Record(d, s));
            _ = run.Run();
            Assert.Equal([(StopReason.Breakpoint, 2), (StopReason.Step, 6)], lines);
        }
    }

    [Fact]
    public void AStepThatEndsTheCallbackStopsAtTheNextOneAndContinueTakesThePatchesAway()
    {
        using var rig = new BehaviourRig();
        LuauDebugger debugger = rig.Vm.AttachDebugger();
        string path = rig.Module("walker", "local M = {}\nfunction M.on_update(self, dt)\n    local a = 1\n    print('update ' .. a)\nend\nreturn M\n");
        _ = debugger.SetBreakpoints(path, [new SourceBreakpoint(3)]);
        var stops = new List<(StopReason, int)>();
        debugger.Stopped += stop =>
        {
            stops.Add((stop.Reason, debugger.GetStack().First(f => !f.IsNative).Line));
            if (stops.Count < 4)
            {
                debugger.StepOver();
            }
            else
            {
                debugger.Continue();
            }
        };
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{path}')");

        rig.Frame();  // the breakpoint on line 3, over to line 4, over to line 5 (the end of the function)
        rig.Frame();  // stepping over the end of the callback: the next line that runs anywhere is the breakpoint's line, in the next call
        int afterSteps = stops.Count;
        rig.Frame();  // continued: the breakpoint is the only stop left
        rig.Frame();

        Assert.Equal([(StopReason.Breakpoint, 3), (StopReason.Step, 4), (StopReason.Step, 5), (StopReason.Breakpoint, 3)], stops.Take(4)); // a line that is both a step end and a breakpoint reports the breakpoint
        Assert.Equal(4, afterSteps);
        Assert.Equal(6, stops.Count); // frames three and four stopped at the breakpoint only
        Assert.All(stops.Skip(4), stop => Assert.Equal(StopReason.Breakpoint, stop.Item1));
    }

    [Fact]
    public void SteppingOutOfACallbackStopsInTheNextOne()
    {
        using var rig = new BehaviourRig();
        LuauDebugger debugger = rig.Vm.AttachDebugger();
        string path = rig.Module("walker", "local M = {}\nfunction M.on_update(self, dt)\n    local a = 1\n    print('update ' .. a)\n    a = 2\nend\nreturn M\n");
        _ = debugger.SetBreakpoints(path, [new SourceBreakpoint(4)]);
        var stops = new List<(long, StopReason, int)>();
        debugger.Stopped += stop =>
        {
            stops.Add((rig.World.Frame, stop.Reason, debugger.GetStack().First(f => !f.IsNative).Line));
            if (stops.Count == 1)
            {
                debugger.StepOut();
            }
            else
            {
                debugger.Continue();
            }
        };
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{path}')");

        rig.Frame();
        rig.Frame();

        Assert.Equal([(1, StopReason.Breakpoint, 4), (2, StopReason.Step, 3), (2, StopReason.Breakpoint, 4)], stops);
    }

    [Fact]
    public void ABreakpointStopsInABehavioursUpdate()
    {
        using var rig = new BehaviourRig();
        LuauDebugger debugger = rig.Vm.AttachDebugger();
        string path = rig.Module("mover", "local M = {}\nfunction M.on_update(self, dt)\n    local step = dt * 60\n    print('moved ' .. string.format('%.1f', step))\nend\nreturn M\n");
        _ = debugger.SetBreakpoints(path, [new SourceBreakpoint(4)]);
        string? name = null;
        string? self = null;
        debugger.Stopped += stop =>
        {
            DebugFrame top = debugger.GetStack()[0];
            name = top.Name;
            DebugScope locals = debugger.GetScopes(top.Id).First(s => s.Name == "Locals");
            self = debugger.GetVariables(locals.Reference).First(v => v.Name == "self").Type;
            debugger.Continue();
        };
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{path}')");

        rig.Frame();

        Assert.Equal("on_update", name);
        Assert.NotNull(self);
        Assert.Equal(["moved 1.0"], rig.Log);
    }

    [Fact]
    public void BreakpointsSurviveAModulesHotReload()
    {
        using var run = new DebugRun();
        run.Write("lib.luau", "local M = {}\nfunction M.value()\n    return 1\nend\nreturn M\n");
        run.Write("main.luau", "local lib = require('./lib')\nprint(lib.value())\n");
        _ = run.Break("lib.luau", 3);
        int stops = 0;
        run.On(Go(d => stops++), Go(d => stops++));
        run.Run();
        Assert.Equal(1, stops);

        run.Write("lib.luau", "local M = {}\nfunction M.value()\n    local extra = 1\n    return 2 + extra\nend\nreturn M\n");
        ModuleReload reload = run.Fixture.Vm.ReloadModule(run.Path("lib.luau"));
        Assert.True(reload.Success, reload.Message);
        run.Write("second.luau", "local lib = require('./lib')\nprint(lib.value())\n");
        _ = run.Run("second.luau");

        Assert.Equal(2, stops); // the breakpoint on line 3 is in the new code, at the new line 3
        Assert.Equal(["1", "3"], run.Fixture.Output.Select(o => o.Text));
        Assert.Equal(3, run.Debugger.Breakpoints.Single().Line);
    }

    [Fact]
    public async System.Threading.Tasks.Task PauseStopsAtTheNextLineOfAScriptThatLoops()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "local n = 0\nwhile not done do\n    n = n + 1\nend\nprint(n > 0)\n");
        StopReason? reason = null;
        run.On(Go(d =>
        {
            reason = StopReason.Pause;
            DebugEvaluation set = d.Evaluate(0, "done = true");
            Assert.True(set.Success, set.Result);
        }));
        System.Threading.Tasks.Task requester = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(100, TestContext.Current.CancellationToken);
            run.Debugger.RequestPause();
        }, TestContext.Current.CancellationToken);

        run.Run();
        await requester;

        Assert.Equal(StopReason.Pause, Assert.Single(run.Stops).Reason);
        Assert.Equal(StopReason.Pause, reason);
        Assert.Single(run.Fixture.Output);
    }

    [Fact]
    public void AnUncaughtErrorStopsInTheFailingFrameWithItsMessage()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "local function boom(n)\n    local msg = 'bad ' .. n\n    error(msg)\nend\nboom(7)\n");
        run.Debugger.SetExceptionBreakpoints(ExceptionStops.Uncaught);
        string? frame = null;
        int line = 0;
        string? message = null;
        string? msg = null;
        run.On(Go(d =>
        {
            DebugFrame top = d.GetStack()[0];
            frame = top.Name;
            line = top.Line;
            message = d.ExceptionText;
            msg = run.Locals()["msg"];
        }));

        ScriptException error = Assert.Throws<ScriptException>(() => run.Run());

        Assert.Equal(StopReason.Exception, Assert.Single(run.Stops).Reason);
        Assert.Equal("boom", frame);
        Assert.Equal(3, line);
        Assert.Contains("bad 7", message);
        Assert.Equal("\"bad 7\"", msg);
        Assert.Contains("bad 7", error.Message);
    }

    [Fact]
    public void WithoutAnErrorStopAnErrorDoesNotStop()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "error('plain')\n");

        _ = Assert.Throws<ScriptException>(() => run.Run());

        Assert.Empty(run.Stops);
    }

    [Fact]
    public void AllErrorsStopsInsideAPcallWhenTheCodeRunsInATask()
    {
        using var run = new DebugRun();
        run.Debugger.SetExceptionBreakpoints(ExceptionStops.All);
        string? frame = null;
        run.On(Go(d => frame = d.GetStack()[0].Name));

        _ = run.Fixture.Run("task.spawn(function()\n    local ok, e = pcall(function()\n        local v = nil\n        return v.field\n    end)\n    print(ok)\nend)");

        StopInfo stop = Assert.Single(run.Stops);
        Assert.Equal(StopReason.Exception, stop.Reason);
        Assert.Contains("field", stop.Text);
        Assert.Equal(["false"], run.Fixture.Output.Select(o => o.Text));
        _ = frame;
    }

    [Fact]
    public void TheTimeBudgetDoesNotRunWhileTheGameIsStopped()
    {
        using var run = new DebugRun(timeBudget: 150);
        run.Write("main.luau", "local x = 1\nprint(x)\n");
        _ = run.Break("main.luau", 2);
        run.On(Go(d => System.Threading.Thread.Sleep(600)));

        _ = run.Run(); // would be "script exceeded its time budget" if the clock had run

        Assert.Equal(["1"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void AStopInsideAnotherCallStopsTheClockOfBoth()
    {
        using var run = new DebugRun(timeBudget: 150);
        run.Fixture.Vm.SetGlobal("pet", new Animal());
        run.Write("main.luau", "pet.died:connect(function()\n    print('in')\nend)\npet:kill()\nfor i = 1, 1000 do end\nprint('out')\n");
        _ = run.Break("main.luau", 2);
        run.On(Go(d => System.Threading.Thread.Sleep(600)));

        _ = run.Run();

        Assert.Equal(["in", "out"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void VariablesShowLocalsUpvaluesTablesVectorsAndEngineObjects()
    {
        using var rig = new BehaviourRig();
        LuauDebugger debugger = rig.Vm.AttachDebugger();
        string path = rig.Module("vars", "local counter = 7\nlocal M = {}\nfunction M.on_update(self, dt)\n    local pos = Vector3(1, 2.5, 3)\n    local list = {}\n    for i = 1, 250 do list[i] = i * 10 end\n    local named = { alpha = 1, beta = 'two', [10] = true }\n    local w = world\n    counter = counter + 1\n    print(counter, pos, #list, named, w)\nend\nreturn M\n");
        _ = debugger.SetBreakpoints(path, [new SourceBreakpoint(10)]);
        var seen = new Dictionary<string, string>();
        IReadOnlyList<DebugVariable>? page = null;
        IReadOnlyList<DebugVariable>? tail = null;
        IReadOnlyList<DebugVariable>? namedFields = null;
        IReadOnlyList<DebugVariable>? worldProperties = null;
        IReadOnlyList<DebugVariable>? positionParts = null;
        IReadOnlyList<DebugVariable>? upvalues = null;
        debugger.Stopped += stop =>
        {
            DebugFrame top = debugger.GetStack()[0];
            IReadOnlyList<DebugScope> scopes = debugger.GetScopes(top.Id);
            IReadOnlyList<DebugVariable> locals = debugger.GetVariables(scopes.First(s => s.Name == "Locals").Reference);
            foreach (DebugVariable variable in locals)
            {
                seen[variable.Name] = variable.Value;
            }

            DebugVariable list = locals.First(v => v.Name == "list");
            page = debugger.GetVariables(list.Reference, 0, 5, "indexed");
            tail = debugger.GetVariables(list.Reference, 248, 10, "indexed");
            namedFields = debugger.GetVariables(locals.First(v => v.Name == "named").Reference);
            worldProperties = debugger.GetVariables(locals.First(v => v.Name == "w").Reference);
            positionParts = debugger.GetVariables(locals.First(v => v.Name == "pos").Reference);
            upvalues = debugger.GetVariables(scopes.First(s => s.Name == "Upvalues").Reference);
            seen["list.count"] = list.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            seen["list.indexed"] = list.IndexedCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            debugger.Continue();
        };
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{path}')");

        rig.Frame();

        Assert.Equal("Vector3(1, 2.5, 3)", seen["pos"]);
        Assert.Equal("table (250)", seen["list"]);
        Assert.Equal("250", seen["list.count"]);
        Assert.Equal("250", seen["list.indexed"]);
        Assert.Equal("World", seen["w"]);
        Assert.Equal(["[1]", "[2]", "[3]", "[4]", "[5]"], page!.Select(v => v.Name));
        Assert.Equal(["10", "20", "30", "40", "50"], page!.Select(v => v.Value));
        Assert.Equal(["[249]", "[250]"], tail!.Select(v => v.Name));
        Assert.Equal(["[10]", "alpha", "beta"], namedFields!.Select(v => v.Name));
        Assert.Equal(["true", "1", "\"two\""], namedFields!.Select(v => v.Value));
        Assert.Equal(["x", "y", "z"], positionParts!.Select(v => v.Name));
        Assert.Equal("2.5", positionParts![1].Value);
        Assert.NotEmpty(worldProperties!);
        Assert.Equal("counter", Assert.Single(upvalues!, v => v.Name == "counter").Name);
        Assert.Equal("8", Assert.Single(upvalues!, v => v.Name == "counter").Value);
    }

    [Fact]
    public void EvaluateSeesLocalsAndGlobalsAndAssignmentsReachThem()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "total = 100\nlocal base = tonumber('5')\nlocal name = 'ada'\nprint(base, total)\n");
        _ = run.Break("main.luau", 4);
        var results = new List<DebugEvaluation>();
        run.On(Go(d =>
        {
            results.Add(d.Evaluate(0, "base * 2 + total"));
            results.Add(d.Evaluate(0, "name .. '!'"));
            results.Add(d.Evaluate(0, "Vector3(base, 0, 0).x"));
            results.Add(d.Evaluate(0, "math.max(base, 9)"));
            results.Add(d.Evaluate(0, "nothing.here"));
            results.Add(d.Evaluate(0, "base = base + 1"));      // a statement: the local changes
            results.Add(d.Evaluate(0, "total = 7"));            // a global of the script
            results.Add(d.Evaluate(0, "(("));
        }));
        run.Run();

        Assert.Equal(["110", "\"ada!\"", "5", "9"], results.Take(4).Select(r => r.Result));
        Assert.All(results.Take(4), r => Assert.True(r.Success));
        Assert.False(results[4].Success);
        Assert.Contains("attempt to index nil", results[4].Result);
        Assert.True(results[5].Success);
        Assert.True(results[6].Success);
        Assert.False(results[7].Success);
        Assert.Equal(["6\t7"], run.Fixture.Output.Select(o => o.Text)); // the script saw both assignments
    }

    [Fact]
    public void EvaluatingChangesNothingThatTheCodeDoesNotAssign()
    {
        using var run = new DebugRun();
        run.Write("main.luau", """
            gone = 'global'
            local x, hidden, count = 1, 'up', 0
            local function add() count += 1 return count end
            local function inner()
                local outer = hidden local hidden, gone = 'local', nil
                print(x, hidden, count)
                return gone
            end
            x += 0 hidden ..= ''
            do
                local x = tonumber('2')
                print(x)
                inner()
            end
            local function keep() return hidden end
            print(x, keep(), count)
            """);
        _ = run.Break("main.luau", 6, 12);
        var results = new List<DebugEvaluation>();
        run.On(
            Go(d => results.AddRange([d.Evaluate(0, "x"), d.Evaluate(0, "add()")])),                                        // line 12: the outer x is 1, and the call changed count
            Go(d => results.AddRange([d.Evaluate(0, "hidden"), d.Evaluate(0, "gone"), d.Evaluate(0, "gone == nil and add")]))); // line 6: `gone` is the local, which holds nil

        run.Run();

        Assert.Equal(["2", "1", "\"local\"", "nil", "nil"], results.Select(r => r.Result));
        Assert.Equal(["2", "1\tlocal\t1", "1\tup\t1"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void SetVariableChangesWhatTheScriptThenSees()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "local n = tonumber('1')\nlocal t = { a = 1, 10 }\nn = n * 1 -- assigned: Luau shares the variable with the closure (a never assigned local is copied into it)\nlocal function up() return n end\nlocal s = ('x'):lower()\nprint(n, t.a, t[1], s, up())\n");
        _ = run.Break("main.luau", 6);
        var answers = new List<DebugEvaluation>();
        run.On(Go(d =>
        {
            DebugFrame top = d.GetStack()[0];
            IReadOnlyList<DebugScope> scopes = d.GetScopes(top.Id);
            IReadOnlyList<DebugVariable> locals = d.GetVariables(scopes[0].Reference);
            answers.Add(d.SetVariable(scopes[0].Reference, "n", "41 + 1"));
            answers.Add(d.SetVariable(scopes[0].Reference, "s", "'changed'"));
            int table = locals.First(v => v.Name == "t").Reference;
            _ = d.GetVariables(table);
            answers.Add(d.SetVariable(table, "a", "n * 2"));
            answers.Add(d.SetVariable(table, "[1]", "'one'"));
            answers.Add(d.SetVariable(scopes[0].Reference, "nope", "1"));
            answers.Add(d.SetVariable(scopes[0].Reference, "n", "(("));
        }));
        run.Run();

        Assert.All(answers.Take(4), a => Assert.True(a.Success, a.Result));
        Assert.False(answers[4].Success);
        Assert.False(answers[5].Success);
        Assert.Equal(["42\t84\tone\tchanged\t42"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void ABreakpointInAFunctionThatReturnsLeavesTheNativeFramesOutOfTheScopes()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "local function f()\n    local inner = 1\n    return inner\nend\nprint(pcall(f))\n");
        _ = run.Break("main.luau", 3);
        IReadOnlyList<DebugFrame>? stack = null;
        IReadOnlyList<DebugScope>? nativeScopes = null;
        run.On(Go(d =>
        {
            stack = d.GetStack();
            nativeScopes = d.GetScopes(stack.First(f => f.IsNative).Id);
        }));

        run.Run();

        Assert.Equal("f", stack![0].Name);
        Assert.Contains(stack, f => f.IsNative && f.Name.StartsWith("[C] pcall", StringComparison.Ordinal));
        Assert.Empty(nativeScopes!);
        Assert.Equal(["true\t1"], run.Fixture.Output.Select(o => o.Text));
    }

    [Fact]
    public void DetachingATheStoppedGameLetsItGoOnWithoutBreakpoints()
    {
        using var run = new DebugRun();
        run.Write("main.luau", "for i = 1, 3 do\n    print(i)\nend\n");
        _ = run.Break("main.luau", 2);
        run.On(Go(d => d.Detach()));

        run.Run();

        Assert.Single(run.Stops);
        Assert.Equal(["1", "2", "3"], run.Fixture.Output.Select(o => o.Text));
        Assert.Empty(run.Debugger.Breakpoints);
    }

    [Fact]
    public async System.Threading.Tasks.Task RequestsPostedFromAnotherThreadAreServedWhileTheGameIsStopped()
    {
        using var run = new DebugRun { AutoContinue = false };
        run.Write("main.luau", "local x = tonumber('5')\nprint(x)\n");
        _ = run.Break("main.luau", 2);
        string? seen = null;
        var worker = new System.Threading.Tasks.TaskCompletionSource();
        run.Debugger.Stopped += stop =>
        {
            // On another thread: a request that waits for the VM's thread, which is in the stop's loop.
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                run.Debugger.Post(() =>
                {
                    seen = run.Debugger.Evaluate(0, "x").Result;
                    run.Debugger.Continue();
                    worker.SetResult();
                });
            }, TestContext.Current.CancellationToken);
        };

        _ = run.Run();

        await worker.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("5", seen);
    }
}
