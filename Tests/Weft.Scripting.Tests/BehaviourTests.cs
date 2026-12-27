using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Scripting.Tests;

/// <summary>A VM, a world and a behaviour host over a folder of modules: what a running game has, without a session. A frame is <c>world.Progress</c>.</summary>
public sealed class BehaviourRig : IDisposable
{
    private readonly bool _owns = true;

    public BehaviourRig(VmFixture? fixture = null)
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Fixture = fixture ?? new VmFixture();
        Folder = new ScriptFolder(Fixture);
        World = new World();
        Fixture.Vm.SetGlobal("world", World);
        Host = new BehaviourHost(Fixture.Vm, World);
    }

    /// <summary>Another world and host over the same VM and modules (a scene loaded somewhere else); what scripts call <c>world</c> is the newest one.</summary>
    public BehaviourRig(BehaviourRig other)
    {
        _owns = false;
        Fixture = other.Fixture;
        Folder = other.Folder;
        World = new World();
        Fixture.Vm.SetGlobal("world", World);
        Host = new BehaviourHost(Fixture.Vm, World);
    }

    public VmFixture Fixture { get; }

    public ScriptFolder Folder { get; }

    public World World { get; }

    public BehaviourHost Host { get; }

    public LuauVm Vm => Fixture.Vm;

    /// <summary>What scripts printed so far.</summary>
    public IReadOnlyList<string> Log => [.. Fixture.Output.Select(o => o.Text)];

    public void ClearLog() => Fixture.Output.Clear();

    public string Module(string name, string source)
    {
        Folder.Write(name + ".luau", source);
        return Folder.Root + "/" + name + ".luau";
    }

    public void Frame(float dt = 1f / 60f) => World.Progress(dt);

    public IReadOnlyList<Value> Run(string source) => Fixture.Run(source);

    public void Dispose()
    {
        Host.Dispose();
        World.Dispose();
        if (_owns)
        {
            Folder.Dispose();
            Fixture.Dispose();
        }
    }
}

[Collection("Global log")]
public class BehaviourTests
{
    private const string Lifecycle = """
        local M = {}
        M.properties = { speed = 90 }
        function M.on_awake(self) print("awake") end
        function M.on_enable(self) print("enable") end
        function M.on_disable(self) print("disable") end
        function M.on_start(self) print("start") end
        function M.on_fixed_update(self, dt) print("fixed") end
        function M.on_update(self, dt) print("update") end
        function M.on_late_update(self, dt) print("late") end
        function M.on_destroy(self) print("destroy") end
        return M
        """;

    [Fact]
    public void AnInstanceLivesThroughItsCallbacksInOrder()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("life", Lifecycle);

        rig.Run($"local e = world:create_entity('a') world:add_behaviour(e, '{path}')");
        Assert.Equal(["awake", "enable"], rig.Log);

        rig.ClearLog();
        rig.Host.FixedUpdate(0.02f);
        rig.Frame();
        Assert.Equal(["start", "fixed", "update", "late"], rig.Log);

        rig.ClearLog();
        rig.Run("world:destroy(world:lookup('a'))");
        Assert.Equal(["disable", "destroy"], rig.Log);
    }

    [Fact]
    public void AFrameRunsFixedThenUpdateThenLateUpdateForEveryInstanceInEntityOrder()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("order", """
            local M = {}
            function M.on_fixed_update(self, dt) print("fixed " .. world:get_name(self.entity)) end
            function M.on_update(self, dt) print("update " .. world:get_name(self.entity)) end
            function M.on_late_update(self, dt) print("late " .. world:get_name(self.entity)) end
            return M
            """);
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{path}') world:add_behaviour(world:create_entity('b'), '{path}')");
        rig.ClearLog();

        rig.Host.FixedUpdate(0.02f);
        rig.Frame();

        Assert.Equal(["fixed a", "fixed b", "update a", "update b", "late a", "late b"], rig.Log);
    }

    [Fact]
    public void AModuleWithoutACallbackIsNeverCalledForIt()
    {
        using var rig = new BehaviourRig();
        string onlyStart = rig.Module("only_start", "local M = {} function M.on_start(self) print('start') end return M");
        string updating = rig.Module("updating", "local M = {} function M.on_update(self, dt) print('u') end return M");
        rig.Run($"for i = 1, 5 do local e = world:create_entity() world:add_behaviour(e, '{onlyStart}') world:add_behaviour(e, '{updating}') end");
        rig.Frame();

        Assert.Equal(5, rig.Host.UpdateCount);
        Assert.Equal(10, rig.Host.InstanceCount);
        Assert.Equal(5, rig.Log.Count(l => l == "start"));   // on_start runs once even when the module has no update
        Assert.Equal(5, rig.Log.Count(l => l == "u"));
    }

    [Fact]
    public void SeveralBehavioursOnOneEntityRunInTheOrderTheyWereAdded()
    {
        using var rig = new BehaviourRig();
        string a = rig.Module("first", "local M = {} function M.on_update(self, dt) print('first') end return M");
        string b = rig.Module("second", "local M = {} function M.on_update(self, dt) print('second') end return M");
        rig.Run($"local e = world:create_entity() world:add_behaviour(e, '{b}') world:add_behaviour(e, '{a}')");
        rig.Frame();

        Assert.Equal(["second", "first"], rig.Log);
    }

    [Fact]
    public void PropertiesStartAsTheModuleSaysAndTakeWhatTheScriptGives()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("props", """
            local M = {}
            M.properties = {
                speed = 90,
                loop = true,
                axis = vector.create(0, 1, 0),
                tint = { type = "color", default = vector.create(1, 0.5, 0) },
                target = { type = "entity" },
                count = { type = "int", default = 3, min = 0, max = 10 },
                label = "hello",
            }
            return M
            """);
        IReadOnlyList<Value> r = rig.Run($$"""
            local e = world:create_entity()
            local a = world:add_behaviour(e, '{{path}}')
            local f = world:add_behaviour(world:create_entity(), '{{path}}', { speed = 5, count = 7 })
            return a.speed, a.loop, a.axis, a.tint, a.target, a.count, a.label, f.speed, f.count, a.entity == e
            """);

        Assert.Equal(90, r[0].ToDouble());
        Assert.True(r[1].ToBool());
        Assert.Equal(new Vector3(0, 1, 0), r[2].ToVector3());
        Assert.Equal(new Vector3(1, 0.5f, 0), r[3].ToVector3());
        Assert.Equal(0, r[4].ToDouble());
        Assert.Equal(3, r[5].ToDouble());
        Assert.Equal("hello", r[6].ToStringValue());
        Assert.Equal(5, r[7].ToDouble());
        Assert.Equal(7, r[8].ToDouble());
        Assert.True(r[9].ToBool());

        ComponentInfo info = rig.World.Components.Single(c => c.IsBehaviour);
        Assert.Equal("Props", info.Name);
        Assert.Equal(["axis", "count", "enabled", "loop", "speed", "target", "tint"], info.Fields.Select(f => f.Name));
        Assert.True(info.FindField("tint")!.Meta!.Color);
        Assert.Equal(10, info.FindField("count")!.Meta!.Max);
    }

    [Fact]
    public void AnEditToTheComponentReachesSelfAndEnabledIsOnEnableAndOnDisable()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("toggle", """
            local M = {}
            M.properties = { speed = 1 }
            function M.on_enable(self) print("enable " .. self.speed) end
            function M.on_disable(self) print("disable") end
            function M.on_update(self, dt) print("update " .. self.speed) end
            return M
            """);
        rig.Run($"world:add_behaviour(world:create_entity('t'), '{path}')");
        rig.Frame();
        rig.ClearLog();

        rig.Run("world:set(world:lookup('t'), world:component('Toggle'), { speed = 4 })");
        rig.Frame();
        rig.Run($"world:set_behaviour_enabled(world:lookup('t'), '{path}', false)");
        rig.Frame();
        rig.Run($"world:set_behaviour_enabled(world:lookup('t'), '{path}', true)");
        rig.Frame();

        Assert.Equal(["update 4", "disable", "enable 4", "update 4"], rig.Log);
    }

    [Fact]
    public void ABehaviourAddedOrRemovedDuringACallbackOrDestroyedDuringUpdateIsHandled()
    {
        using var rig = new BehaviourRig();
        string child = rig.Module("child", "local M = {} function M.on_awake(self) print('child awake') end function M.on_start(self) print('child start') end function M.on_update(self, dt) print('child update') end function M.on_destroy(self) print('child destroy') end return M");
        string parent = rig.Module("parent", $$"""
            local M = {}
            function M.on_update(self, dt)
                print("parent update")
                if not self.done then
                    self.done = true
                    world:add_behaviour(world:create_entity(), '{{child}}')
                else
                    world:destroy(self.entity)
                end
            end
            function M.on_destroy(self) print("parent destroy") end
            return M
            """);
        rig.Run($"world:add_behaviour(world:create_entity('p'), '{parent}')");

        rig.Frame();
        Assert.Equal(["parent update", "child awake"], rig.Log);   // awake at once; start and update wait for the next frame

        rig.ClearLog();
        rig.Frame();
        Assert.Equal(["child start", "parent update", "parent destroy", "child update"], rig.Log);
        Assert.Equal(1, rig.Host.InstanceCount);
    }

    [Fact]
    public void RemovingABehaviourEndsItAndGetBehaviourFindsWhatIsThere()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("gone", "local M = {} function M.on_destroy(self) print('destroy') end return M");
        IReadOnlyList<Value> r = rig.Run($"""
            local e = world:create_entity()
            local a = world:add_behaviour(e, '{path}')
            local same = world:get_behaviour(e, '{path}') == a
            world:remove_behaviour(e, '{path}')
            return same, world:get_behaviour(e, '{path}') == nil
            """);

        Assert.True(r[0].ToBool());
        Assert.True(r[1].ToBool());
        Assert.Equal(["destroy"], rig.Log);
        Assert.Equal(0, rig.Host.InstanceCount);
    }

    [Fact]
    public void AnErrorInACallbackLogsOnceNamesTheInstanceAndDisablesOnlyThatInstance()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("fragile", "local M = {} function M.on_update(self, dt) if world:get_name(self.entity) == 'bad' then error('boom') end print('ok ' .. world:get_name(self.entity)) end return M");
        rig.Run($"world:add_behaviour(world:create_entity('bad'), '{path}') world:add_behaviour(world:create_entity('good'), '{path}')");
        rig.Frame();
        rig.Frame();
        rig.Frame();

        Assert.Equal(["ok good", "ok good", "ok good"], rig.Log);
        Assert.Equal(1, rig.Host.UpdateCount);
        BehaviourModule module = rig.Vm.Behaviours.Loaded.Single();
        Assert.True(rig.Host.HasFailed(rig.World.Lookup("bad"), module));
        Assert.False(rig.Host.HasFailed(rig.World.Lookup("good"), module));
    }

    [Fact]
    public void PropertiesAreSavedInTheSceneAndComeBackInAnotherWorld()
    {
        using var first = new BehaviourRig();
        string path = first.Module("props", """
            local M = {}
            M.properties = { speed = 90, target = { type = "entity" }, tint = { type = "color", default = vector.create(1, 1, 1) } }
            function M.on_awake(self) print("awake " .. self.speed) end
            return M
            """);
        first.Run($$"""
            local a = world:create_entity("a")
            local b = world:create_entity("b")
            world:add_behaviour(a, '{{path}}', { speed = 12, target = b, tint = vector.create(0, 1, 0) })
            world:set_behaviour_enabled(a, '{{path}}', false)
            """);
        string scene = first.World.SaveScene();

        Assert.Contains("module=", scene, StringComparison.Ordinal);
        Assert.Contains("<Props ", scene, StringComparison.Ordinal);

        using var second = new BehaviourRig(first);
        second.ClearLog();
        second.World.LoadScene(scene);
        second.Host.Flush();
        IReadOnlyList<Value> r = second.Run($$"""
            local a = world:lookup("a")
            local i = world:get_behaviour(a, '{{path}}')
            return i.speed, i.target == world:lookup("b"), i.tint, world:get(a, world:component("Props")).enabled
            """);

        Assert.Equal(12, r[0].ToDouble());
        Assert.True(r[1].ToBool());
        Assert.Equal(new Vector3(0, 1, 0), r[2].ToVector3());
        Assert.False(r[3].ToBool());
        Assert.Equal(["awake 12"], second.Log);   // awake even when disabled, enable not
        Assert.Equal(scene, second.World.SaveScene());
    }

    [Fact]
    public void AReloadedModuleKeepsTheInstancesFieldsAndTheScenesValuesAndGivesNewPropertiesTheirDefaults()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("grow", """
            local M = {}
            M.properties = { speed = 1, gone = 5 }
            function M.on_update(self, dt) self.counter = (self.counter or 0) + 1 print("old " .. self.counter .. " " .. self.speed) end
            return M
            """);
        rig.Run($$"""world:add_behaviour(world:create_entity("g"), '{{path}}', { speed = 7 })""");
        rig.Frame();
        rig.Frame();
        rig.ClearLog();

        rig.Module("grow", """
            local M = {}
            M.properties = { speed = 2, extra = 40 }
            function M.on_update(self, dt) self.counter = self.counter + 1 print("new " .. self.counter .. " " .. self.speed .. " " .. self.extra .. " " .. tostring(self.gone)) end
            return M
            """);
        ModuleReload reload = rig.Vm.ReloadModule(path);
        rig.Frame();

        Assert.True(reload.Success, reload.Message);
        Assert.Equal(["new 3 7 40 nil"], rig.Log);   // the counter lives on, the scene's 7 stays over the new default 2, `extra` starts at its default, `gone` is gone
    }

    [Fact]
    public void ReloadingAModuleThatFailedEnablesItsInstanceAgain()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("flaky", "local M = {} function M.on_update(self, dt) error('bug') end return M");
        rig.Run($"world:add_behaviour(world:create_entity(), '{path}')");
        rig.Frame();
        Assert.Equal(0, rig.Host.UpdateCount);

        rig.Module("flaky", "local M = {} function M.on_update(self, dt) print('fixed') end return M");
        _ = rig.Vm.ReloadModule(path);
        rig.Frame();

        Assert.Equal(["fixed"], rig.Log);
    }

    [Fact]
    public void AModulesOwnerBudgetAppliesToItsBehavioursAndOnlyToThem()
    {
        using var fixture = new VmFixture(ownerOfModule: path => path.EndsWith("slow.luau", StringComparison.Ordinal) ? slowOwner : null);
        slowOwner = fixture.Vm.CreateOwner("slowbehaviour", isMod: true, timeBudgetMilliseconds: 30);
        using var rig = new BehaviourRig(fixture);
        string slow = rig.Module("slow", "local M = {} function M.on_update(self, dt) while true do end end return M");
        string fine = rig.Module("fine", "local M = {} function M.on_update(self, dt) print('fine') end return M");
        rig.Run($"local e = world:create_entity() world:add_behaviour(e, '{slow}') world:add_behaviour(e, '{fine}')");

        rig.Frame();
        rig.Frame();

        Assert.Equal(["fine", "fine"], rig.Log);
        Assert.Equal(1, rig.Host.UpdateCount);
    }

    [Fact]
    public void TheBehavioursOfAModDoNotTakeMuchMoreThanOneBudgetOfAFrame()
    {
        using var fixture = new VmFixture(ownerOfModule: path => path.EndsWith("slow.luau", StringComparison.Ordinal) ? slowOwner : null);
        slowOwner = fixture.Vm.CreateOwner("slowbehaviour", isMod: true, timeBudgetMilliseconds: 100);
        using var rig = new BehaviourRig(fixture);
        string slow = rig.Module("slow", "local M = {} function M.on_update(self, dt) print('slow') local t = os.clock() while os.clock() - t < 0.03 do end end return M");
        string fine = rig.Module("fine", "local M = {} function M.on_update(self, dt) print('fine') end return M");
        rig.Run($"for i = 1, 12 do local e = world:create_entity() world:add_behaviour(e, '{slow}') world:add_behaviour(e, '{fine}') end");

        for (int frame = 0; frame < 2; frame++) // none is disabled: the next frame runs them again
        {
            rig.ClearLog();
            rig.Frame();
            Assert.InRange(rig.Log.Count(l => l == "slow"), 1, 6);
            Assert.Equal(12, rig.Log.Count(l => l == "fine"));
        }
    }

    private static ScriptOwner? slowOwner;

    [Fact]
    public void LateUpdateSeesTheWorldTransformsOfThisFramesUpdatesAndWhatItMovesIsComposedBeforeTheFrameEnds()
    {
        using var rig = new BehaviourRig();
        string mover = rig.Module("mover", """
            local M = {}
            function M.on_update(self, dt)
                local t = world:get(self.entity, world:component("Transform"))
                world:set(self.entity, world:component("Transform"), { Position = t.Position + vector.create(1, 0, 0) })
            end
            return M
            """);
        string follow = rig.Module("follow", """
            local M = {}
            M.properties = { target = { type = "entity" }, offset = vector.create(10, 0, 0) }
            function M.on_late_update(self, dt)
                local at = world:get(self.target, world:component("WorldTransform")).Position
                world:set(self.entity, world:component("Transform"), { Position = at + self.offset })
            end
            return M
            """);
        rig.Run($$"""
            local transform = world:component("Transform")
            local target = world:create_entity("target")
            local camera = world:create_entity("camera")
            world:set(target, transform, { Scale = vector.create(1, 1, 1) })
            world:set(camera, transform, { Scale = vector.create(1, 1, 1) })
            world:add_behaviour(target, '{{mover}}')
            world:add_behaviour(camera, '{{follow}}', { target = target })
            """);

        rig.Frame();

        Entity camera = rig.World.Lookup("camera");
        Assert.Equal(11, rig.World.Get<WorldTransform>(camera).Position.X);   // the target's 1 this frame, plus 10: not last frame's 0
        Assert.Equal(1, rig.World.Get<WorldTransform>(rig.World.Lookup("target")).Position.X);
    }

    [Fact]
    public void AWorldWithoutAHostRunsNoBehaviours()
    {
        using var fixture = new VmFixture();
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var folder = new ScriptFolder(fixture);
        using var world = new World();
        fixture.Vm.SetGlobal("world", world);
        folder.Write("quiet.luau", "local M = {} function M.on_update(self, dt) print('ran') end return M");

        ScriptException e = Assert.Throws<ScriptException>(() => fixture.Run($"world:add_behaviour(world:create_entity(), '{folder.Root}/quiet.luau')"));
        world.Progress(0.016f);

        Assert.Contains("do not run in this world", e.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Output);
    }

    [Fact]
    public void AGameThatEndsDestroysItsBehaviours()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("ending", "local M = {} function M.on_destroy(self) print('bye') end return M");
        rig.Run($"world:add_behaviour(world:create_entity(), '{path}')");

        rig.Host.Shutdown();

        Assert.Equal(["bye"], rig.Log);
        rig.Frame();
        Assert.Equal(["bye"], rig.Log);
    }

    [Fact]
    public void ContactAndSensorCallbacksReachBothEntities()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("touch", """
            local M = {}
            function M.on_contact_began(self, other, point, normal) print("began " .. world:get_name(self.entity) .. " " .. world:get_name(other) .. " " .. normal.y) end
            function M.on_contact_ended(self, other) print("ended " .. world:get_name(self.entity)) end
            function M.on_sensor_entered(self, other) print("in " .. world:get_name(self.entity) .. " " .. world:get_name(other)) end
            function M.on_sensor_exited(self, other) print("out " .. world:get_name(self.entity)) end
            return M
            """);
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{path}') world:add_behaviour(world:create_entity('b'), '{path}')");
        Entity a = rig.World.Lookup("a");
        Entity b = rig.World.Lookup("b");

        rig.Host.ContactBegan(a, b, new Weft.Core.Numerics.Double3(1, 2, 3), new Vector3(0, 1, 0));
        rig.Host.ContactEnded(a, b);
        rig.Host.SensorEntered(a, b);
        rig.Host.SensorExited(a, b);

        Assert.Equal(["began a b 1", "began b a -1", "ended a", "ended b", "in a b", "in b a", "out a", "out b"], rig.Log);
    }

    [Fact]
    public void CollisionAndTriggerCallbacksGetTheOtherEntityAndAContactTable()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("hit", """
            local M = {}
            function M.on_collision_enter(self, other, contact)
                print("enter " .. world:get_name(self.entity) .. " " .. world:get_name(other) .. " " .. contact.normal.y .. " " .. contact.point.z .. " " .. contact.speed .. " [" .. contact.surface .. "]")
            end
            function M.on_collision_exit(self, other) print("exit " .. world:get_name(self.entity) .. " " .. world:get_name(other)) end
            function M.on_trigger_enter(self, other) print("trigger in " .. world:get_name(self.entity) .. " " .. world:get_name(other)) end
            function M.on_trigger_exit(self, other) print("trigger out " .. world:get_name(self.entity) .. " " .. world:get_name(other)) end
            return M
            """);
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{path}') world:add_behaviour(world:create_entity('b'), '{path}')");
        Entity a = rig.World.Lookup("a");
        Entity b = rig.World.Lookup("b");

        rig.Host.ContactBegan(a, b, new Weft.Core.Numerics.Double3(1, 2, 3), new Vector3(0, 1, 0), 4.5f, "wood", "stone");
        rig.Host.ContactEnded(a, b);
        rig.Host.SensorEntered(a, b);
        rig.Host.SensorExited(a, b);

        // Each side sees the normal from itself toward the other, and the other's surface.
        Assert.Equal(
            ["enter a b 1 3 4.5 [stone]", "enter b a -1 3 4.5 [wood]", "exit a b", "exit b a", "trigger in a b", "trigger in b a", "trigger out a b", "trigger out b a"],
            rig.Log);
    }

    [Fact]
    public void AnEntityWantsContactEventsOnlyWhileABehaviourOnItListensToCollisions()
    {
        using var rig = new BehaviourRig();
        string listens = rig.Module("listens", "local M = {} function M.on_collision_enter(self, other, contact) end return M");
        string older = rig.Module("older", "local M = {} function M.on_contact_ended(self, other) end return M");
        string triggers = rig.Module("triggers", "local M = {} function M.on_trigger_enter(self, other) end function M.on_update(self, dt) end return M");
        var changed = new System.Collections.Generic.List<Entity>();
        rig.Host.ContactInterestChanged += changed.Add;
        rig.Run($"world:add_behaviour(world:create_entity('a'), '{listens}') world:add_behaviour(world:create_entity('b'), '{older}') world:add_behaviour(world:create_entity('c'), '{triggers}') world:create_entity('d')");
        Entity a = rig.World.Lookup("a");
        Entity b = rig.World.Lookup("b");
        Entity c = rig.World.Lookup("c");

        Assert.True(rig.Host.WantsContactEvents(a));
        Assert.True(rig.Host.WantsContactEvents(b));
        Assert.False(rig.Host.WantsContactEvents(c)); // a trigger is always reported: nothing to switch on
        Assert.False(rig.Host.WantsContactEvents(rig.World.Lookup("d")));
        Assert.Equal([a, b], changed); // c's behaviour has no collision callback: nobody needs to hear of it

        rig.Run($"world:remove_behaviour(world:lookup('a'), '{listens}')");
        Assert.False(rig.Host.WantsContactEvents(a));
        Assert.Equal([a, b, a], changed);
    }

    [Fact]
    public void ABehaviourThatRemovesItselfInAContactCallbackDoesNotSkipTheNextOneOnTheEntity()
    {
        using var rig = new BehaviourRig();
        string first = rig.Module("first_touch", "local M = {} function M.on_contact_began(self, other, point, normal) print('first') world:remove_behaviour(self.entity, require('./first_touch')) end return M");
        string second = rig.Module("second_touch", "local M = {} function M.on_contact_began(self, other, point, normal) print('second') end return M");
        string third = rig.Module("third_touch", "local M = {} function M.on_contact_began(self, other, point, normal) print('third') world:remove_behaviour(self.entity, require('./second_touch')) world:remove_behaviour(self.entity, require('./third_touch')) end return M");
        rig.Run($"local a = world:create_entity('a') world:add_behaviour(a, '{first}') world:add_behaviour(a, '{second}') world:add_behaviour(a, '{third}') world:create_entity('b')");

        rig.Host.ContactBegan(rig.World.Lookup("a"), rig.World.Lookup("b"), default, new Vector3(0, 1, 0));

        Assert.Equal(["first", "second", "third"], rig.Log);
        Assert.Equal(0, rig.Host.InstanceCount);
    }

    // A component of a scene whose module this session has not read yet.
    private static Entity SceneComponent(BehaviourRig rig, string name, string path) =>
        rig.World.UpdateBehaviourComponent(name, [(BehaviourModules.EnabledField, FieldKind.Bool)], null, null, path, [1]);

    [Theory]
    [InlineData("return {", false)]
    [InlineData("return {", true)]
    [InlineData("return { properties = 5 }", false)]
    [InlineData("return { properties = 5 }", true)]
    public void AModuleThatCouldNotLoadRunsOnceItIsFixed(string broken, bool addedByAScript)
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("late", broken);
        rig.World.Add(rig.World.CreateEntity("placed"), SceneComponent(rig, "Late", path));
        rig.Frame();
        Assert.Equal(0, rig.Host.InstanceCount);

        rig.Module("late", "return { on_awake = function(self) print(world:get_name(self.entity)) end }");
        if (rig.Vm.IsModuleLoaded(path))
        {
            Assert.True(rig.Vm.ReloadModule(path).Success);
        }

        if (addedByAScript)
        {
            rig.Run($"print(type(world:add_behaviour(world:create_entity('added'), '{path}')))");
            rig.Frame();
            Assert.Equal(["added", "placed", "table"], rig.Log.Order(StringComparer.Ordinal));
        }
        else
        {
            rig.Vm.Behaviours.NotifyFileChanged(); // what the hot reloader calls for a script that is not a loaded module
            rig.Frame();
            Assert.Equal(["placed"], rig.Log);
        }
    }

    [Theory]
    [InlineData("on_awake")]
    [InlineData("on_enable")]
    public void ABehaviourAddedWhileAnotherIsMadeIsReturned(string callback)
    {
        using var rig = new BehaviourRig();
        string gun = rig.Module("gun", "local M = {} function M.on_awake(self) self.ready = true end return M");
        string parent = rig.Module("parent", $$"""
            local M = {}
            function M.{{callback}}(self)
                local gun = world:add_behaviour(self.entity, '{{gun}}')
                gun.owner = self.entity
                print(gun.ready, world:get_behaviour(self.entity, '{{gun}}') == gun, (pcall(world.add_behaviour, world, self.entity, '{{gun}}')))
            end
            return M
            """);

        rig.Run($"world:add_behaviour(world:create_entity(), '{parent}')");
        rig.Frame();

        Assert.Equal(["true\ttrue\tfalse"], rig.Log);
        Assert.Equal(2, rig.Host.InstanceCount);
    }

    [Theory]
    [InlineData("{ type = 'int', default = 3000000000 }")]
    [InlineData("{ type = 'asset', asset = 'model', default = -1 }")]
    [InlineData("{ type = 'entity', default = -1 }")]
    public void ADefaultThatDoesNotFitItsTypeIsRefusedAndTheOldModuleRunsOn(string declaration)
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("ranged", "return { properties = { count = 3 }, on_update = function(self) print(self.count) end }");
        rig.Run($"world:add_behaviour(world:create_entity(), '{path}')");

        rig.Module("ranged", $"return {{ properties = {{ count = {declaration} }}, on_update = function(self) print('new') end }}");
        _ = rig.Vm.ReloadModule(path);
        rig.Frame();

        Assert.Equal(["3"], rig.Log);
    }

    [Fact]
    public void AReloadGivesLiveInstancesTheNewStrings()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("labels", "return { properties = { first = 'a' }, on_awake = function(self) self.first = 'mine' end }");
        rig.Run($"world:add_behaviour(world:create_entity(), '{path}')");

        rig.Module("labels", "return { properties = { first = 'b', second = 'new' }, on_update = function(self) print(self.first .. ' ' .. self.second) end }");
        _ = rig.Vm.ReloadModule(path);
        rig.Frame();

        Assert.Equal(["mine new"], rig.Log);
    }

    [Theory]
    [InlineData("world:remove_behaviour(self.entity, path)", "awake destroy")]
    [InlineData("world:set_behaviour_enabled(self.entity, path, false)", "awake")]
    [InlineData("world:set_behaviour_enabled(self.entity, path, false) world:set_behaviour_enabled(self.entity, path, true)", "awake enable")]
    public void OnDisableComesOnlyAfterOnEnable(string inAwake, string expected)
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("switch", "");
        rig.Module("switch", $$"""
            local path = '{{path}}'
            local M = {}
            function M.on_awake(self) print('awake') {{inAwake}} end
            function M.on_enable(self) print('enable') end
            function M.on_disable(self) print('disable') end
            function M.on_destroy(self) print('destroy') end
            return M
            """);

        rig.Run($"world:add_behaviour(world:create_entity(), '{path}')");
        rig.Frame();

        Assert.Equal(expected.Split(' '), rig.Log);
    }

    [Fact]
    public void ASessionThatEndsBeforeItsFirstFrameDoesNotStartItsBehaviours()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("early", "return { on_awake = function() print('awake') end, on_destroy = function() print('destroy') end }");
        _ = SceneComponent(rig, "Early", path);
        rig.Run("world:set(world:create_entity('placed'), world:component('Early'), { enabled = true })");

        rig.Host.Shutdown();

        Assert.Empty(rig.Log);
    }

    [Fact]
    public void AnOnStartThatAddsBehavioursStartsThemToo()
    {
        using var rig = new BehaviourRig();
        string child = rig.Module("child", "return { on_start = function(self) print('child') end }");
        string parent = rig.Module("parent", $"return {{ on_start = function(self) print('parent') world:add_behaviour(self.entity, '{child}') end }}");
        rig.Run($"for i = 1, 3 do local e = world:create_entity('e' .. i) world:add_behaviour(e, '{parent}') if i == 2 then world:set_behaviour_enabled(e, '{parent}', false) end end");

        rig.Frame();
        rig.Frame();
        Assert.Equal(["child", "child", "parent", "parent"], rig.Log.Order(StringComparer.Ordinal));

        rig.Run($"world:set_behaviour_enabled(world:create_entity('e2'), '{parent}', true)"); // the one that waited, disabled
        rig.Frame();
        rig.Frame();
        Assert.Equal(6, rig.Log.Count);
    }

    [Fact]
    public void TheErrorOfAPropertiesFieldThatIsNoTableSaysWhatItIs()
    {
        using var rig = new BehaviourRig();
        string path = rig.Module("numbers", "return { properties = 5 }");

        Assert.Contains("it is a number", Assert.Throws<ScriptException>(() => rig.Vm.Behaviours.Load(path)).Message);
    }

    [Fact]
    public unsafe void AModuleThatCannotBeReadLeavesNoReferencesInTheRegistry()
    {
        using var rig = new BehaviourRig();
        string badCallback = rig.Module("bad_callback", "return { on_update = function() end, on_awake = function() end, on_start = 5 }");
        string badProperties = rig.Module("bad_properties", "return { on_update = function() end, on_awake = function() end, properties = { speed = 1, ghost = { type = 'nonsense' }, enabled = 2 } }");
        string badNames = rig.Module("bad_names", "return { on_update = function() end, properties = { fine = 1, [1] = 2 } }");

        // The first attempt makes whatever the module cache and the VM keep once; after that a failing read must add nothing.
        foreach (string path in new[] { badCallback, badProperties, badNames })
        {
            Assert.Throws<ScriptException>(() => rig.Vm.Behaviours.Load(path));
        }

        int before = RegistryEntries(rig.Vm);
        for (int i = 0; i < 20; i++)
        {
            foreach (string path in new[] { badCallback, badProperties, badNames })
            {
                Assert.Throws<ScriptException>(() => rig.Vm.Behaviours.Load(path));
            }
        }

        Assert.Equal(before, RegistryEntries(rig.Vm));
    }

    private static unsafe int RegistryEntries(LuauVm vm)
    {
        Weft.Native.Luau.State* L = vm.Main;
        int count = 0;
        for (int iterator = 0; (iterator = Weft.Native.Luau.Lua.Rawiter(L, Weft.Native.Luau.Lua.Registryindex, iterator)) >= 0;)
        {
            count++;
            Weft.Native.Luau.Lua.Settop(L, -3);
        }

        return count;
    }
}
