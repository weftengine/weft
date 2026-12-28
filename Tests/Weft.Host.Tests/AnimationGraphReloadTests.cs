using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Models;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>A game that is run with watching plays an animation graph as it is on disk.</summary>
public sealed class AnimationGraphReloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("weft-graph-reload").FullName.Replace('\\', '/');

    public AnimationGraphReloadTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relative, byte[] bytes)
    {
        string path = Path.Combine(_root, "game", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Write(string relative, string text) => Write(relative, System.Text.Encoding.UTF8.GetBytes(text));

    private static string Graph(double speed) => $"""
        <AnimationGraph version="2">
          <Node id="clip" type="clip.sample" x="0" y="0"><Pin name="out" direction="out" type="pose"/><Property name="clip" value="Walk"/><Property name="speed" value="{speed.ToString(System.Globalization.CultureInfo.InvariantCulture)}"/></Node>
          <Node id="out" type="output.pose" x="0" y="0"><Pin name="in" direction="in" type="pose"/></Node>
          <Link from="clip" fromPin="out" to="out" toPin="in"/>
        </AnimationGraph>
        """;

    // A model with one joint that walks 2 m in a second, as the importer leaves it.
    private static byte[] Walker() => WmdlFile.Write(new ModelData
    {
        Name = "walker",
        Meshes = [new MeshData("body", [new() { Normal = Vector3.UnitZ }, new() { Position = Vector3.UnitX, Normal = Vector3.UnitZ }, new() { Position = Vector3.UnitY, Normal = Vector3.UnitZ }], [0, 1, 2], 0, Vector3.Zero, new Vector3(1, 1, 0)) { SkinVertices = [new(0, 0, 0, 0, Vector4.UnitX), new(0, 0, 0, 0, Vector4.UnitX), new(0, 0, 0, 0, Vector4.UnitX)] }],
        Instances = [new MeshInstance(0, Matrix4x4.Identity, SkinIndex: 0)],
        Materials = [new MaterialData { Name = "m" }],
        Textures = [],
        Lights = [],
        Skins = [new SkinData("rig", [new SkeletonJoint("root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)])],
        Animations = [new AnimationClipData("Walk", 1f, [new AnimationChannelData(0, "root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 0f, 0f, 2f, 0f, 0f], 3)])],
        BoundsMin = Vector3.Zero,
        BoundsMax = new Vector3(1, 1, 0),
    });

    [Fact]
    public void AWatchedSessionPlaysAGraphThatWasEdited()
    {
        Write("packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"/>");
        Write("imported/walker.gltf.wmdl", Walker());
        Write("imported/index.xml", "<Imports version=\"1\"><Import source=\"walker.gltf\" artifact=\"imported/walker.gltf.wmdl\" key=\"\"/></Imports>");
        string file = Write("walk.wagh", Graph(1));
        using ScriptSession session = ScriptSession.StartGame(_root + "/game", _root + "/user", watch: true, runScripts: false);
        Entity walker = session.World.CreateEntity();
        session.World.Set(walker, new ModelRenderer { Model = session.Models.Load("res://walker.gltf") });
        Assert.True(session.Animation.SetGraph(walker, "res://walk.wagh"));
        session.Animation.SetRootMotion(walker, true);
        session.Animation.Update(0.25f);
        Assert.Equal(0.5f, session.Animation.RootMotionDelta(walker).X, 3);

        File.WriteAllText(file, Graph(2));
        var timeout = Stopwatch.StartNew();
        while (session.Animation.RootMotionDelta(walker).X < 0.75f && timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            session.Reload(); // the watcher waits until the file has been quiet for a moment
            session.Animation.Update(0.25f);
            Thread.Sleep(20);
        }

        Assert.Equal(1f, session.Animation.RootMotionDelta(walker).X, 3);
    }
}
