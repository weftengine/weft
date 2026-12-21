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
/// The cull pass's shadow views (<c>cull.slang</c>): each of the sun's cascades tests the instances against its orthographic box, each shadow-casting local light against its sphere, and the shadow passes draw what
/// their view listed, indirectly. What a view lists is checked against the CPU functions it replaced (<see cref="ShadowMath.IntersectsOrtho"/> and <see cref="ShadowMath.IntersectsSphere"/>), fed with the view's own data.
/// </summary>
public class GpuShadowCullingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    private sealed class Source : IRenderSource
    {
        public List<Placement> Placements { get; } = [];

        public List<(LightData Light, bool CastsShadows)> Lights { get; } = [];

        public bool SunCastsShadows { get; set; }

        public Vector3 SunDirection { get; set; } = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f));

        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.AddRange(Placements);
            into.AmbientSky = new Vector3(0.1f);
            into.AmbientGround = new Vector3(0.1f);
            into.SunDirection = SunDirection;
            into.SunColor = new Vector3(3f);
            into.SunCastsShadows = SunCastsShadows;
            foreach ((LightData light, bool casts) in Lights)
            {
                // The lights are camera-relative, like everything the renderer draws.
                into.Lights.Add(SceneRenderer.ToGpu(light, -(Vector3)camera));
                into.LightCastsShadows.Add(casts);
            }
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
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Shadow cull target");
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

    private static RenderSettings Settings(bool shadows = true, bool cull = true) => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = 0f,
        Tonemapper = Tonemapper.PbrNeutral,
        Shadows = shadows,
        CullDraws = cull,
        ShadowMapSize = 512,
        LocalShadowAtlasSize = 1024,
        LocalShadowTileSize = 256,
    };

    private static ModelData BoxModel(MaterialData? material = null)
    {
        var scene = new TestScene();
        int index = scene.AddMaterial(material ?? new MaterialData { BaseColorFactor = Vector4.One });
        scene.AddBox(Vector3.Zero, Vector3.One, index);
        return scene.ToModel();
    }

    private static Placement At(GpuModel model, Vector3 position, Vector3 scale) => new(model, new Double3(position.X, position.Y, position.Z), Quaternion.Identity, scale);

    /// <summary>The sun's (a cascade of the light's space) and each point or spot light's as a source of shadows.</summary>
    private static LightData Spot(Vector3 position, float range) => new("spot", LightKind.Spot, Vector3.One, 400f, range, 0.2f, 0.6f, position, -Vector3.UnitY);

    private static LightData PointAt(Vector3 position, float range) => TestScene.Point(position, Vector3.One, 300f, range);

    /// <summary>Boxes (camera-relative centers and half sizes) of a random scene, as placements of a unit box model.</summary>
    private static (Vector3[] Centers, Vector3[] Halves) RandomBoxes(GpuModel model, Source source, int count, int seed, Vector3 camera)
    {
        var random = new Random(seed);
        var centers = new Vector3[count];
        var halves = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            var position = new Vector3((float)((random.NextDouble() - 0.5) * 80), (float)(random.NextDouble() * 25), (float)((random.NextDouble() - 0.5) * 80));
            var scale = new Vector3(0.3f + (float)random.NextDouble() * 2f, 0.3f + (float)random.NextDouble() * 2f, 0.3f + (float)random.NextDouble() * 2f);
            source.Placements.Add(At(model, position, scale));
            centers[i] = position - camera;
            halves[i] = scale * 0.5f;
        }

        return (centers, halves);
    }

    private static CascadeData CascadeOf(in GpuCullView view) => new(
        Matrix4x4.Identity,
        new Matrix4x4(
            view.Data0.X, view.Data1.X, view.Data2.X, 0f,
            view.Data0.Y, view.Data1.Y, view.Data2.Y, 0f,
            view.Data0.Z, view.Data1.Z, view.Data2.Z, 0f,
            0f, 0f, 0f, 1f),
        view.Data3.X, view.Data3.Y, view.Data3.Z, view.Data3.W,
        view.Data4.X, view.Data4.Y,
        0f, 0f);

    /// <summary>How many boxes a shadow view keeps on the CPU, with a hair of slack either way for a box that is exactly on a face: the fewest and the most.</summary>
    private static (int AtLeast, int AtMost) Reference(in GpuCullView view, Vector3[] centers, Vector3[] halves)
    {
        int atLeast = 0;
        int atMost = 0;
        CascadeData cascade = view.Kind == CullViewKind.Ortho ? CascadeOf(view) : default;
        var slack = new Vector3(1e-3f);
        for (int i = 0; i < centers.Length; i++)
        {
            Vector3 smaller = Vector3.Max(halves[i] - slack, Vector3.Zero);
            Vector3 bigger = halves[i] + slack;
            if (view.Kind == CullViewKind.Ortho)
            {
                atLeast += ShadowMath.IntersectsOrtho(centers[i], smaller, cascade) ? 1 : 0;
                atMost += ShadowMath.IntersectsOrtho(centers[i], bigger, cascade) ? 1 : 0;
            }
            else
            {
                var sphere = new Vector3(view.Data0.X, view.Data0.Y, view.Data0.Z);
                atLeast += ShadowMath.IntersectsSphere(centers[i], smaller, sphere, view.Data0.W) ? 1 : 0;
                atMost += ShadowMath.IntersectsSphere(centers[i], bigger, sphere, view.Data0.W) ? 1 : 0;
            }
        }

        return (atLeast, atMost);
    }

    private static Camera Looking(Double3 from, Double3 at)
    {
        var camera = new Camera { Position = from };
        camera.LookAt(at);
        return camera;
    }

    [Fact]
    public void EachCascadeKeepsWhatItsOrthographicBoxTouches()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source { SunCastsShadows = true };
        Camera camera = Looking(new Double3(1, 6, 25), new Double3(0, 2, -10));
        (Vector3[] centers, Vector3[] halves) = RandomBoxes(model, source, 500, 11, (Vector3)camera.Position);

        rig.Render(source, camera);
        (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();

        Assert.Equal([CullViewKind.Frustum, CullViewKind.Ortho, CullViewKind.Ortho, CullViewKind.Ortho, CullViewKind.Ortho], views.Select(v => v.Kind).ToArray());
        for (int cascade = 1; cascade <= ShadowMath.CascadeCount; cascade++)
        {
            (int atLeast, int atMost) = Reference(views[cascade], centers, halves);
            Assert.InRange(survivors[cascade], atLeast, atMost);
        }

        // Cascade 0 is the small volume around the near part of the view, the last the far one: the scene is in some and out of the others.
        Assert.True(survivors[1] > 0 && survivors[1] < 500, $"{survivors[1]} of 500 in cascade 0");
        Assert.True(survivors[1] < survivors[4], $"cascade 0 keeps {survivors[1]}, cascade 3 {survivors[4]}");
        Assert.Equal(survivors[1] + survivors[2] + survivors[3] + survivors[4], rig.Renderer.ReadExactStats()!.ShadowDraws);
    }

    [Fact]
    public void ABoxOutsideACascadesVolumeIsNotListedByIt()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source { SunCastsShadows = true, SunDirection = Vector3.UnitY };
        source.Placements.Add(At(model, new Vector3(0, 0, -3), Vector3.One));       // a few meters in front of the camera
        source.Placements.Add(At(model, new Vector3(0, 0, -120), Vector3.One));     // far away, in the last cascade
        Camera camera = Looking(new Double3(0, 1, 0), new Double3(0, 1, -10));

        rig.Render(source, camera);
        (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();

        // The cascades' volumes overlap (each is the sphere around its slice of the view), so the near box may be in more than one: what each cascade lists is what the CPU's test says of the two boxes.
        Assert.Equal(5, views.Length);
        Assert.Equal(2, survivors[0]);          // the camera sees both
        Vector3[] centers = [new(0, -1, -3), new(0, -1, -120)];
        Vector3[] halves = [new(0.5f), new(0.5f)];
        for (int cascade = 1; cascade <= ShadowMath.CascadeCount; cascade++)
        {
            (int atLeast, int atMost) = Reference(views[cascade], centers, halves);
            Assert.InRange(survivors[cascade], atLeast, atMost);
        }

        Assert.Equal(1, survivors[1]);          // cascade 0: the near box only, the far one is outside its volume
        Assert.True(survivors[4] >= 1);         // the last has the far box
        Assert.Equal(survivors[1] + survivors[2] + survivors[3] + survivors[4], rig.Renderer.ReadExactStats()!.ShadowDraws);
    }

    [Fact]
    public void ALocalLightListsWhatItsSphereTouchesAndItsTilesAllDrawIt()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source();
        Camera camera = Looking(new Double3(1, 6, 25), new Double3(0, 2, -10));
        (Vector3[] centers, Vector3[] halves) = RandomBoxes(model, source, 500, 12, (Vector3)camera.Position);
        LightData spot = Spot(new Vector3(-10, 12, 0), 14f);
        LightData point = PointAt(new Vector3(12, 6, -8), 20f);
        source.Lights.Add((spot, true));
        source.Lights.Add((point, true));
        source.Lights.Add((PointAt(new Vector3(0, 6, 0), 20f), false));      // casts no shadow: no view

        rig.Render(source, camera);
        (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        Assert.Equal([CullViewKind.Frustum, CullViewKind.Sphere, CullViewKind.Sphere], views.Select(v => v.Kind).ToArray());
        int expectedShadowDraws = 0;
        for (int view = 1; view < views.Length; view++)
        {
            (int atLeast, int atMost) = Reference(views[view], centers, halves);
            Assert.InRange(survivors[view], atLeast, atMost);
            Assert.True(survivors[view] > 5 && survivors[view] < 500, $"{survivors[view]} of 500 in light {view}");

            // A spot light has one tile, a point light six, and each draws the sphere's list.
            bool isSpot = MathF.Abs(views[view].Data0.W - SceneRenderer.ToGpu(spot).PositionRadius.W) < 1e-3f;
            expectedShadowDraws += survivors[view] * (isSpot ? 1 : ShadowMath.PointFaceCount);
        }

        Assert.Equal(expectedShadowDraws, stats.ShadowDraws);
    }

    [Fact]
    public void BlendedInstancesCastNoShadowAndMaskedOnesDo()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var opaque = new GpuModel(Device, pool, BoxModel());
        using var masked = new GpuModel(Device, pool, BoxModel(new MaterialData { BaseColorFactor = Vector4.One, AlphaMode = AlphaMode.Mask }));
        using var blended = new GpuModel(Device, pool, BoxModel(new MaterialData { BaseColorFactor = new Vector4(1f, 1f, 1f, 0.5f), AlphaMode = AlphaMode.Blend }));
        var source = new Source { SunCastsShadows = true };
        source.Placements.Add(At(opaque, new Vector3(-2, 0, 0), Vector3.One));
        source.Placements.Add(At(masked, new Vector3(0, 0, 0), Vector3.One));
        source.Placements.Add(At(blended, new Vector3(2, 0, 0), Vector3.One));
        Camera camera = Looking(new Double3(0, 2, 8), new Double3(0, 0, 0));

        rig.Render(source, camera);
        (_, int[] survivors) = rig.Renderer.ReadExactViewCounts();

        Assert.Equal(2, survivors[0]);
        Assert.Equal(2, survivors[1]);          // cascade 0 holds the three boxes, but the blended one is in no range
        Assert.All(survivors, count => Assert.True(count <= 2));
    }

    [Fact]
    public void TheSunAndEveryShadowCastingLightEachHaveTheirViews()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source { SunCastsShadows = true };
        source.Placements.Add(At(model, Vector3.Zero, Vector3.One));
        source.Lights.Add((PointAt(new Vector3(0, 3, 2), 10f), true));
        source.Lights.Add((Spot(new Vector3(0, 6, 0), 10f), true));
        source.Lights.Add((PointAt(new Vector3(0, 3, -2), 10f), false));

        rig.Render(source, Looking(new Double3(0, 3, 12), new Double3(0, 0, 0)));

        // The camera, four cascades, and a view for each of the two lights that cast (not one for each of their seven tiles).
        Assert.Equal(7, rig.Renderer.ReadExactViewCounts().Views.Length);
    }

    [Fact]
    public void ShadowsOffMakesOnlyTheCamerasView()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source { SunCastsShadows = true };
        source.Placements.Add(At(model, Vector3.Zero, Vector3.One));
        source.Lights.Add((PointAt(new Vector3(0, 3, 2), 10f), true));
        Camera camera = Looking(new Double3(0, 3, 12), new Double3(0, 0, 0));

        rig.Render(source, camera, Settings(shadows: false));
        Assert.Single(rig.Renderer.ReadExactViewCounts().Views);
        Assert.DoesNotContain(rig.Renderer.LastPlan!.Passes, p => !p.Culled && (p.Name.StartsWith("Shadow cascade", StringComparison.Ordinal) || p.Name == "Local shadows"));
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.ShadowDraws);

        // The sun alone: the camera and the four cascades. The lights alone: the camera and the light.
        source.Lights.Clear();
        rig.Render(source, camera);
        Assert.Equal(5, rig.Renderer.ReadExactViewCounts().Views.Length);
        Assert.DoesNotContain(rig.Renderer.LastPlan!.Passes, p => p.Name == "Local shadows");

        source.SunCastsShadows = false;
        source.Lights.Add((PointAt(new Vector3(0, 3, 2), 10f), true));
        rig.Render(source, camera);
        Assert.Equal(2, rig.Renderer.ReadExactViewCounts().Views.Length);
        Assert.DoesNotContain(rig.Renderer.LastPlan!.Passes, p => p.Name.StartsWith("Shadow cascade", StringComparison.Ordinal));
        Assert.Contains(rig.Renderer.LastPlan!.Passes, p => !p.Culled && p.Name == "Local shadows");
    }

    [Fact]
    public void TheCullPassComesBeforeTheShadowPasses()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source { SunCastsShadows = true };
        source.Placements.Add(At(model, Vector3.Zero, Vector3.One));
        source.Lights.Add((PointAt(new Vector3(0, 3, 2), 10f), true));

        rig.Render(source, Looking(new Double3(0, 3, 12), new Double3(0, 0, 0)));

        string[] names = rig.Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name).ToArray();
        int cull = Array.IndexOf(names, "Cull");
        Assert.True(cull >= 0);
        Assert.True(cull < Array.IndexOf(names, "Shadow cascade 0"));
        Assert.True(cull < Array.IndexOf(names, "Local shadows"));
        Assert.True(Array.IndexOf(names, "Local shadows") < Array.IndexOf(names, "Depth prepass"));
    }

    [Fact]
    public void WithoutCullingEveryViewKeepsEveryInstanceAndTheShadowsAreTheSame()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source { SunCastsShadows = true };
        Camera camera = Looking(new Double3(1, 6, 25), new Double3(0, 2, -10));
        RandomBoxes(model, source, 200, 13, (Vector3)camera.Position);
        source.Lights.Add((PointAt(new Vector3(12, 6, -8), 20f), true));

        byte[] culled = rig.Render(source, camera);
        Assert.True(rig.Renderer.ReadExactStats()!.ShadowDraws < 200 * 10);
        byte[] everything = rig.Render(source, camera, Settings(cull: false));
        (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();

        Assert.Equal(6, views.Length);
        Assert.All(survivors, count => Assert.Equal(200, count));
        Assert.Equal((4 + 6) * 200, rig.Renderer.ReadExactStats()!.ShadowDraws);
        Assert.Equal(culled, everything);
    }

    [Fact]
    public void WithoutIndirectCountTheShadowsAndTheirStatisticsAreTheSame()
    {
        if (!Device.SupportsDrawIndirectCount)
        {
            Assert.Skip("This device cannot take the draw count from a buffer: the fallback is the only path it has.");
        }

        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        var source = new Source { SunCastsShadows = true };
        Camera camera = Looking(new Double3(1, 6, 25), new Double3(0, 2, -10));
        RandomBoxes(model, source, 250, 14, (Vector3)camera.Position);
        source.Lights.Add((Spot(new Vector3(-10, 12, 0), 14f), true));
        source.Lights.Add((PointAt(new Vector3(12, 6, -8), 20f), true));

        byte[] withCount = rig.Render(source, camera);
        RenderStats countStats = rig.Renderer.ReadExactStats()!;
        (_, int[] countViews) = rig.Renderer.ReadExactViewCounts();
        rig.Renderer.UseDrawIndirectCount = false;
        byte[] withoutCount = rig.Render(source, camera);
        RenderStats plainStats = rig.Renderer.ReadExactStats()!;
        (_, int[] plainViews) = rig.Renderer.ReadExactViewCounts();

        Assert.Equal(withCount, withoutCount);
        Assert.Equal(countStats.ShadowDraws, plainStats.ShadowDraws);
        Assert.Equal(countViews, plainViews);
        Assert.True(countStats.ShadowDraws > 0);
    }

    [Fact]
    public void ModelsInSeveralBlocksOfIndicesCastShadowsFromEveryRange()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device, 36, 36);      // a box has 36 indices: one to a block
        var models = Enumerable.Range(0, 4).Select(_ => new GpuModel(Device, pool, BoxModel())).ToList();
        try
        {
            Assert.Equal(4, models.Select(m => m.IndexRange.Buffer).Distinct().Count());
            var source = new Source { SunCastsShadows = true, SunDirection = Vector3.UnitY };
            for (int i = 0; i < models.Count; i++)
            {
                source.Placements.Add(At(models[i], new Vector3((i - 1.5f) * 1.5f, 0, -3), Vector3.One));
            }

            rig.Render(source, Looking(new Double3(0, 1, 0), new Double3(0, 1, -10)));
            (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();

            Assert.Equal(4, rig.Renderer.DrawRangeLayout.Count);
            Assert.Equal(5, views.Length);
            Assert.Equal(4, survivors[0]);
            Assert.Equal(4, survivors[1]);          // all four, from four ranges of the same view
            Assert.Equal(4 + survivors[2] + survivors[3] + survivors[4], rig.Renderer.ReadExactStats()!.ShadowDraws);
        }
        finally
        {
            models.ForEach(m => m.Dispose());
        }
    }

    [Fact]
    public void ASkinnedInstanceIsInEveryViewWhereverItIs()
    {
        using var rig = new Rig(Device);
        using var pool = new GeometryPool(Device);
        ModelData skinned = SkinnedBox();
        using var model = new GpuModel(Device, pool, skinned);
        var source = new Source { SunCastsShadows = true };
        // Its box is the mesh at rest, far from the camera and from every light.
        source.Placements.Add(new Placement(model, new Double3(5000, 0, 0), Quaternion.Identity, Vector3.One, JointMatrices: new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.Identity }));
        source.Lights.Add((PointAt(new Vector3(0, 3, 2), 10f), true));
        Camera camera = Looking(new Double3(0, 3, 12), new Double3(0, 0, 0));

        rig.Render(source, camera);
        (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();

        Assert.Equal(6, views.Length);
        Assert.All(survivors, count => Assert.Equal(1, count));
    }

    [Fact]
    public void ALotOfInstancesLeaveFewerViewsForLocalLightsButNeverFewerThanTheCamerasAndTheCascades()
    {
        var ranges = new DrawRanges();
        using var pool = new GeometryPool(Device);
        using var model = new GpuModel(Device, pool, BoxModel());
        for (int i = 0; i < 1000; i++)
        {
            ranges.Add(0, model.IndexRange.Buffer);
        }

        ranges.Layout();
        int mandatory = 1 + ShadowMath.CascadeCount;
        Assert.Equal((int)(DrawRanges.MaxCommands / 1000) - mandatory, ranges.LocalViewBudget(mandatory));
        Assert.True(ranges.CommandBytes(ranges.LocalViewBudget(mandatory) + mandatory) <= DrawRanges.MaxCommands * 4UL * DrawIndexedIndirectCommand.Size);

        for (int i = 0; i < 4_000_000; i++)
        {
            ranges.Add(0, model.IndexRange.Buffer);
        }

        ranges.Layout();
        Assert.Equal(0, ranges.LocalViewBudget(mandatory));
    }

    private static ModelData SkinnedBox()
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
            Materials = [new MaterialData { Name = "White", BaseColorFactor = Vector4.One, Unlit = true }],
            Textures = [],
            Lights = [],
            Skins = [skin],
            Animations = [],
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
        };
    }
}
