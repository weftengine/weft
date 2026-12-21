using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// Occlusion culling (<c>cull.slang</c>, <c>hiz.slang</c>): the depth of the frame before leaves out what it hides, a second phase after the depth prepass gives back what it hid wrongly, and the picture is the one without
/// culling, frame for frame. What is left out is read from the exact statistics, the picture from the pixels.
/// </summary>
public class GpuOcclusionCullingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    private sealed class Source : IRenderSource
    {
        public List<Placement> Placements { get; } = [];

        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.AddRange(Placements);
            into.AmbientSky = new Vector3(0.1f);
            into.AmbientGround = new Vector3(0.1f);
        }
    }

    /// <summary>A renderer and the images it draws into (made when a size is first asked for).</summary>
    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly Dictionary<(uint, uint), GpuImage> _targets = [];
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public byte[] Render(IRenderSource source, Camera camera, RenderSettings settings, uint width = Width, uint height = Height)
        {
            if (!_targets.TryGetValue((width, height), out GpuImage? target))
            {
                target = _targets[(width, height)] = _device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.ColorAttachment), "Occlusion target");
            }

            Frame frame = _loop.BeginFrame()!;
            Renderer.RenderSource(frame, source, camera, RenderTarget.Offscreen(target), settings, null);
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(target, ImageState.TransferSource);
        }

        public void Dispose()
        {
            _loop.Dispose();
            foreach (GpuImage target in _targets.Values)
            {
                target.Dispose();
            }

            Renderer.Dispose();
        }
    }

    private static RenderSettings Settings(bool occlusion = true) => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = 0f,
        Tonemapper = Tonemapper.PbrNeutral,
        Shadows = false,
        OcclusionCulling = occlusion,
    };

    private static readonly Vector4 s_gray = new(0.5f, 0.5f, 0.5f, 1f);
    private static readonly Vector4 s_red = new(1f, 0f, 0f, 1f);
    private static readonly Vector4 s_green = new(0f, 1f, 0f, 1f);

    private static Camera LookingAlongMinusZ(double x, double z, double y = 0)
    {
        var camera = new Camera { Position = new Double3(x, y, z) };
        camera.LookAt(new Double3(x, y, z - 10));
        return camera;
    }

    private static int RedPixels(byte[] rgba)
    {
        int count = 0;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i] > 200 && rgba[i + 1] < 50 && rgba[i + 2] < 50)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>A wall in front of the camera (at z = 5, the camera at z = 10, looking toward -z), and a box behind it (at the origin) whose colors are the arguments.</summary>
    private static RenderScene WallAndBox(SceneRenderer renderer, float boxZ = 0f, float wallHalfWidth = 8f, AlphaMode wallMode = AlphaMode.Opaque, float wallAlpha = 1f)
    {
        var scene = new TestScene();
        int wall = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, wallAlpha), Unlit = true, AlphaMode = wallMode });
        int box = scene.AddMaterial(new MaterialData { BaseColorFactor = s_red, Unlit = true });
        scene.AddWall(new Vector3(0, 0, 5), wallHalfWidth, 4f, wall);
        scene.AddBox(new Vector3(0, 0, boxZ), Vector3.One, box);
        return renderer.CreateScene(scene.ToModel());
    }

    private static string[] PassesOf(SceneRenderer renderer) => [.. renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name)];

    [Fact]
    public void ABoxBehindAWallIsLeftOutOnceThereIsADepthOfTheFrameBeforeAndThePictureIsTheSame()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        using RenderScene scene = WallAndBox(rig.Renderer);
        using RenderScene referenceScene = WallAndBox(reference.Renderer);
        Camera camera = LookingAlongMinusZ(0, 10);
        byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false));

        // The first frame has no pyramid: both are drawn, and the frame makes the pyramid for the next (no second phase).
        byte[] first = rig.Render(scene, camera, Settings());
        RenderStats stats = rig.Renderer.ReadExactStats()!;
        Assert.Equal(expected, first);
        Assert.Equal(0, stats.Occluded);
        Assert.Equal(2 * 2, stats.Draws);
        string[] passes = PassesOf(rig.Renderer);
        Assert.Contains("Final depth pyramid 0", passes);
        Assert.DoesNotContain("Cull occluded", passes);
        Assert.DoesNotContain("Depth prepass 2", passes);

        // The second: the old pyramid hides the box in the first phase, and the new one, of the wall's depth, hides it again in the second.
        byte[] second = rig.Render(scene, camera, Settings());
        stats = rig.Renderer.ReadExactStats()!;
        Assert.Equal(expected, second);
        Assert.Equal(1, stats.Occluded);
        Assert.Equal(2, stats.Draws);
        Assert.Equal(0, stats.Culled);
        passes = PassesOf(rig.Renderer);
        Assert.Equal(["Clear draw counts", "Cull"], passes.Take(2));
        Assert.True(Array.IndexOf(passes, "Depth prepass") < Array.IndexOf(passes, "Depth pyramid 0"), "the pyramid is made from the first depth prepass");
        Assert.True(Array.IndexOf(passes, "Depth pyramid 0") < Array.IndexOf(passes, "Cull occluded"));
        Assert.True(Array.IndexOf(passes, "Cull occluded") < Array.IndexOf(passes, "Read draw counts"));
        Assert.True(Array.IndexOf(passes, "Read draw counts") < Array.IndexOf(passes, "Depth prepass 2"));
        Assert.True(Array.IndexOf(passes, "Depth prepass 2") < Array.IndexOf(passes, "Final depth pyramid 0"));
        Assert.True(Array.IndexOf(passes, "Final depth pyramid 0") < Array.IndexOf(passes, "Forward"));
        Assert.Equal(0, RedPixels(second));

        // Without occlusion culling none of those passes are there.
        rig.Render(scene, camera, Settings(occlusion: false));
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.Occluded);
        Assert.Equal(4, rig.Renderer.ReadExactStats()!.Draws);
        Assert.DoesNotContain(PassesOf(rig.Renderer), name => name.Contains("pyramid", StringComparison.Ordinal) || name.Contains("occluded", StringComparison.Ordinal) || name == "Depth prepass 2");
    }

    [Fact]
    public void ABoxInFrontOfTheWallIsNeverOccluded()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        using RenderScene scene = WallAndBox(rig.Renderer, boxZ: 7f);
        using RenderScene referenceScene = WallAndBox(reference.Renderer, boxZ: 7f);
        Camera camera = LookingAlongMinusZ(0, 10);
        byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false));
        Assert.True(RedPixels(expected) > 100);

        for (int frame = 0; frame < 4; frame++)
        {
            Assert.Equal(expected, rig.Render(scene, camera, Settings()));
            RenderStats stats = rig.Renderer.ReadExactStats()!;
            Assert.Equal(0, stats.Occluded);
            Assert.Equal(4, stats.Draws);
        }
    }

    [Fact]
    public void ABoxTheCameraUncoversIsDrawnInTheFrameItAppearsInAndEveryFrameOfTheSequenceIsThePictureWithoutCulling()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        using RenderScene scene = WallAndBox(rig.Renderer, wallHalfWidth: 2f);
        using RenderScene referenceScene = WallAndBox(reference.Renderer, wallHalfWidth: 2f);

        // The camera slides sideways past the wall (the box behind it comes into view), jumps across the scene, and comes back; the jumps from where the box is hidden to where it is seen are what the second phase is for.
        var xs = new List<double>();
        for (double x = 0; x <= 8; x += 0.5)
        {
            xs.Add(x);
        }

        xs.AddRange([-30, -3, -2.5, -2, -1.5, -1, -0.5, 0, 0, 0, 12, 0.25, 0.25, 6, 0, 0, -6, 0.25, 0.25, 9, 0, 0, 4, 0, 0, -4.5, 1, 1]);
        int hiddenFrames = 0;
        int visibleFrames = 0;
        int occludedFrames = 0;
        foreach (double x in xs)
        {
            Camera camera = LookingAlongMinusZ(x, 10);
            byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false));
            byte[] actual = rig.Render(scene, camera, Settings());
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"the picture differs with the camera at x = {x}");

            RenderStats stats = rig.Renderer.ReadExactStats()!;
            if (RedPixels(expected) > 0)
            {
                // Seen: it is drawn (in the first phase, or after the second found it uncovered), never counted as hidden.
                visibleFrames++;
                Assert.Equal(0, stats.Occluded);
                Assert.True(stats.Draws >= 2, "the box is drawn (the wall, which is beyond the image's edge for part of the path, may not be)");
            }
            else
            {
                hiddenFrames++;
                occludedFrames += stats.Occluded;
            }
        }

        Assert.True(visibleFrames > 5 && hiddenFrames > 5, $"{visibleFrames} frames with the box seen and {hiddenFrames} without: the sequence should have both");
        Assert.True(occludedFrames > 3, $"the box was left out in {occludedFrames} frames");
    }

    [Fact]
    public void WhatTheFirstPhaseDropsAndTheDepthDoesNotHideIsRescuedInTheSameFrame()
    {
        // The camera stands still for a frame (a pyramid with the wall in it), then the wall moves aside: the old pyramid still hides the box, the first phase leaves it out, and the second must put it back.
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        Camera camera = LookingAlongMinusZ(0, 10);
        byte[] ImageWithWallAt(Rig r, float wallX, bool occlusion, out RenderStats? stats)
        {
            var scene = new TestScene();
            int wall = scene.AddMaterial(new MaterialData { BaseColorFactor = s_gray, Unlit = true });
            int box = scene.AddMaterial(new MaterialData { BaseColorFactor = s_red, Unlit = true });
            scene.AddWall(new Vector3(wallX, 0, 5), 8f, 4f, wall);
            scene.AddBox(new Vector3(0, 0, 0), Vector3.One, box);
            using RenderScene renderScene = r.Renderer.CreateScene(scene.ToModel());
            byte[] image = r.Render(renderScene, camera, Settings(occlusion));
            stats = r.Renderer.ReadExactStats();
            return image;
        }

        ImageWithWallAt(rig, 0f, true, out _);
        byte[] hidden = ImageWithWallAt(rig, 0f, true, out RenderStats? hiddenStats);
        Assert.Equal(1, hiddenStats!.Occluded);
        Assert.Equal(0, RedPixels(hidden));

        byte[] moved = ImageWithWallAt(rig, 30f, true, out RenderStats? movedStats);
        byte[] expected = ImageWithWallAt(reference, 30f, false, out _);
        Assert.Equal(expected, moved);
        Assert.True(RedPixels(moved) > 40, "the box is seen once the wall is gone");
        Assert.Equal(0, movedStats!.Occluded);
        Assert.Equal(2, movedStats.Draws);
    }

    [Fact]
    public void AResizeDropsTheOldPyramidAndEveryFrameIsStillThePictureWithoutCulling()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        using RenderScene scene = WallAndBox(rig.Renderer);
        using RenderScene referenceScene = WallAndBox(reference.Renderer);
        Camera camera = LookingAlongMinusZ(0, 10);

        (uint W, uint H, int Occluded)[] frames = [(Width, Height, 0), (Width, Height, 1), (Width / 2, Height / 2, 0), (Width / 2, Height / 2, 1), (Width + 33, Height + 17, 0), (Width + 33, Height + 17, 1), (Width, Height, 0)];
        foreach ((uint w, uint h, int occluded) in frames)
        {
            byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false), w, h);
            Assert.Equal(expected, rig.Render(scene, camera, Settings(), w, h));
            Assert.Equal(occluded, rig.Renderer.ReadExactStats()!.Occluded);
        }
    }

    [Fact]
    public void ATurnOffAndOnAgainStartsWithoutAPyramid()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = WallAndBox(rig.Renderer);
        Camera camera = LookingAlongMinusZ(0, 10);

        rig.Render(scene, camera, Settings());
        rig.Render(scene, camera, Settings());
        Assert.Equal(1, rig.Renderer.ReadExactStats()!.Occluded);
        rig.Render(scene, camera, Settings(occlusion: false));
        rig.Render(scene, camera, Settings());
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.Occluded);
        Assert.DoesNotContain("Cull occluded", PassesOf(rig.Renderer));
        rig.Render(scene, camera, Settings());
        Assert.Equal(1, rig.Renderer.ReadExactStats()!.Occluded);

        // CullDraws off culls nothing at all, occlusion included.
        RenderSettings noCulling = Settings();
        noCulling.CullDraws = false;
        rig.Render(scene, camera, noCulling);
        RenderStats stats = rig.Renderer.ReadExactStats()!;
        Assert.Equal(0, stats.Occluded);
        Assert.Equal(4, stats.Draws);
        Assert.DoesNotContain(PassesOf(rig.Renderer), name => name.Contains("pyramid", StringComparison.Ordinal));
    }

    [Fact]
    public void AMaskedBoxIsLeftOutLikeAnyOtherAndAHoleInAMaskedWallDoesNotHideWhatIsBehindIt()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        Camera camera = LookingAlongMinusZ(0, 10);

        // A masked box behind a wall: left out.
        TestScene Build(float wallAlpha, AlphaMode wallMode)
        {
            var scene = new TestScene();
            int wall = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, wallAlpha), Unlit = true, AlphaMode = wallMode });
            int box = scene.AddMaterial(new MaterialData { BaseColorFactor = s_red, Unlit = true, AlphaMode = AlphaMode.Mask });
            scene.AddWall(new Vector3(0, 0, 5), 8f, 4f, wall);
            scene.AddBox(Vector3.Zero, Vector3.One, box);
            return scene;
        }

        using (RenderScene scene = rig.Renderer.CreateScene(Build(1f, AlphaMode.Opaque).ToModel()))
        using (RenderScene referenceScene = reference.Renderer.CreateScene(Build(1f, AlphaMode.Opaque).ToModel()))
        {
            byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false));
            rig.Render(scene, camera, Settings());
            Assert.Equal(expected, rig.Render(scene, camera, Settings()));
            Assert.Equal(1, rig.Renderer.ReadExactStats()!.Occluded);
            Assert.Equal(0, RedPixels(expected));
        }

        // A wall whose every texel is a hole leaves no depth: what is behind it is seen, and is not counted as hidden.
        using (RenderScene scene = rig.Renderer.CreateScene(Build(0f, AlphaMode.Mask).ToModel()))
        using (RenderScene referenceScene = reference.Renderer.CreateScene(Build(0f, AlphaMode.Mask).ToModel()))
        {
            byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false));
            rig.Render(scene, camera, Settings());
            Assert.Equal(expected, rig.Render(scene, camera, Settings()));
            Assert.Equal(0, rig.Renderer.ReadExactStats()!.Occluded);
            Assert.True(RedPixels(expected) > 40);
        }
    }

    [Fact]
    public void ASkinnedInstanceIsNeverLeftOutBecauseItsBoxIsTheMeshAtRest()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var skinned = new GpuModel(Device, pool, SkinnedQuad());
        var source = new Source();
        source.Placements.Add(new Placement(skinned, new Double3(0, 0, -3), Quaternion.Identity, Vector3.One, JointMatrices: new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.Identity }));
        source.Placements.Add(new Placement(rig.Renderer.CreateModel(WallModel()), new Double3(0, 0, 5), Quaternion.Identity, Vector3.One));
        Camera camera = LookingAlongMinusZ(0, 10);

        rig.Render(source, camera, Settings());
        rig.Render(source, camera, Settings());
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        // The quad is behind the wall and drawn all the same (two draws): nothing was found hidden.
        Assert.Equal(0, stats.Occluded);
        Assert.Equal(4, stats.Draws);
    }

    private static ModelData WallModel()
    {
        var scene = new TestScene();
        scene.AddWall(Vector3.Zero, 8f, 4f, scene.AddMaterial(new MaterialData { BaseColorFactor = s_gray, Unlit = true }));
        return scene.ToModel();
    }

    private static ModelData SkinnedQuad()
    {
        var vertices = new Vertex[]
        {
            new() { Position = new(-1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(-1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        };
        var mesh = new MeshData("SkinnedQuad", vertices, [0, 1, 2, 0, 2, 3], 0, new(-1f, -1f, 0f), new(1f, 1f, 0f))
        {
            SkinVertices = [new(1, 0, 0, 0, Vector4.UnitX), new(1, 0, 0, 0, Vector4.UnitX), new(1, 0, 0, 0, Vector4.UnitX), new(1, 0, 0, 0, Vector4.UnitX)],
        };
        var skin = new SkinData("Rig", [
            new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
            new SkeletonJoint("Bone", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
        ]);
        return new ModelData
        {
            Name = "SkinnedQuadModel",
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.Identity, SkinIndex: 0)],
            Materials = [new MaterialData { Name = "Red", BaseColorFactor = s_red, Unlit = true }],
            Textures = [],
            Lights = [],
            Skins = [skin],
            Animations = [],
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
        };
    }

    [Fact]
    public void TheDepthPyramidHoldsTheFarthestDepthOfTheImageDownToOneTexel()
    {
        using var rig = new Rig(Device);
        var scene = new TestScene();
        int wall = scene.AddMaterial(new MaterialData { BaseColorFactor = s_gray, Unlit = true });

        // A wall over the right half of the image, 5 away (reverse-Z depth: near / distance), and the sky (0) over the left half. The wall's left edge is the middle of the image, which is between two pixels.
        scene.AddWall(new Vector3(4f, 0, 5), 4f, 4f, wall);
        using RenderScene renderScene = rig.Renderer.CreateScene(scene.ToModel());
        Camera camera = LookingAlongMinusZ(0, 10);
        rig.Render(renderScene, camera, Settings());

        (float[][] levels, uint width, uint height)? pyramid = rig.Renderer.ReadDepthPyramid();
        Assert.NotNull(pyramid);
        var depth = new float[Width * Height];
        for (uint y = 0; y < Height; y++)
        {
            for (uint x = Width / 2; x < Width; x++)
            {
                depth[(y * Width) + x] = camera.Near / 5f;
            }
        }

        // The vertical edges of the wall are above and below the image: only the left edge matters.
        float[][] expected = OcclusionMath.Build(depth, Width, Height);
        Assert.Equal((128u, 64u), (pyramid!.Value.width, pyramid.Value.height));
        Assert.Equal(expected.Length, pyramid.Value.levels.Length);
        for (int level = 0; level < expected.Length; level++)
        {
            Assert.Equal(expected[level].Length, pyramid.Value.levels[level].Length);
            for (int i = 0; i < expected[level].Length; i++)
            {
                Assert.True(MathF.Abs(expected[level][i] - pyramid.Value.levels[level][i]) <= 1e-6f, $"level {level}, texel {i}: expected {expected[level][i]}, the GPU made {pyramid.Value.levels[level][i]}");
            }
        }

        Assert.Equal(0f, pyramid.Value.levels[^1][0]);     // the sky is in the image
    }

    [Fact]
    public void RandomScenesAndCameraPathsAreThePictureWithoutCullingAndSomethingIsLeftOut()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        int occluded = 0;
        int frames = 0;
        for (int sceneNumber = 0; sceneNumber < 4; sceneNumber++)
        {
            // Walls of random size and distance with boxes of random colors, both in front of and behind them.
            var random = new Random(100 + sceneNumber);
            var scene = new TestScene();
            for (int i = 0; i < 8; i++)
            {
                int material = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.2f + (0.8f * (float)random.NextDouble()), 0.2f + (0.8f * (float)random.NextDouble()), 0.2f + (0.8f * (float)random.NextDouble()), 1f), Unlit = true });
                scene.AddWall(new Vector3((float)((random.NextDouble() - 0.5) * 24), (float)((random.NextDouble() - 0.5) * 10), 4f - (float)(random.NextDouble() * 14)), 1f + (float)(random.NextDouble() * 4), 1f + (float)(random.NextDouble() * 3), material);
            }

            for (int i = 0; i < 120; i++)
            {
                int material = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.3f + (0.7f * (float)random.NextDouble()), 0.3f + (0.7f * (float)random.NextDouble()), 0.3f + (0.7f * (float)random.NextDouble()), 1f), Unlit = true });
                scene.AddBox(new Vector3((float)((random.NextDouble() - 0.5) * 30), (float)((random.NextDouble() - 0.5) * 14), 5f - (float)(random.NextDouble() * 25)), new Vector3(0.3f + (float)(random.NextDouble() * 1.5)), material);
            }

            using RenderScene renderScene = rig.Renderer.CreateScene(scene.ToModel());
            using RenderScene referenceScene = reference.Renderer.CreateScene(scene.ToModel());
            for (int step = 0; step < 14; step++)
            {
                // A path with smooth stretches and a cut now and then.
                bool cut = step % 6 == 5;
                var position = new Double3((step * 0.7) - 4 + (cut ? 9 : 0), (random.NextDouble() - 0.5) * 3, 11 + (step % 3));
                var camera = new Camera { Position = position };
                camera.LookAt(new Double3(position.X + ((random.NextDouble() - 0.5) * 6), (random.NextDouble() - 0.5) * 4, -5));
                byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false));
                byte[] actual = rig.Render(renderScene, camera, Settings());
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"scene {sceneNumber}, frame {step}: the picture differs");
                occluded += rig.Renderer.ReadExactStats()!.Occluded;
                frames++;
            }
        }

        Assert.True(occluded > frames, $"{occluded} instances left out in {frames} frames");
    }

    [Fact]
    public void TheJitterOfTemporalAntiAliasingAndAmbientOcclusionSeeTheFinalDepth()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        using RenderScene scene = WallAndBox(rig.Renderer, wallHalfWidth: 2f);
        using RenderScene referenceScene = WallAndBox(reference.Renderer, wallHalfWidth: 2f);
        RenderSettings Make(bool occlusion)
        {
            RenderSettings settings = Settings(occlusion);
            settings.Taa = true;
            settings.Gtao = true;
            return settings;
        }

        // The box slides out from behind the wall's edge while TAA jitters the picture by a fraction of a pixel each frame.
        for (int step = 0; step < 18; step++)
        {
            Camera camera = LookingAlongMinusZ(step * 0.35, 10);
            byte[] expected = reference.Render(referenceScene, camera, Make(false));
            Assert.True(expected.AsSpan().SequenceEqual(rig.Render(scene, camera, Make(true))), $"frame {step}: the picture differs");
        }
    }

    [Fact]
    public void WithoutIndirectCountTheSecondPhaseDrawsTheSameFrames()
    {
        if (!Device.SupportsDrawIndirectCount)
        {
            Assert.Skip("This device cannot take the draw count from a buffer: the fallback is the only path it has.");
        }

        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        rig.Renderer.UseDrawIndirectCount = false;
        using RenderScene scene = WallAndBox(rig.Renderer, wallHalfWidth: 2f);
        using RenderScene referenceScene = WallAndBox(reference.Renderer, wallHalfWidth: 2f);
        int occluded = 0;
        for (int step = 0; step < 14; step++)
        {
            Camera camera = LookingAlongMinusZ(step * 0.6, 10);
            byte[] expected = reference.Render(referenceScene, camera, Settings(occlusion: false));
            Assert.True(expected.AsSpan().SequenceEqual(rig.Render(scene, camera, Settings())), $"frame {step}: the picture differs");
            occluded += rig.Renderer.ReadExactStats()!.Occluded;
        }

        Assert.True(occluded > 0);
    }

    [Fact]
    public void ManyInstancesBehindAWallAreLeftOutAndTheSameInstancesInTheOpenAreNot()
    {
        using var rig = new Rig(Device);
        const int Count = 3000;
        Camera camera = LookingAlongMinusZ(0, 10);
        foreach ((float wallZ, bool behind) in new[] { (5f, true), (-20f, false) })
        {
            // A grid of small boxes at the origin and a wall that is in front of it, or far behind.
            var scene = new TestScene();
            int box = scene.AddMaterial(new MaterialData { BaseColorFactor = s_green, Unlit = true });
            int wall = scene.AddMaterial(new MaterialData { BaseColorFactor = s_gray, Unlit = true });
            for (int i = 0; i < Count; i++)
            {
                scene.AddBox(new Vector3(-3f + ((i % 60) * 0.1f), -1.5f + ((i / 60) * 0.06f), 0f), new Vector3(0.05f), box);
            }

            scene.AddWall(new Vector3(0, 0, wallZ), 8f, 4f, wall);
            using RenderScene renderScene = rig.Renderer.CreateScene(scene.ToModel());
            rig.Render(renderScene, camera, Settings());
            rig.Render(renderScene, camera, Settings());
            RenderStats stats = rig.Renderer.ReadExactStats()!;
            Assert.Equal(behind ? Count : 0, stats.Occluded);
            Assert.Equal(behind ? 2 : 2 * (Count + 1), stats.Draws);
        }
    }
}
