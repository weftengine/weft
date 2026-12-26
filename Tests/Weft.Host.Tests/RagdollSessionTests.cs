using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Jolt = Weft.Native.Jolt.Jolt;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Ragdolls in a running game: a skinned model imported with a <c>&lt;Ragdoll/&gt;</c> element, the component on an entity that draws it, and the scripts' calls.</summary>
public sealed class RagdollSessionTests : IDisposable
{
    private const float Frame = 1f / 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-ragdoll-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public RagdollSessionTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        NativeRequirements.Require(typeof(Jolt).Assembly, "jolt");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a scratch folder
        }
    }

    [Fact]
    public void TheTemplateHasTheJointsInTheModelsSpace()
    {
        // A mesh in centimetres that lies on its back, stood up by the skin: the joint is a metre up in the model.
        Matrix4x4 meshToModel = Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateRotationX(-MathF.PI / 2);
        Quaternion turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f);
        Matrix4x4 bind = Matrix4x4.CreateFromQuaternion(turned) * Matrix4x4.CreateTranslation(0, 1, 0);
        Assert.True(Matrix4x4.Invert(bind, out Matrix4x4 inverse));
        var skin = new SkinData("skin", [new SkeletonJoint("Hips", -1, meshToModel * inverse, Vector3.Zero, Quaternion.Identity, Vector3.One)]) { MeshToModel = meshToModel };
        ModelRagdoll ragdoll = ModelRagdoll.FromParts([new RagdollPart("Hips", 0, -1, RagdollShape.Capsule, 0.1f, 0.3f, 10, new Vector3(0, 1, 0), Quaternion.Identity, new Vector3(0, 1, 0), Vector3.UnitY, Vector3.UnitX, 0, 0, 0, 0)]);

        RagdollPartTemplate part = Assert.Single(ModelPhysics.CreateRagdoll(ragdoll, skin).Parts);
        Assert.True(Vector3.Distance(new Vector3(0, 1, 0), part.JointPosition) < 1e-4f, part.JointPosition.ToString());
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(turned, part.JointRotation)), 1e-4f);
    }

    private string Package => Path.Combine(_root, "game", "packages", "core");

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    private void Write(string relative, byte[] bytes)
    {
        string path = Path.Combine(Package, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private void Write(string relative, string text) => Write(relative, new UTF8Encoding(false).GetBytes(text));

    private static readonly (string Name, float Y)[] Joints = [("Hips", 1.0f), ("Spine", 1.3f), ("Head", 1.6f)];

    /// <summary>A column 0.9 m tall with a triangle of vertices at each of four heights, skinned to a chain of three joints (Hips, Spine and Head) that stand over each other.</summary>
    internal static byte[] ColumnGlb()
    {
        using var bin = new MemoryStream();
        using (var w = new BinaryWriter(bin))
        {
            float[] ys = [1.0f, 1.3f, 1.6f, 1.9f];
            for (int ring = 0; ring < 4; ring++)
            {
                foreach ((float x, float z) in new[] { (0.1f, 0f), (-0.1f, 0.1f), (-0.1f, -0.1f) })
                {
                    w.Write(x);
                    w.Write(ys[ring]);
                    w.Write(z);
                }
            }

            for (int ring = 0; ring < 4; ring++)
            {
                for (int k = 0; k < 3; k++)
                {
                    w.Write((ushort)Math.Min(ring, 2));
                    w.Write((ushort)0);
                    w.Write((ushort)0);
                    w.Write((ushort)0);
                }
            }

            for (int i = 0; i < 12; i++)
            {
                w.Write(1f);
                w.Write(0f);
                w.Write(0f);
                w.Write(0f);
            }

            for (int ring = 0; ring < 3; ring++)
            {
                for (int k = 0; k < 3; k++)
                {
                    int a = (ring * 3) + k;
                    int b = (ring * 3) + ((k + 1) % 3);
                    foreach (int i in new[] { a, b, a + 3, b, b + 3, a + 3 })
                    {
                        w.Write((ushort)i);
                    }
                }
            }

            foreach ((_, float y) in Joints)
            {
                foreach (float f in new[] { 1f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, -y, 0, 1 })
                {
                    w.Write(f);
                }
            }
        }

        byte[] data = bin.ToArray();
        string json = $$"""
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0,1]}],
             "nodes":[{"name":"Body","mesh":0,"skin":0},
                      {"name":"Hips","children":[2],"translation":[0,1.0,0]},
                      {"name":"Spine","children":[3],"translation":[0,0.3,0]},
                      {"name":"Head","translation":[0,0.3,0]}],
             "skins":[{"joints":[1,2,3],"inverseBindMatrices":4}],
             "meshes":[{"name":"column","primitives":[{"attributes":{"POSITION":0,"JOINTS_0":1,"WEIGHTS_0":2},"indices":3}]}],
             "buffers":[{"byteLength":{{data.Length}}}],
             "bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":144},{"buffer":0,"byteOffset":144,"byteLength":96},{"buffer":0,"byteOffset":240,"byteLength":192},{"buffer":0,"byteOffset":432,"byteLength":108},{"buffer":0,"byteOffset":540,"byteLength":192}],
             "accessors":[{"bufferView":0,"componentType":5126,"count":12,"type":"VEC3","min":[-0.1,1,-0.1],"max":[0.1,1.9,0.1]},
                          {"bufferView":1,"componentType":5123,"count":12,"type":"VEC4"},
                          {"bufferView":2,"componentType":5126,"count":12,"type":"VEC4"},
                          {"bufferView":3,"componentType":5123,"count":54,"type":"SCALAR"},
                          {"bufferView":4,"componentType":5126,"count":3,"type":"MAT4"}]}
            """;
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json.Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal));
        int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
        int binPad = (4 - (data.Length % 4)) % 4;
        using var glb = new MemoryStream();
        using (var w = new BinaryWriter(glb))
        {
            w.Write(0x46546C67u);
            w.Write(2u);
            w.Write((uint)(12 + 8 + jsonBytes.Length + jsonPad + 8 + data.Length + binPad));
            w.Write((uint)(jsonBytes.Length + jsonPad));
            w.Write(0x4E4F534Au);
            w.Write(jsonBytes);
            w.Write(new string(' ', jsonPad).AsSpan().ToString().Select(c => (byte)c).ToArray());
            w.Write((uint)(data.Length + binPad));
            w.Write(0x004E4942u);
            w.Write(data);
            w.Write(new byte[binPad]);
        }

        return glb.ToArray();
    }

    private string Game(string script = "local x = 1")
    {
        Write("mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("main.luau", script);
        Write("models/column.glb", ColumnGlb());
        Write("models/column.glb.wimp", "<Import version=\"1\"><Ragdoll bones=\"Hips Spine Head\" mass=\"60\"/></Import>");
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Package, writable: true));
        ImportReport report = new AssetImporter(files, ScriptSession.Importers).Run();
        Assert.True(report.Success, string.Join("; ", report.Failed));
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private const string Scene = """
        <?xml version="1.0" encoding="utf-8"?>
        <Scene version="2">
          <Entity id="1" name="floor">
            <Transform Position="0 -0.5 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="40 1 40"/>
            <Rigidbody Motion="2"/>
          </Entity>
          <Entity id="2" name="person">
            <Transform Position="0 2 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <ModelRenderer Model="mod://core/models/column.glb"/>
            <Ragdoll Mode="0"/>
          </Entity>
        </Scene>
        """;

    private static void Frames(ScriptSession session, int count)
    {
        for (int i = 0; i < count; i++)
        {
            session.Progress(Frame);
            session.EndFrame();
        }
    }

    [Fact]
    public void ARagdollOnAnEntityThatDrawsAnImportedModelHasABodyForEachPartAndTheyFallWhenItIsSimulated()
    {
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);
        Entity person = session.World.Lookup("person");

        Frames(session, 4);

        Assert.True(session.Physics.HasRagdoll(person));
        Assert.Equal(["Hips", "Spine", "Head"], session.Physics.RagdollParts(person));
        Assert.Equal(1, session.Physics.RagdollCount);
        Assert.True(session.World.Has<Animator>(person)); // only animated entities have their skin matrices made: the ragdoll's entity is given an animator that plays no clip

        session.Physics.SetRagdoll(person, "simulated");
        Frames(session, 160);

        Assert.True(session.Physics.TryGetRagdollPart(person, "Head", out Double3 head, out _, out _));
        Assert.True(session.Physics.TryGetRagdollPart(person, "Hips", out Double3 hips, out _, out _));
        Assert.InRange(head.Y, 0, 1.0); // fallen from 3.6 m onto the floor
        Assert.InRange(hips.Y, 0, 0.6);
        Assert.Equal(1f, session.Physics.RagdollWeight(person), 0.001f);
    }

    [Fact]
    public void AScriptSwitchesAndHitsARagdollAndReadsItsParts()
    {
        string game = Game("""
            local Ragdoll = world:component("Ragdoll")
            local frame = 0
            world:system("Probe", { Ragdoll }, function(person)
            	frame += 1
            	if frame == 2 then
            		physics:ragdoll(person, "simulated")
            	elseif frame == 4 then
            		local hit = physics:apply_ragdoll_impulse(person, "Head", Vector3(0, 0, 40), Vector3(0, 0, 0))
            		local part = physics:get_ragdoll_part(person, "Head")
            		local none = physics:get_ragdoll_part(person, "Tail")
            		local wrong = physics:apply_ragdoll_impulse(person, "Tail", Vector3(0, 0, 40))
            		fs.write_text("user://report.txt", string.format("%s %s %s %s", tostring(hit), tostring(part ~= nil and part.joint), tostring(none), tostring(wrong)))
            	end
            end, "on_update")
            """);
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);

        Frames(session, 8);

        Assert.Equal("true Head nil false", File.ReadAllText(Path.Combine(User, "report.txt")));
    }

    [Fact]
    public void ARayAtAPartOfARagdollHitsTheEntityAndNamesThePart()
    {
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);
        Entity person = session.World.Lookup("person");
        session.World.Set(person, new Ragdoll { Hitboxes = true });
        Frames(session, 4);

        // The entity is 2 m up and the spine is 1.3 m above the model's origin: a ray from the side at 3.45 m, between the middle of its capsule and the head's, meets only that capsule.
        PhysicsHit[] hits = session.Physics.RaycastAll(new Double3(5, 3.45, 0), new Vector3(-1, 0, 0), 10);

        PhysicsHit hit = Assert.Single(hits);
        Assert.Equal(person, hit.Entity);
        Assert.Equal("Spine", hit.Part);
    }

    [Fact]
    public void TheSceneSavesTheRagdollComponentWithTheValuesItWasGiven()
    {
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene.Replace("<Ragdoll Mode=\"0\"/>", "<Ragdoll Mode=\"1\" Hitboxes=\"false\" Strength=\"0.8\" BlendTime=\"0.4\" Layer=\"0\"/>", StringComparison.Ordinal));
        Frames(session, 2);

        string saved = session.World.SaveScene();

        Assert.Contains("<Ragdoll Mode=\"1\" Hitboxes=\"false\" Strength=\"0.8\" BlendTime=\"0.4\" Layer=\"0\"/>", saved, StringComparison.Ordinal);
    }

    [Fact]
    public void AModelImportedWithoutARagdollGivesItsEntityNoBodiesAndNoFailure()
    {
        string game = Game();
        Write("models/plain.glb", ColumnGlb());
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Package, writable: true));
        Assert.True(new AssetImporter(files, ScriptSession.Importers).Run().Success);
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene.Replace("column.glb", "plain.glb", StringComparison.Ordinal).Replace("<Ragdoll Mode=\"0\"/>", "<Ragdoll Mode=\"1\"/>", StringComparison.Ordinal));

        Frames(session, 8);

        Entity person = session.World.Lookup("person");
        Assert.False(session.Physics.HasRagdoll(person));
        Assert.Equal(0, session.Physics.RagdollBodyCount);
    }
}
