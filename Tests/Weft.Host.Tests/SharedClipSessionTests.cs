using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Content.Tests;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>A clip of another file in a game: named by a scene and by a script.</summary>
public sealed class SharedClipSessionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("weft-shared-clip").FullName.Replace('\\', '/');
    private readonly AssetUid _walk = AssetUid.New();

    public SharedClipSessionTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        var hips = new RigGltf.Joint("Hips", -1, Vector3.UnitY);
        Write("knight.gltf", new RigGltf(hips) { Mesh = true }.ToBytes());
        Write("anims/walk.gltf", new RigGltf(hips).Clip("Idle", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY)).Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, new Vector3(2, 1, 0))).ToBytes());
        Write("anims/walk.gltf.wimp", $"<Import uid=\"{_walk}\"/>");
        Write("packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("packages/core/main.luau", "print('ran')");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relative, byte[] bytes)
    {
        string path = Path.Combine(_root, "game", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private void Write(string relative, string text) => Write(relative, System.Text.Encoding.UTF8.GetBytes(text));

    private ScriptSession Start() => ScriptSession.StartGame(_root + "/game", _root + "/user");

    private static string Scene(string clip) => $"<Scene version=\"1\"><Entity id=\"1\" name=\"knight\"><ModelRenderer Model=\"res://knight.gltf\"/><Animator Animation=\"{clip}\" Speed=\"1\" Loop=\"true\" Playing=\"true\"/></Entity></Scene>";

    private static float X(ScriptSession session, Entity entity) => session.Animation.GetSkinMatrices(entity).Span[0].Translation.X;

    [Fact]
    public void WhatSwingsOnACharacterFeelsTheGravityOfThePhysics()
    {
        using ScriptSession session = Start();
        session.Physics.Gravity = new Vector3(0f, -1.6f, 0f);
        session.Progress(1f / 60f);
        Assert.Equal(session.Physics.Gravity, session.Animation.Gravity);
    }

    [Fact]
    public void ASceneNamesTheClipAndFindsItWhereItsFileWent()
    {
        string saved;
        using (ScriptSession session = Start())
        {
            Entity knight = session.World.LoadScene(Scene("res://anims/walk.gltf#Walk"))[0];
            session.Animation.Update(0.5f);
            Assert.Equal(1f, X(session, knight), 3);
            saved = session.World.SaveScene();
            Assert.Contains($"Animation=\"res://anims/walk.gltf#Walk|{_walk}\"", saved, StringComparison.Ordinal);
        }

        Directory.CreateDirectory(_root + "/game/moved");
        File.Move(_root + "/game/anims/walk.gltf", _root + "/game/moved/stroll.gltf");
        File.Move(_root + "/game/anims/walk.gltf.wimp", _root + "/game/moved/stroll.gltf.wimp");
        using (ScriptSession session = Start())
        {
            Entity knight = session.World.LoadScene(saved)[0];
            session.Animation.Update(0f); // the scene was saved half a second in
            Assert.Equal(1f, X(session, knight), 3);
            Assert.Contains($"Animation=\"res://moved/stroll.gltf#Walk|{_walk}\"", session.World.SaveScene(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AScriptPlaysItByPathOrByUid()
    {
        Write("packages/core/main.luau", $$"""
            local ModelRenderer, Animator = world:component("ModelRenderer"), world:component("Animator")
            local function knight(name)
                local e = world:create_entity(name)
                world:set(e, ModelRenderer, { Model = models:load("res://knight.gltf") })
                return e
            end
            assert(animation:play(knight("path"), "res://anims/walk.gltf#Walk"))
            assert(animation:play(knight("uid"), "{{_walk}}#Walk"))
            assert(animation:play(knight("first"), "res://anims/walk.gltf"))
            assert(not animation:play(knight("none"), "res://anims/run.gltf#Run"))
            world:set(knight("component"), Animator, { Animation = animation:load("res://anims/walk.gltf#Walk"), Speed = 1, Loop = true, Playing = true })
            """);
        using ScriptSession session = Start();
        session.Animation.Update(0.5f);
        foreach ((string name, float x) in new[] { ("path", 1f), ("uid", 1f), ("first", 0f), ("component", 1f) })
        {
            Entity knight = session.World.Lookup(name);
            Assert.False(knight.IsNull, name);
            Assert.Equal(x, X(session, knight), 3);
        }
    }

    [Fact]
    public void AScriptMovesACharacterRoundABendAsTheClipDoes()
    {
        var hips = new RigGltf.Joint("Hips", -1, Vector3.UnitY);
        Write("dancer.gltf", new RigGltf(hips) { Mesh = true }.Clip("Turn", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, new Vector3(0, 1, 1)), new RigGltf.Channel("Hips", Turn: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2))).ToBytes());
        Write("packages/core/main.luau", """
            local Animator, Transform = world:component("Animator"), world:component("Transform")
            local dancer = world:create_entity("dancer")
            world:set(dancer, world:component("ModelRenderer"), { Model = models:load("res://dancer.gltf") })
            world:set(dancer, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            animation:set_root_motion(dancer, true, "Hips", true)
            assert(animation:play(dancer, "Turn"))
            world:system("Dance", { Animator, Transform }, function(entity, _, transform)
                transform.Position += transform.Rotation * animation:root_motion_delta(entity)
                transform.Rotation *= animation:root_motion_turn(entity)
            end, "on_update")
            """);
        using ScriptSession session = Start();
        for (int i = 0; i < 41; i++) // four times the clip, and the system is a frame behind
        {
            session.Progress(0.1f);
        }

        Transform at = session.World.Get<Transform>(session.World.Lookup("dancer"));
        Assert.InRange(((Vector3)(at.Position)).Length(), 0f, 0.01f); // a square, back to where it began
        Assert.InRange(MathF.Abs(at.Rotation.W), 0.9999f, 1.0001f);
    }

    [Fact]
    public void ClipsMoveACharacterThroughWhatMovesIt()
    {
        var hips = new RigGltf.Joint("Hips", -1, Vector3.UnitY);
        Write("walker.gltf", new RigGltf(hips) { Mesh = true }.Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, new Vector3(2, 1.5f, 0))).ToBytes());
        Write("packages/core/main.luau", """
            local Transform, Rigidbody, Collider = world:component("Transform"), world:component("Rigidbody"), world:component("Collider")
            local function box(name, position, size)
                local e = world:create_entity(name)
                world:set(e, Transform, { Position = position, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(e, Collider, { Size = size })
                return e
            end
            box("floor", Vector3(0, -1, 0), Vector3(60, 2, 60))
            box("wall", Vector3(3, 1, 0), Vector3(1, 2, 2))
            local function walker(name, z)
                local e = world:create_entity(name)
                world:set(e, Transform, { Position = Vector3(0, 0, z), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(e, world:component("ModelRenderer"), { Model = models:load("res://walker.gltf") })
                world:set(e, world:component("RootMotion"), { Joint = animation:joint("Hips") })
                assert(animation:play(e, "Walk"))
                return e
            end
            physics:create_character(walker("stopped", 0), 1.8, 0.4)
            physics:create_character(walker("free", 5), 1.8, 0.4)
            physics:create_character(walker("climber", 10), 1.8, 0.4).use_gravity = false
            walker("ghost", 15)
            local ball = walker("ball", 20)
            world:set(ball, Collider, { Size = Vector3(1, 1, 1), Center = Vector3(0, 0.5, 0) })
            world:set(ball, Rigidbody, { Mass = 1 })
            """);
        using ScriptSession session = Start();
        for (int i = 0; i < 180; i++) // three times the clip
        {
            session.Progress(1f / 60);
        }

        Vector3 At(string name) => (Vector3)session.World.Get<Transform>(session.World.Lookup(name)).Position;
        Vector3 Hips(string name) => session.Animation.GetSkinMatrices(session.World.Lookup(name)).Span[0].Translation;
        Assert.InRange(At("stopped").X, 1.9f, 2.2f);
        Assert.Equal((6f, 0f), (At("free").X, At("free").Y), new Near(0.1f));
        Assert.Equal((6f, 1.5f), (At("climber").X, At("climber").Y), new Near(0.1f));
        Assert.Equal((6f, 1.5f), (At("ghost").X, At("ghost").Y), new Near(0.1f));
        Assert.Equal(0f, At("ball").X, 0.1f);
        Assert.True(Hips("free").X < 0.01f && Hips("ball").X > 1f, "what moves the character is out of the pose, and what does not is in it");
    }

    [Fact]
    public void ACharacterClimbsOntoALedge()
    {
        var hips = new RigGltf.Joint("Hips", -1, Vector3.UnitY);
        Write("climber.gltf", new RigGltf(hips) { Mesh = true }.Clip("Climb", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, new Vector3(0, 2f, 0.5f))).ToBytes());
        Write("packages/core/main.luau", """
            local Transform, Collider = world:component("Transform"), world:component("Collider")
            local function box(position, size)
                local e = world:create_entity()
                world:set(e, Transform, { Position = position, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(e, Collider, { Size = size })
            end
            box(Vector3(0, -1, 0), Vector3(60, 2, 60))
            box(Vector3(0, 0.7, 3), Vector3(4, 1.4, 2))       -- a ledge 1.4 m up that begins two metres away
            local hero = world:create_entity("hero")
            world:set(hero, Transform, { Position = Vector3(0.3, 0, 1.2), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            world:set(hero, world:component("ModelRenderer"), { Model = models:load("res://climber.gltf") })
            world:set(hero, world:component("RootMotion"), { Joint = animation:joint("Hips") })
            local character = physics:create_character(hero, 1.8, 0.4)

            character.use_gravity = false
            assert(animation:play_action(hero, "Climb"))
            assert(animation:warp_action(hero, Vector3(0, 1.45, 1.5), 0, 0.6))
            assert(animation:warp_action(hero, Vector3(0, 1.4, 2.6), 0.6, 1, Quat.axisAngle(Vector3(0, 1, 0), 1)))
            animation.action_ended:connect(function(entity)
                if entity == hero then character.use_gravity = true end
            end)
            """);
        using ScriptSession session = Start();
        Entity hero = session.World.Lookup("hero");
        for (int i = 0; i < 40; i++)
        {
            session.Progress(1f / 60);
        }

        Assert.InRange(session.World.Get<Transform>(hero).Position.Y, 1.4, 1.5); // up, before it goes over the edge
        for (int i = 0; i < 80; i++)
        {
            session.Progress(1f / 60);
        }

        Transform at = session.World.Get<Transform>(hero);
        Assert.InRange((at.Position - new Double3(0, 1.4, 2.6)).Length(), 0, 0.05);
        Assert.InRange(at.Rotation.Y, MathF.Sin(0.5f) - 0.001f, MathF.Sin(0.5f) + 0.001f);
    }

    [Fact]
    public void FeetStandOnWhatThePhysicsHasUnderThem()
    {
        Write("person.gltf", PersonRig.Make().ToBytes());
        Write("packages/core/main.luau", """
            local Transform, Collider, Rigidbody = world:component("Transform"), world:component("Collider"), world:component("Rigidbody")
            local function box(position, size, layer, parent)
                local e = world:create_entity(nil, parent)
                world:set(e, Transform, { Position = position, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(e, Collider, { Size = size, Layer = layer or 0 })
                return e
            end
            box(Vector3(0, -1, 0), Vector3(60, 2, 60))
            box(Vector3(5, 0, 0), Vector3(10, 0.4, 60))              -- all that is at +X is a step of 0.2 m
            box(Vector3(5, 0.3, 0), Vector3(10, 0.02, 60), 3)        -- and grass over it, in a layer of its own
            local function person(name, z, layers)
                local e = world:create_entity(name)
                world:set(e, Transform, { Position = Vector3(0, 0, z), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(e, world:component("ModelRenderer"), { Model = models:load("res://person.gltf") })
                world:set(e, world:component("FootIk"), { Layers = layers })
                return e
            end
            local ghost = person("ghost", 0, 1)
            local shield = box(Vector3(0, 0.15, 0), Vector3(2, 0.02, 2), 0, ghost)     -- what it carries is no ground
            world:set(shield, Rigidbody, { Motion = 1 })
            person("everything", 5, 0)
            local jumper = person("jumper", 10, 1)
            world:set(jumper, Transform, { Position = Vector3(0.05, 0.25, 10), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })   -- on the edge of the step
            local character = physics:create_character(jumper, 1.8, 0.3)
            task.spawn(function()
                task.wait(1)
                character:jump(5)
            end)
            """);
        using ScriptSession session = Start();
        void Run(float seconds)
        {
            for (int i = 0; i < seconds * 60; i++)
            {
                session.Progress(1f / 60);
            }
        }

        double Foot(string name, string side) => session.Animation.JointPose(session.World.Lookup(name), side + "Foot").Position.Y;
        Run(0.9f);
        Assert.Equal((0.3f, 0.1f), ((float)Foot("ghost", "Left"), (float)Foot("ghost", "Right")), new Near(0.01f));
        Assert.Equal((0.41f, 0.1f), ((float)Foot("everything", "Left"), (float)Foot("everything", "Right")), new Near(0.01f));
        Assert.Equal((0.3f, 0.1f), ((float)Foot("jumper", "Left"), (float)Foot("jumper", "Right")), new Near(0.02f));
        Run(0.45f);
        Assert.Equal(Foot("jumper", "Left"), Foot("jumper", "Right"), 0.01); // in the air, as the clip has them
        Assert.True(Foot("jumper", "Right") > 0.5);
        Run(2f);
        Assert.Equal((0.3f, 0.1f), ((float)Foot("jumper", "Left"), (float)Foot("jumper", "Right")), new Near(0.02f));
    }

    private sealed class Near(float by) : IEqualityComparer<(float X, float Y)>
    {
        public bool Equals((float X, float Y) a, (float X, float Y) b) => MathF.Abs(a.X - b.X) <= by && MathF.Abs(a.Y - b.Y) <= by;

        public int GetHashCode((float X, float Y) value) => 0;
    }

    [Fact]
    public void AScriptPlaysActionsOneAfterAnother()
    {
        Write("packages/core/main.luau", """
            local knight = world:create_entity("knight")
            world:set(knight, world:component("ModelRenderer"), { Model = models:load("res://knight.gltf") })
            local told = {}
            animation.action_ended:connect(function(entity, clip, finished)
                table.insert(told, `{entity == knight} {clip} {finished}`)
                if finished then
                    assert(animation:play_action(knight, "res://anims/walk.gltf#Walk", "arms", 0, 0, "Hips"))
                    assert(animation:action(knight, "arms") == "res://anims/walk.gltf#Walk")
                    assert(animation:action(knight) == "" and animation:action_time(knight) == -1)
                    print(table.concat(told, ", "))
                end
            end)
            assert(animation:play_action(knight, "res://anims/walk.gltf"))
            assert(animation:stop_action(knight) and not animation:stop_action(knight))
            assert(animation:play_action(knight, "res://anims/walk.gltf"))
            assert(not animation:play_action(knight, "none"))
            """);
        using ScriptSession session = Start();
        Entity knight = session.World.Lookup("knight");
        session.Animation.Update(1f);
        session.Animation.Update(0.1f);
        Assert.Equal("res://anims/walk.gltf#Walk", session.Animation.Action(knight, "arms"));
        Assert.True(session.Animation.SetActionTime(knight, 0.5f, "arms"));
        session.Animation.Update(0.1f);
        Assert.Equal(1f, X(session, knight), 3);
    }

    [Fact]
    public void ASceneNamesTheAnimationGraphAndAScriptDrivesIt()
    {
        Write("hero.wagh", $"""
            <AnimationGraph version="2" uid="uid://7c8k4x27vxwd6"><Parameter name="moves" type="boolean"/>
              <Node id="body" type="state.machine" x="0" y="0"><Pin name="out" direction="out" type="pose"/><Property name="default" value="Rest"/>
                <Graph>
                  <Node id="Rest" type="state" x="0" y="0"><Property name="clip" value="none"/></Node>
                  <Node id="Walk" type="state" x="0" y="0"><Ref name="clip" ref="res://anims/walk.gltf#Walk|{_walk}"/></Node>
                  <Transition from="Rest" to="Walk"><Condition parameter="moves"/></Transition>
                </Graph>
              </Node>
              <Node id="out" type="output.pose" x="0" y="0"><Pin name="in" direction="in" type="pose"/></Node>
              <Link from="body" fromPin="out" to="out" toPin="in"/>
            </AnimationGraph>
            """);
        Write("level.wscn", "<Scene version=\"1\"><Entity id=\"1\" name=\"knight\"><ModelRenderer Model=\"res://knight.gltf\"/><Animator Graph=\"res://hero.wagh\"/></Entity></Scene>");
        Write("packages/core/main.luau", """
            assert(world:load_scene_file("res://level.wscn"))
            local knight = world:lookup("knight")
            assert(animation:set_flag(knight, "moves", true))
            assert(animation:get_flag(knight, "moves") and animation:state(knight) == "")
            """);
        using ScriptSession session = Start();
        session.Animation.Update(0.25f);
        session.Animation.Update(0.25f);
        Entity knight = session.World.Lookup("knight");
        Assert.Equal("Walk", session.Animation.State(knight));
        Assert.True(X(session, knight) > 0.4f);
        Assert.Contains("Graph=\"res://hero.wagh|uid://7c8k4x27vxwd6\"", session.World.SaveScene(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Hips")]
    [InlineData("Armature|Hips.R")] // a name as Blender writes them
    public void AnAttachmentIsSavedByTheNameOfItsJoint(string joint)
    {
        Write("knight.gltf", new RigGltf(new RigGltf.Joint(joint, -1, Vector3.UnitY)) { Mesh = true }.ToBytes());
        Write("packages/core/main.luau", $$"""
            local hero = world:create_entity("hero")
            world:set(hero, world:component("ModelRenderer"), { Model = models:load("res://knight.gltf") })
            world:set(hero, world:component("Transform"), { Position = Vector3(5, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            local sword = world:create_entity("sword")
            world:set_parent(sword, hero)
            world:set(sword, world:component("Transform"), { Position = Vector3(0, 0, 1), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            world:set(sword, world:component("Attachment"), { Joint = animation:joint("{{joint}}") })
            """);
        string saved;
        using (ScriptSession session = Start())
        {
            session.Progress(0.016f);
            saved = session.World.SaveScene();
        }

        Assert.Contains($"<Attachment Joint=\"#{joint}\"/>", saved, StringComparison.Ordinal);
        Write("packages/core/main.luau", "print('ran')");
        using (ScriptSession session = Start())
        {
            _ = session.Animation.Joint("Other"); // the numbers of another run are others
            _ = session.World.LoadScene(saved);
            session.Progress(0.016f);
            Entity sword = session.World.FindChild(session.World.Lookup("hero"), "sword")!.Value;
            Assert.Equal(new Weft.Core.Numerics.Double3(5, 1, 1), session.World.Get<Weft.Ecs.WorldTransform>(sword).Position);
            Assert.Equal(saved, session.World.SaveScene());
        }
    }

    [Fact]
    public void AnAttachmentOfAPrefabIsChangedByNameInAnInstance()
    {
        Write("knight.wprf", """
            <Prefab version="1" nextId="3"><Entity id="1" name="knight"><Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/><ModelRenderer Model="res://knight.gltf"/>
            <Entity id="2" name="sword"><Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/><Attachment Joint="#Hips"/></Entity></Entity></Prefab>
            """);
        using ScriptSession session = Start();
        Entity knight = session.World.Instantiate("res://knight.wprf");
        Entity sword = session.World.FindChild(knight, "sword")!.Value;
        Assert.DoesNotContain("Attachment", session.World.SaveScene(), StringComparison.Ordinal); // as the prefab has it
        session.World.Set(sword, new Attachment { Joint = session.Animation.Joint("Head") });
        string saved = session.World.SaveScene();
        Assert.Contains("#Head", saved, StringComparison.Ordinal);
        Entity again = session.World.ReplaceScene(saved)[0];
        Assert.Equal(session.Animation.Joint("Head"), session.World.Get<Attachment>(session.World.FindChild(again, "sword")!.Value).Joint);
    }
}
