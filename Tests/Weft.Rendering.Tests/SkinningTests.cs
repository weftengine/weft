using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Tests;
using Weft.Content.Import;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

public class SkinningTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Width = 64;
    private const int Height = 64;

    private static ModelData SkinnedQuadModel()
    {
        var vertices = new Vertex[]
        {
            new() { Position = new(-1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(-1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        };
        var skinVertices = new SkinVertex[]
        {
            new(1, 0, 0, 0, Vector4.UnitX),
            new(1, 0, 0, 0, Vector4.UnitX),
            new(1, 0, 0, 0, Vector4.UnitX),
            new(1, 0, 0, 0, Vector4.UnitX),
        };
        var mesh = new MeshData(
            "SkinnedQuad",
            vertices,
            [0, 1, 2, 0, 2, 3],
            0,
            new(-1f, -1f, 0f),
            new(1f, 1f, 0f))
        {
            SkinVertices = skinVertices,
        };
        var skin = new SkinData("Rig", [
            new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
            new SkeletonJoint("Bone", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
        ]);
        var clip = new AnimationClipData("SlideRight", 1f, [
            new AnimationChannelData(1, "Bone", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 0f, 0f, 5f, 0f, 0f], 3),
        ]);
        return new ModelData
        {
            Name = "SkinnedQuadModel",
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.Identity, SkinIndex: 0)],
            Materials = [new MaterialData { Name = "RedUnlit", BaseColorFactor = new(1f, 0f, 0f, 1f), Unlit = true }],
            Textures = [],
            Lights = [],
            Skins = [skin],
            Animations = [clip],
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
        };
    }

    private static (byte R, byte G, byte B) RenderCenterPixel(GraphicsDevice device, SceneRenderer renderer, IRenderSource source)
    {
        using GpuImage target = device.CreateImage(new ImageDescription(Weft.Core.Graphics.PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "SkinOut");
        using FrameLoop loop = device.CreateFrameLoop(framesInFlight: 1);
        var camera = new Camera { Position = new(0, 0, 2.5), Pitch = 0f, Yaw = 0f };
        var settings = new RenderSettings
        {
            ExposureMode = ExposureMode.Fixed,
            Ev100 = 0f,
            Tonemapper = Tonemapper.PbrNeutral,
            Shadows = false,
            Gtao = false,
            Taa = false,
            Bloom = false,
            SkyColor = new Vector3(0f, 0f, 1f),
        };

        Frame frame = loop.BeginFrame()!;
        if (source is Crowd)
        {
            renderer.RenderSource(frame, source, camera, RenderTarget.Offscreen(target), settings, null);
        }
        else if (source is RenderScene scene)
        {
            renderer.Render(frame, scene, camera, RenderTarget.Offscreen(target), settings);
        }
        else if (source is RenderWorld world)
        {
            renderer.Render(frame, world, camera, RenderTarget.Offscreen(target), settings);
        }

        loop.EndFrame(frame);
        device.WaitIdle();
        byte[] pixels = device.ReadImage(target, ImageState.TransferSource);
        int center = ((Height / 2) * Width + (Width / 2)) * 4;
        return (pixels[center], pixels[center + 1], pixels[center + 2]);
    }

    [Fact]
    public void ComputeSkinningMovesSkinnedMeshVertices()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using RenderScene scene = renderer.CreateScene(SkinnedQuadModel());

        // Rest pose: quad covers center -> red.
        scene.JointMatrices = new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.Identity };
        (byte r0, byte g0, byte b0) = RenderCenterPixel(Device, renderer, scene);
        Assert.True(r0 > 180 && b0 < 50, $"Expected red at center in rest pose, got ({r0},{g0},{b0})");

        // Translate joint 1 by +5 X: quad moves off-screen -> blue sky at center.
        scene.JointMatrices = new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.CreateTranslation(5f, 0f, 0f) };
        (byte r1, byte g1, byte b1) = RenderCenterPixel(Device, renderer, scene);
        Assert.True(b1 > 180 && r1 < 50, $"Expected blue sky after skinning translation, got ({r1},{g1},{b1})");
    }

    // Every placement stands in the middle; the joint matrices of all but the last move it out of the picture.
    private sealed class Crowd(GpuModel model, int count, int joints) : IRenderSource
    {
        public void Gather(SceneGather into, Double3 camera)
        {
            var away = new Matrix4x4[joints];
            Array.Fill(away, Matrix4x4.CreateTranslation(50f, 0f, 0f));
            var here = new Matrix4x4[joints];
            Array.Fill(here, Matrix4x4.Identity);
            for (int i = 0; i < count; i++)
            {
                into.Placements.Add(new Placement(model, Double3.Zero, Quaternion.Identity, Vector3.One, JointMatrices: i == count - 1 ? here : away, Key: (ulong)i + 1));
            }
        }
    }

    [Fact]
    public void ACrowdWithMoreJointsThanTheFramesUploadMemoryHoldsIsDrawn()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using RenderScene scene = renderer.CreateScene(SkinnedQuadModel());

        // 300 characters of 256 joints: 4.7 MiB of matrices, and the memory of a frame is 4 MiB to begin with.
        (byte r, _, byte b) = RenderCenterPixel(Device, renderer, new Crowd(scene.Model, 300, 256));
        Assert.True(r > 180 && b < 50, $"Expected the last of the crowd in the middle, got R={r} B={b}");
    }

    [Fact]
    public void AnimatorAndAnimationSystemDriveSkinnedEntity()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        var files = new VirtualFileSystem();
        using var models = new ModelLibrary(files, new ContentLoader(files));
        models.Attach(renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        uint modelId = models.Add(SkinnedQuadModel());

        using var world = new World();
        using var anim = new AnimationSystem(world, models);
        using var renderWorld = new RenderWorld(world, models, animations: anim) { WaitForModels = true };

        Entity entity = world.CreateEntity("SkinnedActor");
        world.Set(entity, Transform.Identity);
        world.Set(entity, new ModelRenderer { Model = modelId });
        world.Progress(0f);
        Assert.True(anim.Play(entity, "SlideRight", loop: false, speed: 1f));

        anim.Update(0f);
        (byte r0, _, byte b0) = RenderCenterPixel(Device, renderer, renderWorld);
        Assert.True(r0 > 180 && b0 < 50, $"Expected red at t=0, got R={r0} B={b0}");

        anim.Update(1f);
        (byte r1, _, byte b1) = RenderCenterPixel(Device, renderer, renderWorld);
        Assert.True(b1 > 180 && r1 < 50, $"Expected blue sky at t=1, got R={r1} B={b1}");
    }

    [Fact]
    public void AFileWithOnlyClipsStandsInAWorldAndDrawsNothing()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        var files = new VirtualFileSystem();
        using var models = new ModelLibrary(files, new ContentLoader(files));
        models.Attach(renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        byte[] walk = new RigGltf(new RigGltf.Joint("Hips", -1, Vector3.UnitY)).Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitX)).ToBytes();
        uint clips = models.Add(GltfLoader.Load(walk, "", new ContentOptions(), "walk"));
        uint quad = models.Add(SkinnedQuadModel());
        using var world = new World();
        using var anim = new AnimationSystem(world, models);
        using var renderWorld = new RenderWorld(world, models, animations: anim) { WaitForModels = true };
        Entity nothing = world.CreateEntity("Clips");
        world.Set(nothing, Transform.Identity);
        world.Set(nothing, new ModelRenderer { Model = clips });
        world.Progress(0f);
        anim.Update(0.5f);
        (byte r, _, byte b) = RenderCenterPixel(Device, renderer, renderWorld);
        Assert.True(b > 180 && r < 50, $"Expected blue sky, got R={r} B={b}");

        Entity actor = world.CreateEntity("Actor");
        world.Set(actor, Transform.Identity);
        world.Set(actor, new ModelRenderer { Model = quad });
        world.Progress(0f);
        (r, _, b) = RenderCenterPixel(Device, renderer, renderWorld);
        Assert.True(r > 180 && b < 50, $"Expected what stands beside it to be drawn, got R={r} B={b}");
    }
}
