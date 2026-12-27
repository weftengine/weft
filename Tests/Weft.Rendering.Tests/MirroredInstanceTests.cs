using System;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Reflection;
using Weft.Rendering.Animation;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>A mesh placed by a transform that mirrors (a negative scale) looks like the mesh whose vertices were mirrored: the same faces are culled, in every pass, and its normal map is lit from the same side.</summary>
public class MirroredInstanceTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    /// <summary>What mirrors the mesh: its node in the model, the scale of its entity, or the joints it is skinned to (the scale of a skeleton's root).</summary>
    public enum MirroredBy
    {
        Node,
        Entity,
        Joints,
        EntityAndJoints,
    }

    public static MatrixTheoryData<MirroredBy, AlphaMode, bool> Cases { get; } = new(Enum.GetValues<MirroredBy>(), Enum.GetValues<AlphaMode>(), [false, true]);

    [Theory]
    [MemberData(nameof(Cases))]
    public void AMirroredMeshLooksLikeOneMadeMirrored(MirroredBy by, AlphaMode alpha, bool doubleSided)
    {
        // Not the same everywhere: a mirrored mesh that is drawn as if it were not differs.
        Matrix4x4 mirror = Matrix4x4.CreateScale(-1.3f, 1f, 0.8f);
        Matrix4x4 second = by == MirroredBy.EntityAndJoints ? mirror : Matrix4x4.Identity;
        MeshData sphere = new TestScene().AddSphere(Vector3.Zero, 0.9f, 0).ToModel().Meshes[0];
        var material = new MaterialData
        {
            BaseColorFactor = new Vector4(0.8f, 0.4f, 0.3f, alpha == AlphaMode.Blend ? 0.6f : 1f),
            RoughnessFactor = 0.4f,
            MetallicFactor = 0f,
            AlphaMode = alpha,
            DoubleSided = doubleSided,
            NormalTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f),
        };

        byte[] expected = Render(Model(TestScene.Baked(sphere, mirror * second), material, Matrix4x4.Identity, null), Vector3.One);
        byte[] actual = by switch
        {
            MirroredBy.Node => Render(Model(sphere, material, mirror, null), Vector3.One),
            MirroredBy.Entity => Render(Model(sphere, material, Matrix4x4.Identity, null), new Vector3(-1.3f, 1f, 0.8f)),
            MirroredBy.Joints => Render(Model(sphere, material, Matrix4x4.Identity, new Vector3(-1.3f, 1f, 0.8f)), Vector3.One),
            _ => Render(Model(sphere, material, Matrix4x4.Identity, new Vector3(-1.3f, 1f, 0.8f)), new Vector3(-1.3f, 1f, 0.8f)),
        };
        byte[] nothing = Render(null, Vector3.One);

        Assert.True(Different(nothing, expected) > 1000, $"only {Different(nothing, expected)} pixels show the mesh");
        Assert.True(Different(expected, actual) < 30, $"{Different(expected, actual)} pixels differ from the mesh made mirrored");
    }

    private static int Different(byte[] a, byte[] b)
    {
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            count += Math.Abs(a[i] - b[i]) > 6 || Math.Abs(a[i + 1] - b[i + 1]) > 6 || Math.Abs(a[i + 2] - b[i + 2]) > 6 ? 1 : 0;
        }

        return count;
    }

    /// <summary>A model of the mesh, with a normal map that leans to one side everywhere, skinned to one joint of the scale <paramref name="joint"/> when it is given.</summary>
    private static ModelData Model(MeshData mesh, MaterialData material, Matrix4x4 node, Vector3? joint)
    {
        byte[] leaning = [.. Enumerable.Repeat(new byte[] { 150, 210, 220, 255 }, 16).SelectMany(p => p)];
        return new ModelData
        {
            Name = "mirrored",
            Meshes = [joint is null ? mesh : new MeshData(mesh.Name, mesh.Vertices, mesh.Indices, 0, mesh.BoundsMin, mesh.BoundsMax) { SkinVertices = [.. Enumerable.Repeat(new SkinVertex(0, 0, 0, 0, Vector4.UnitX), mesh.Vertices.Length)] }],
            Instances = [new MeshInstance(0, node, SkinIndex: joint is null ? -1 : 0)],
            Materials = [material],
            Textures = [new TextureData("leaning", PixelFormat.R8G8B8A8Unorm, 4, 4, [leaning], false, new SamplerData(TextureFilter.Nearest, false, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge))],
            Lights = [],
            Skins = joint is { } scale ? [new SkinData("Rig", [new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, scale)])] : [],
            Animations = joint is { } held ? [new AnimationClipData("Hold", 1f, [new AnimationChannelData(0, "Root", AnimationTargetPath.Scale, AnimationInterpolation.Linear, [0f, 1f], [held.X, held.Y, held.Z, held.X, held.Y, held.Z], 3)])] : [],
            BoundsMin = new Vector3(-1.5f),
            BoundsMax = new Vector3(1.5f),
        };
    }

    /// <summary>The mesh (when there is one) above a ground, lit and shadowed by a sun from the side.</summary>
    private byte[] Render(ModelData? model, Vector3 scale)
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        var files = new VirtualFileSystem();
        using var models = new ModelLibrary(files, new ContentLoader(files));
        models.Attach(renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        using var world = new World();
        using var animations = new AnimationSystem(world, models);
        using var renderWorld = new RenderWorld(world, models, animations: animations) { WaitForModels = true };
        var ground = new TestScene();
        ground.AddGround(8f, ground.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.7f, 0.7f, 0.7f, 1f), RoughnessFactor = 0.9f, MetallicFactor = 0f }));
        Entity floor = world.CreateEntity("Ground");
        world.Set(floor, Transform.Identity);
        world.Set(floor, new ModelRenderer { Model = models.Add(ground.ToModel()) });
        Entity sun = world.CreateEntity("Sun");
        world.Set(sun, Transform.Identity with { Rotation = Quaternion.CreateFromYawPitchRoll(-0.9f, -0.9f, 0f) });
        world.Set(sun, Light.Sun(Vector3.One, 3f, castsShadows: true));
        if (model is not null)
        {
            Entity mesh = world.CreateEntity("Mesh");
            world.Set(mesh, Transform.Identity with { Position = new Double3(0, 1.2, 0), Scale = scale });
            world.Set(mesh, new ModelRenderer { Model = models.Add(model) });
            world.Progress(0f);
            Assert.Equal(model.Skins.Count > 0, animations.Play(mesh, "Hold"));
        }

        world.Progress(0f);
        animations.Update(0f);

        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Mirrored");
        using FrameLoop loop = Device.CreateFrameLoop(framesInFlight: 1);
        var camera = new Camera { Position = new Double3(1.2, 2.4, 4.2) };
        camera.LookAt(new Double3(0, 0.9, 0));
        RenderSettings settings = Legacy.Settings();
        settings.Taa = false;
        settings.Bloom = false;
        Frame frame = loop.BeginFrame()!;
        renderer.Render(frame, renderWorld, camera, RenderTarget.Offscreen(target), settings);
        loop.EndFrame(frame);
        Device.WaitIdle();
        return Device.ReadImage(target, ImageState.TransferSource);
    }
}
