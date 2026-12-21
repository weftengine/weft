using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The cull pass (<c>cull.slang</c>): the opaque and masked instances are tested against the camera's frustum on the GPU and their draws listed into commands, which the depth prepass and the forward pass draw
/// indirectly. What it decides is checked by the statistics (<see cref="SceneRenderer.ReadExactStats"/>, which waits for the frame) and by what is on the screen.
/// </summary>
public class GpuCullingTests(GpuFixture gpu) : GpuTest(gpu)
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

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Cull target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public byte[] Render(IRenderSource source, Camera camera, RenderSettings? settings = null)
        {
            Frame frame = _loop.BeginFrame()!;
            Renderer.RenderSource(frame, source, camera, RenderTarget.Offscreen(_target), settings ?? Settings(), null);
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    private static RenderSettings Settings(bool cull = true) => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = 0f,
        Tonemapper = Tonemapper.PbrNeutral,
        Shadows = false,
        CullDraws = cull,
    };

    private static ModelData ColorQuad(Vector4 color, MaterialData? material = null, float half = 0.5f)
    {
        var vertices = new Vertex[]
        {
            new() { Position = new(-half, -half, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(half, -half, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(half, half, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(-half, half, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        };
        return new ModelData
        {
            Name = "quad",
            Meshes = [new MeshData("quad", vertices, [0, 1, 2, 0, 2, 3], 0, new(-half, -half, 0f), new(half, half, 0f))],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [material ?? new MaterialData { BaseColorFactor = color, Unlit = true }],
            Textures = [],
            Lights = [],
            BoundsMin = new(-half, -half, 0f),
            BoundsMax = new(half, half, 0f),
        };
    }

    private static Placement At(GpuModel model, double x, double y, double z) => new(model, new Double3(x, y, z), Quaternion.Identity, Vector3.One);

    private static Camera LookingAlongMinusZ(double z)
    {
        var camera = new Camera { Position = new Double3(0, 0, z) };
        camera.LookAt(new Double3(0, 0, 0));
        return camera;
    }

    private static (byte R, byte G, byte B) PixelOf(byte[] rgba, Camera camera, Vector3 point)
    {
        // The view has no translation: the renderer works relative to the camera.
        Vector4 clip = Vector4.Transform(new Vector4(point - (Vector3)camera.Position, 1f), camera.View * camera.Projection(Width / (float)Height));
        int x = Math.Clamp((int)(((clip.X / clip.W) * 0.5f + 0.5f) * Width), 0, (int)Width - 1);
        int y = Math.Clamp((int)(((clip.Y / clip.W) * 0.5f + 0.5f) * Height), 0, (int)Height - 1);
        int i = ((y * (int)Width) + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2]);
    }

    private static void AssertColor((byte R, byte G, byte B) actual, string name, bool r, bool g, bool b)
    {
        static bool Matches(byte channel, bool on) => on ? channel > 200 : channel < 50;
        Assert.True(Matches(actual.R, r) && Matches(actual.G, g) && Matches(actual.B, b), $"Expected {name}, got ({actual.R},{actual.G},{actual.B})");
    }

    private static Frustum FrustumOf(Camera camera)
    {
        Matrix4x4 view = camera.View;
        return Frustum.FromCamera(
            new Vector3(view.M11, view.M21, view.M31),
            new Vector3(view.M12, view.M22, view.M32),
            new Vector3(-view.M13, -view.M23, -view.M33),
            MathF.Tan(camera.VerticalFov * 0.5f),
            Width / (float)Height,
            camera.Near);
    }

    [Fact]
    public void TheGpuKeepsWhatACpuReferenceKeepsOnARandomScene()
    {
        using var rig = new Rig(Device);
        var random = new Random(5);
        var scene = new TestScene();
        int material = scene.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, Unlit = true });
        const int count = 700;
        var centers = new Vector3[count];
        var halves = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            centers[i] = new Vector3((float)((random.NextDouble() - 0.5) * 80), (float)((random.NextDouble() - 0.5) * 30), (float)((random.NextDouble() - 0.5) * 80));
            halves[i] = new Vector3(0.2f + (float)random.NextDouble(), 0.2f + (float)random.NextDouble(), 0.2f + (float)random.NextDouble());
            scene.AddBox(centers[i], halves[i] * 2f, material);
        }

        var camera = new Camera { Position = new Double3(1, 2, 3) };
        camera.LookAt(new Double3(5, -1, -30));
        using RenderScene renderScene = rig.Renderer.CreateScene(scene.ToModel());
        byte[] culledImage = rig.Render(renderScene, camera);
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        // The same test on the CPU, with a hair of slack either way for a box that is exactly on a plane.
        Frustum frustum = FrustumOf(camera);
        Vector3 origin = (Vector3)camera.Position;
        int atLeast = 0;
        int atMost = 0;
        for (int i = 0; i < count; i++)
        {
            atLeast += frustum.Intersects(centers[i] - origin, Vector3.Max(halves[i] - new Vector3(1e-3f), Vector3.Zero)) ? 1 : 0;
            atMost += frustum.Intersects(centers[i] - origin, halves[i] + new Vector3(1e-3f)) ? 1 : 0;
        }

        int survivors = stats.Draws / 2;       // each is drawn by the depth prepass and by the forward pass
        Assert.InRange(survivors, atLeast, atMost);
        Assert.Equal(count - survivors, stats.Culled);
        Assert.True(survivors > 40 && count - survivors > 40, $"{survivors} of {count} survive: the scene should have both kinds");

        // Without culling every box is drawn, and the picture is the one with it.
        byte[] fullImage = rig.Render(renderScene, camera, Settings(cull: false));
        RenderStats full = rig.Renderer.ReadExactStats()!;
        Assert.Equal(count * 2, full.Draws);
        Assert.Equal(0, full.Culled);
        Assert.Equal(fullImage, culledImage);
    }

    [Fact]
    public void WithoutIndirectCountTheUnusedCommandsAreZeroAndTheImageIsTheSame()
    {
        if (!Device.SupportsDrawIndirectCount)
        {
            Assert.Skip("This device cannot take the draw count from a buffer: the fallback is the only path it has.");
        }

        using var rig = new Rig(Device);
        var random = new Random(9);
        var scene = new TestScene();
        int red = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true });
        int green = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 1f, 0f, 1f), Unlit = true, DoubleSided = true });
        for (int i = 0; i < 300; i++)
        {
            var center = new Vector3((float)((random.NextDouble() - 0.5) * 60), (float)((random.NextDouble() - 0.5) * 20), (float)((random.NextDouble() - 0.5) * 60));
            scene.AddBox(center, new Vector3(1.5f), i % 2 == 0 ? red : green);
        }

        var camera = new Camera { Position = new Double3(0, 0, 40) };
        camera.LookAt(new Double3(0, 0, 0));
        using RenderScene renderScene = rig.Renderer.CreateScene(scene.ToModel());

        Assert.True(rig.Renderer.UseDrawIndirectCount);
        byte[] withCount = rig.Render(renderScene, camera);
        RenderStats countStats = rig.Renderer.ReadExactStats()!;
        rig.Renderer.UseDrawIndirectCount = false;
        byte[] withoutCount = rig.Render(renderScene, camera);
        RenderStats plainStats = rig.Renderer.ReadExactStats()!;

        Assert.Equal(withCount, withoutCount);
        // The first frame has no depth of an earlier frame to cull with; the second does, and leaves out what it hides (two draws each: depth prepass and forward). The rest is the same.
        Assert.Equal(0, countStats.Occluded);
        Assert.Equal(countStats.Draws, plainStats.Draws + (2 * plainStats.Occluded));
        Assert.Equal(countStats.Culled, plainStats.Culled);
        Assert.True(countStats.Draws > 0 && countStats.Culled > 0);
    }

    [Fact]
    public void InstancesGoInARangeOfTheirBucketAndTheirBlockOfIndices()
    {
        using var rig = new Rig(Device);
        var scene = new TestScene();
        int plain = scene.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, Unlit = true });
        int twoSided = scene.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, Unlit = true, DoubleSided = true });
        int mask = scene.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, Unlit = true, AlphaMode = AlphaMode.Mask });
        int blend = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(1f, 1f, 1f, 0.5f), Unlit = true, AlphaMode = AlphaMode.Blend });
        scene.AddBox(new Vector3(-3, 0, 0), Vector3.One, plain);
        scene.AddBox(new Vector3(-1.5f, 0, 0), Vector3.One, twoSided);
        scene.AddBox(new Vector3(0, 0, 0), Vector3.One, mask);
        scene.AddBox(new Vector3(1.5f, 0, 0), Vector3.One, plain);
        scene.AddBox(new Vector3(3, 0, 0), Vector3.One, blend);
        using RenderScene renderScene = rig.Renderer.CreateScene(scene.ToModel());

        rig.Render(renderScene, LookingAlongMinusZ(10));
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        // Four opaque and masked draws in three ranges (the two plain boxes share one); the blended box is not listed by the GPU, the CPU draws it (in the forward pass only).
        var found = new Dictionary<uint, uint>();
        foreach (DrawRanges.Range range in rig.Renderer.DrawRangeLayout.Ranges)
        {
            found[range.Bucket] = range.Capacity;
        }

        Assert.Equal(
            new Dictionary<uint, uint>
            {
                [DrawBuckets.BucketOf(DrawClass.Opaque, false, 0)] = 2,
                [DrawBuckets.BucketOf(DrawClass.Opaque, true, 0)] = 1,
                [DrawBuckets.BucketOf(DrawClass.Mask, false, 0)] = 1,
            },
            found);
        Assert.Equal((4 * 2) + 1, stats.Draws);
        Assert.Equal(0, stats.Culled);
    }

    [Fact]
    public void ABlendedDrawIsCulledOnTheCpuAndCountedWithTheGpusCulls()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var opaque = new GpuModel(Device, pool, ColorQuad(new Vector4(1f, 0f, 0f, 1f)));
        using var blended = new GpuModel(Device, pool, ColorQuad(default, new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 1f, 0.5f), Unlit = true, AlphaMode = AlphaMode.Blend }));
        var source = new Source();
        source.Placements.Add(At(opaque, -1, 0, 0));
        source.Placements.Add(At(opaque, 1, 0, 30));     // behind the camera, which is at z = 10
        source.Placements.Add(At(blended, 0, 0, 0));
        source.Placements.Add(At(blended, 0, 0, 30));    // behind it too

        byte[] image = rig.Render(source, LookingAlongMinusZ(10));
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        Assert.Equal(2 + 1, stats.Draws);      // the red quad in the two passes, the blended one in the forward pass
        Assert.Equal(1 + 1, stats.Culled);     // one by the GPU, one by the CPU
        AssertColor(PixelOf(image, LookingAlongMinusZ(10), new Vector3(-1, 0, 0)), "the red quad", true, false, false);
        (byte r, byte g, byte b) = PixelOf(image, LookingAlongMinusZ(10), Vector3.Zero);
        Assert.True(b > 200 && r < 130 && g < 150, $"the blue quad is blended over the sky (151, 181, 219): ({r},{g},{b})");
    }

    [Fact]
    public void ModelsWhoseIndicesAreInSeveralBlocksAllDrawInOneFrame()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device, 12, 12);      // two quads (six indices each) to a block
        Vector4[] colors = [new(1f, 0f, 0f, 1f), new(0f, 1f, 0f, 1f), new(0f, 0f, 1f, 1f), new(1f, 1f, 0f, 1f), new(0f, 1f, 1f, 1f)];
        var models = colors.Select(c => new GpuModel(Device, pool, ColorQuad(c, half: 0.6f))).ToList();
        try
        {
            Assert.Equal(3, models.Select(m => m.IndexRange.Buffer).Distinct().Count());
            var source = new Source();
            for (int i = 0; i < models.Count; i++)
            {
                source.Placements.Add(At(models[i], (i - 2) * 1.5, 0, 0));
            }

            Camera camera = LookingAlongMinusZ(8);
            byte[] image = rig.Render(source, camera);
            RenderStats stats = rig.Renderer.ReadExactStats()!;

            // One bucket, three blocks: three ranges of two, two and one.
            Assert.Equal([2u, 2u, 1u], rig.Renderer.DrawRangeLayout.Ranges.ToArray().Select(r => r.Capacity).Order().Reverse().ToArray());
            Assert.Equal(10, stats.Draws);
            Assert.Equal(0, stats.Culled);
            bool[][] expected = [[true, false, false], [false, true, false], [false, false, true], [true, true, false], [false, true, true]];
            for (int i = 0; i < models.Count; i++)
            {
                AssertColor(PixelOf(image, camera, new Vector3((i - 2) * 1.5f, 0, 0)), $"quad {i}", expected[i][0], expected[i][1], expected[i][2]);
            }
        }
        finally
        {
            models.ForEach(m => m.Dispose());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(129)]
    [InlineData(1000)]
    public void AnyNumberOfInstancesIsCulledAndDrawn(int count)
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, ColorQuad(new Vector4(1f, 0f, 1f, 1f), half: 0.1f));
        var source = new Source();
        for (int i = 0; i < count; i++)
        {
            source.Placements.Add(At(model, ((i % 40) - 20) * 0.3, ((i / 40) - 12) * 0.3, 0));
        }

        byte[] image = rig.Render(source, LookingAlongMinusZ(20));
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        Assert.Equal(count * 2, stats.Draws);
        Assert.Equal(0, stats.Culled);
        Assert.Equal(count == 0 ? 0 : 1, rig.Renderer.DrawRangeLayout.Count);
        Assert.Equal((uint)count, rig.Renderer.DrawRangeLayout.TotalCommands);
        if (count > 0)
        {
            AssertColor(PixelOf(image, LookingAlongMinusZ(20), new Vector3(-6f, -3.6f, 0)), "the first quad", true, false, true);
        }
    }

    [Fact]
    public void AnEmptySceneDrawsNothingAndTheNextFrameWithSomethingStillWorks()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, ColorQuad(new Vector4(0f, 1f, 0f, 1f)));
        var empty = new Source();
        var full = new Source();
        full.Placements.Add(At(model, 0, 0, 0));
        Camera camera = LookingAlongMinusZ(5);

        rig.Render(empty, camera);
        RenderStats stats = rig.Renderer.ReadExactStats()!;
        Assert.Equal(0, stats.Draws);
        Assert.Equal(0, stats.Culled);
        Assert.Equal(0, rig.Renderer.DrawRangeLayout.Count);

        AssertColor(PixelOf(rig.Render(full, camera), camera, Vector3.Zero), "the quad", false, true, false);
        Assert.Equal(2, rig.Renderer.ReadExactStats()!.Draws);
        rig.Render(empty, camera);
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.Draws);
    }

    [Fact]
    public void LastStatsHasTheGpuCountsOfAnEarlierFrameWithoutWaitingForThem()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, ColorQuad(new Vector4(1f, 1f, 1f, 1f)));
        var source = new Source();
        source.Placements.Add(At(model, 0, 0, 0));
        source.Placements.Add(At(model, 1, 0, 0));
        source.Placements.Add(At(model, 0, 0, 30));      // behind the camera

        var published = new List<(int Draws, int Culled)>();
        for (int i = 0; i < 4; i++)
        {
            rig.Render(source, LookingAlongMinusZ(5));
            RenderStats last = rig.Renderer.LastStats!;
            published.Add((last.Draws, last.Culled));
        }

        // Two frames are in flight: the first two have nothing to publish yet, then every frame has the counts of the one two before it.
        Assert.Equal((0, 0), published[0]);
        Assert.Equal((0, 0), published[1]);
        Assert.Equal((4, 1), published[2]);
        Assert.Equal((4, 1), published[3]);
        Assert.Equal(4, rig.Renderer.ReadExactStats()!.Draws);
    }

    [Fact]
    public void TheCommandsAndTheirCountersAreTheSizesOfAPowerOfTwo()
    {
        var ranges = new DrawRanges();
        using GpuBuffer first = Device.CreateBuffer(64, BufferUsage.Index, MemoryKind.DeviceLocal, "A");
        using GpuBuffer second = Device.CreateBuffer(64, BufferUsage.Index, MemoryKind.DeviceLocal, "B");

        Assert.Equal(0u, ranges.Add(0, first));
        Assert.Equal(0u, ranges.Add(0, first));
        Assert.Equal(1u, ranges.Add(1, first));
        Assert.Equal(2u, ranges.Add(0, second));
        Assert.Equal(0u, ranges.Add(0, first));
        ranges.Layout();

        Assert.Equal(3, ranges.Count);
        Assert.Equal(5, ranges.Instances);
        Assert.Equal([0u, 3u, 4u], ranges.Ranges.ToArray().Select(r => r.FirstCommand).ToArray());
        Assert.Equal([3u, 1u, 1u], ranges.Ranges.ToArray().Select(r => r.Capacity).ToArray());
        Assert.Equal(5u, ranges.TotalCommands);
        Assert.Equal(64UL * DrawIndexedIndirectCommand.Size, ranges.CommandBytes(1));      // never fewer than 64 commands
        Assert.Equal(16UL * sizeof(uint), ranges.CounterBytes(1));

        for (int i = 0; i < 100; i++)
        {
            ranges.Add(5, first);
        }

        ranges.Layout();
        Assert.Equal(105u, ranges.TotalCommands);
        Assert.Equal(128UL * DrawIndexedIndirectCommand.Size, ranges.CommandBytes(1));

        ranges.Clear();
        Assert.Equal(0, ranges.Count);
        Assert.Equal(0u, ranges.TotalCommands);
    }
}
