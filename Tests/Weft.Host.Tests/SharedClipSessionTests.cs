using System;
using System.IO;
using System.Numerics;
using Weft.Content.Tests;
using Weft.Core.Assets;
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
}
