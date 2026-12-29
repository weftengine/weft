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
/// Meshes drawn by clusters (Docs/engine/graphics/cluster-lod.md, <c>cull.slang</c>): the cull pass chooses each cluster by its error seen from the camera, as <see cref="ClusterLodMath"/> does; the image at a threshold
/// under any error is the mesh's as it is; a mesh farther away draws fewer triangles; occlusion culling hides clusters and gives back the ones it hid wrongly. What is drawn is read from the exact statistics.
/// </summary>
public class ClusterLodRenderingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;
    private const int Quads = 100;
    private const float Spacing = 0.08f;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;
    private static readonly MeshData s_grid = Grid();

    /// <summary>A rolling heightfield of <see cref="Quads"/> by <see cref="Quads"/> quads (8 m across) with its levels of detail, centred on the origin.</summary>
    private static MeshData Grid()
    {
        static float HeightAt(float x, float z) => 0.4f * MathF.Sin(x * 1.9f) * MathF.Cos(z * 1.4f);

        var vertices = new Vertex[(Quads + 1) * (Quads + 1)];
        float half = Quads * Spacing * 0.5f;
        for (int j = 0; j <= Quads; j++)
        {
            for (int i = 0; i <= Quads; i++)
            {
                float x = (i * Spacing) - half;
                float z = (j * Spacing) - half;
                const float d = 0.01f;
                Vector3 normal = Vector3.Normalize(new Vector3(HeightAt(x - d, z) - HeightAt(x + d, z), 2f * d, HeightAt(x, z - d) - HeightAt(x, z + d)));
                vertices[(j * (Quads + 1)) + i] = new Vertex { Position = new Vector3(x, HeightAt(x, z), z), Normal = normal, Tangent = new Vector4(1, 0, 0, 1) };
            }
        }

        var indices = new List<uint>();
        for (int j = 0; j < Quads; j++)
        {
            for (int i = 0; i < Quads; i++)
            {
                uint a = (uint)((j * (Quads + 1)) + i), b = a + 1, c = a + Quads + 1, e = c + 1;
                indices.AddRange([a, c, b, b, c, e]);
            }
        }

        (uint[] ordered, ClusterHierarchy? hierarchy) = ClusterLod.Build(vertices, [.. indices]);
        Assert.NotNull(hierarchy);
        return new MeshData("grid", vertices, ordered, 0, new Vector3(-half, -0.4f, -half), new Vector3(half, 0.4f, half)) { Clusters = hierarchy };
    }

    private static int Triangles => s_grid.Indices.Length / 3;

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _loop = device.CreateFrameLoop();
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Cluster target");
        }

        public SceneRenderer Renderer { get; }

        public byte[] Render(IRenderSource source, Camera camera, RenderSettings settings)
        {
            Frame frame = _loop.BeginFrame()!;
            Renderer.RenderSource(frame, source, camera, RenderTarget.Offscreen(_target), settings, null);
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

    private static RenderSettings Settings(float errorPixels, bool cull = false, bool occlusion = false, DebugView debug = DebugView.None)
    {
        RenderSettings settings = Legacy.Settings();
        settings.Taa = false;
        settings.Shadows = false;
        settings.CullDraws = cull;
        settings.OcclusionCulling = occlusion;
        settings.ClusterErrorPixels = errorPixels;
        settings.Debug = debug;
        return settings;
    }

    private static RenderScene GridScene(SceneRenderer renderer, Action<TestScene>? more = null)
    {
        var scene = new TestScene();
        int gray = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.6f, 0.6f, 0.6f, 1f), RoughnessFactor = 0.8f });
        Assert.Equal(0, gray);
        scene.AddMesh(s_grid, Matrix4x4.Identity);
        scene.AddLight(TestScene.Sun(Vector3.Normalize(new Vector3(0.3f, -1f, 0.2f)), Vector3.One, 3f));
        more?.Invoke(scene);
        return renderer.CreateScene(scene.ToModel());
    }

    /// <summary>A camera <paramref name="distance"/> metres from the grid's centre, above it and looking down at it.</summary>
    private static Camera Looking(double distance)
    {
        var camera = new Camera { Position = new Double3(0, distance * 0.6, distance * 0.8) };
        camera.LookAt(new Double3(0, 0, 0));
        return camera;
    }

    /// <summary>The triangles the camera's choice takes, by <see cref="ClusterLodMath"/>: what the GPU must draw with culling off.</summary>
    private static long ExpectedTriangles(Camera camera, float errorPixels)
    {
        Matrix4x4 world = Matrix4x4.CreateTranslation((Vector3)(Double3.Zero - camera.Position));
        Vector4 lod = ClusterLodMath.Parameters(camera.Projection(Width / (float)Height), Height, camera.Near, errorPixels);
        long triangles = 0;
        foreach (ClusterData c in s_grid.Clusters!.Clusters)
        {
            var cluster = new GpuLodCluster { Bounds = c.Bounds, ParentBounds = c.ParentBounds, FirstIndex = c.FirstIndex, IndexCountLevel = GpuLodCluster.Pack(c.IndexCount, c.Level), Error = c.Error, ParentError = c.ParentError };
            if (ClusterLodMath.IsDrawn(cluster, world, lod))
            {
                triangles += c.IndexCount / 3;
            }
        }

        return triangles;
    }

    private static int Differing(byte[] a, byte[] b, int tolerance)
    {
        int differing = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > tolerance || Math.Abs(a[i + 1] - b[i + 1]) > tolerance || Math.Abs(a[i + 2] - b[i + 2]) > tolerance)
            {
                differing++;
            }
        }

        return differing;
    }

    [Fact]
    public void UnderEveryErrorTheClustersDrawTheMeshAsItIs()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = GridScene(rig.Renderer);
        Camera camera = Looking(9);

        byte[] whole = rig.Render(scene, camera, Settings(errorPixels: 0f));
        RenderStats wholeStats = rig.Renderer.ReadExactStats()!;
        byte[] clustered = rig.Render(scene, camera, Settings(errorPixels: 1e-6f));
        RenderStats clusteredStats = rig.Renderer.ReadExactStats()!;

        Assert.Equal(0, wholeStats.LodClusters);
        Assert.Equal(2, wholeStats.Draws); // the instance: depth prepass and forward pass
        Assert.Equal(Triangles, clusteredStats.LodTriangles); // level 0: every triangle once
        Assert.Equal(s_grid.Clusters!.Clusters.Count(c => c.Level == 0), clusteredStats.LodClusters);
        Assert.Equal(2 * clusteredStats.LodClusters, clusteredStats.Draws);
        Assert.Equal(0, Differing(whole, clustered, tolerance: 1)); // the same triangles, drawn in other draws
    }

    [Fact]
    public void FartherAwayTheMeshDrawsFewerTrianglesAsTheMathChooses()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = GridScene(rig.Renderer);

        // Farther away the mesh never draws more triangles (two distances may choose the same cut: the grid's normals roll, so its coarse levels' errors are large), and from the farthest far fewer.
        long nearest = 0;
        long previous = long.MaxValue;
        foreach (double distance in new[] { 4.0, 12.0, 40.0, 150.0, 400.0 })
        {
            Camera camera = Looking(distance);
            rig.Render(scene, camera, Settings(errorPixels: 1f));
            RenderStats stats = rig.Renderer.ReadExactStats()!;
            long expected = ExpectedTriangles(camera, 1f);

            Assert.InRange(stats.LodTriangles, expected - (expected / 100) - 128, expected + (expected / 100) + 128); // the GPU's arithmetic may round a cluster at the threshold the other way
            Assert.True(stats.LodTriangles <= previous, $"at {distance} m the mesh draws {stats.LodTriangles} triangles, nearer {previous}");
            nearest = previous == long.MaxValue ? stats.LodTriangles : nearest;
            previous = stats.LodTriangles;
        }

        Assert.True(previous * 4 < nearest, $"400 m away the mesh draws {previous} triangles, 4 m away {nearest}");

        Assert.True(previous * 16 < Triangles, $"400 m away the mesh still draws {previous} of its {Triangles} triangles");
    }

    [Fact]
    public void TheCutHasNoCracks()
    {
        // Seen from straight above against a red ground, a crack between two levels would show the red: no pixel of the grid's square may be red at any distance.
        using var rig = new Rig(Device);
        using RenderScene scene = GridScene(rig.Renderer, s =>
        {
            int red = s.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(1, 0, 0, 1), Unlit = true });
            s.AddMesh(ProceduralMeshes.Plane("ground", 40f, 40f, red), Matrix4x4.CreateTranslation(0, -2f, 0));
        });

        foreach (double height in new[] { 6.0, 20.0, 60.0 })
        {
            var camera = new Camera { Position = new Double3(0, height, 0.001) };
            camera.LookAt(Double3.Zero);
            byte[] pixels = rig.Render(scene, camera, Settings(errorPixels: 4f)); // coarse levels, where a crack would be widest

            // The grid's square on the screen, a little inside its edges (it is 8 m across, its top 0.4 m nearer at most).
            float pixelsPerMetre = MathF.Abs(camera.Projection(Width / (float)Height).M22) * Height * 0.5f / (float)(height - 0.4);
            float halfSquare = 0.8f * (Quads * Spacing * 0.5f) * pixelsPerMetre;
            int red = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int x = (i / 4) % (int)Width;
                int y = (i / 4) / (int)Width;
                bool insideGrid = Math.Abs(x + 0.5 - (Width / 2.0)) < halfSquare && Math.Abs(y + 0.5 - (Height / 2.0)) < halfSquare;
                if (insideGrid && pixels[i] > 200 && pixels[i + 1] < 60 && pixels[i + 2] < 60)
                {
                    red++;
                }
            }

            Assert.True(rig.Renderer.ReadExactStats()!.LodTriangles < Triangles, $"at {height} m the grid is drawn whole: nothing was tested");
            Assert.Equal(0, red);
        }
    }

    [Fact]
    public void ClustersBehindAWallAreHiddenAndThePictureIsTheSame()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        static void Wall(TestScene s)
        {
            int wall = s.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.3f, 0.3f, 0.3f, 1f), Unlit = true });
            s.AddWall(new Vector3(0, 0, 6), 20f, 20f, wall);
        }

        using RenderScene scene = GridScene(rig.Renderer, Wall);
        using RenderScene referenceScene = GridScene(reference.Renderer, Wall);
        Camera camera = Looking(10); // and a fine threshold: small clusters, whose spheres stay behind the wall
        byte[] expected = reference.Render(referenceScene, camera, Settings(errorPixels: 0.05f, cull: true, occlusion: false));

        rig.Render(scene, camera, Settings(errorPixels: 0.05f, cull: true, occlusion: true)); // the first frame has no pyramid: every cluster is drawn, and the pyramid made
        int unhidden = rig.Renderer.ReadExactStats()!.LodClusters;
        byte[] second = rig.Render(scene, camera, Settings(errorPixels: 0.05f, cull: true, occlusion: true));
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        // Behind the wall: a cluster is tested by the cube around its sphere, and a coarse level's sphere (its group's) may reach past the wall, which keeps it; the others are hidden.
        Assert.True(stats.LodClusters * 4 < unhidden, $"{stats.LodClusters} of {unhidden} clusters drawn behind the wall");
        Assert.Equal(expected, second);
    }

    [Fact]
    public void ClustersTheOldDepthHidWronglyAreGivenBack()
    {
        // The wall stands in front of the grid for one frame and is gone in the next: the old pyramid hides the clusters, this frame's depth does not, and the second phase draws them.
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        using RenderScene walled = GridScene(rig.Renderer, s => s.AddWall(new Vector3(0, 0, 6), 20f, 20f, s.AddMaterial(new MaterialData { Unlit = true })));
        using RenderScene open = GridScene(rig.Renderer);
        using RenderScene referenceScene = GridScene(reference.Renderer);
        Camera camera = Looking(10);
        byte[] expected = reference.Render(referenceScene, camera, Settings(errorPixels: 1f, cull: true, occlusion: false));
        int all = reference.Renderer.ReadExactStats()!.LodClusters;

        rig.Render(walled, camera, Settings(errorPixels: 1f, cull: true, occlusion: true));
        rig.Render(walled, camera, Settings(errorPixels: 1f, cull: true, occlusion: true));
        byte[] after = rig.Render(open, camera, Settings(errorPixels: 1f, cull: true, occlusion: true));

        Assert.Equal(all, rig.Renderer.ReadExactStats()!.LodClusters);
        Assert.Equal(expected, after);
    }

    /// <summary>The grid alone under a sun that casts shadows.</summary>
    private sealed class SunlitSource(GpuModel model) : IRenderSource
    {
        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.Add(new Placement(model, Double3.Zero, Quaternion.Identity, Vector3.One));
            into.AmbientSky = new Vector3(0.1f);
            into.AmbientGround = new Vector3(0.1f);
            into.SunDirection = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f));
            into.SunColor = new Vector3(3f);
            into.SunCastsShadows = true;
        }
    }

    [Fact]
    public void EveryShadowViewDrawsTheCamerasClusters()
    {
        using var rig = new Rig(Device);
        var scene = new TestScene();
        scene.AddMaterial(new MaterialData());
        scene.AddMesh(s_grid, Matrix4x4.Identity);
        using GpuModel model = rig.Renderer.CreateModel(scene.ToModel());
        RenderSettings settings = Settings(errorPixels: 1f, cull: false); // every view lists all it is given: what the camera chose
        settings.Shadows = true;

        rig.Render(new SunlitSource(model), Looking(9), settings);
        (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();
        RenderStats stats = rig.Renderer.ReadExactStats()!;

        Assert.Equal(1 + ShadowMath.CascadeCount, views.Length);
        Assert.True(stats.LodClusters > 0 && stats.LodTriangles < Triangles);
        Assert.All(survivors, count => Assert.Equal(stats.LodClusters, count)); // the cascades draw the camera's levels, not their own
        Assert.Equal(ShadowMath.CascadeCount * stats.LodClusters, stats.ShadowDraws);
    }

    /// <summary>What the CPU leaves out must be nothing the GPU would have drawn, or the picture has holes; and it must leave out most, or every mesh of the world costs as if it were in front of the camera.</summary>
    [Fact]
    public void TheLevelsThatAreListedHoldEveryClusterThatIsDrawnAndNotManyMore()
    {
        ClusterHierarchy hierarchy = s_grid.Clusters!;
        LodClusters clusters = LodClusters.Of(hierarchy, 0, (s_grid.BoundsMin + s_grid.BoundsMax) * 0.5f);
        Assert.Equal(hierarchy.Clusters.Length, clusters.Levels.Sum(l => (int)l.Count));
        var random = new Random(7);
        for (int i = 0; i < 3000; i++)
        {
            var scale = new Vector3(0.2f + (random.NextSingle() * 3f), 0.2f + (random.NextSingle() * 3f), 0.2f + (random.NextSingle() * 3f));
            Vector3 direction = Vector3.Normalize(new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));
            float distance = MathF.Pow(10f, (random.NextSingle() * 5f) - 1f); // 0.1 m to 10 km
            Matrix4x4 world = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromYawPitchRoll(random.NextSingle() * 6f, random.NextSingle() * 6f, 0f) * Matrix4x4.CreateTranslation(direction * distance);
            Vector4 lod = new(500f + (random.NextSingle() * 2000f), 0.1f, 0f, MathF.Pow(10f, (random.NextSingle() * 3f) - 1.5f));
            float axis = ClusterLodMath.Scale(world);
            float center = Vector3.Transform(clusters.Center, world).Length();
            foreach (LodLevel level in clusters.Levels)
            {
                int drawn = 0;
                for (uint c = level.First; c < level.First + level.Count; c++)
                {
                    ClusterData data = hierarchy.Clusters[c];
                    drawn += ClusterLodMath.IsDrawn(new GpuLodCluster { Bounds = data.Bounds, ParentBounds = data.ParentBounds, Error = data.Error, ParentError = data.ParentError }, world, lod) ? 1 : 0;
                }

                Assert.True(drawn <= ClusterLodMath.MostDrawn(level, center, axis, lod), $"level at {level.First}: {drawn} drawn at {distance} m");
            }
        }

        // At 200 m a grid of 8 m is some ten pixels wide.
        var far = Matrix4x4.CreateTranslation(0f, 0f, -200f);
        Vector4 usual = ClusterLodMath.Parameters(new Camera().Projection(Width / (float)Height), Height, 0.1f, 1f);
        long most = clusters.Levels.Sum(l => ClusterLodMath.MostDrawn(l, 200f, ClusterLodMath.Scale(far), usual));
        Assert.True(most * 20 < clusters.Level0, $"{most} of {clusters.Level0}");
    }

    /// <summary>A crowd of detailed meshes, most of them far away, and a lamp by the camera.</summary>
    private sealed class CrowdSource(GpuModel model, int count) : IRenderSource
    {
        public void Gather(SceneGather into, Double3 camera)
        {
            for (int i = 0; i < count; i++)
            {
                into.Placements.Add(new Placement(model, i == 0 ? Double3.Zero : new Double3((i % 60) * 9 - 270, 0, -300 - ((i / 60) * 9)), Quaternion.Identity, Vector3.One));
            }

            into.AmbientSky = new Vector3(0.1f);
            into.Lights.Add(new GpuLight { PositionRadius = new Vector4((Vector3)(new Double3(0, 3, 0) - camera), 12f), ColorType = new Vector4(20f, 20f, 20f, 0f) });
            into.LightCastsShadows.Add(true);
        }
    }

    [Fact]
    public void ACrowdOfDetailedMeshesFarAwayLeavesRoomForTheShadowsOfALamp()
    {
        const int Count = 5000; // more than DrawRanges.MaxCommands holds a view of with all the clusters of each
        using var rig = new Rig(Device);
        var scene = new TestScene();
        scene.AddMaterial(new MaterialData());
        scene.AddMesh(s_grid, Matrix4x4.Identity);
        using GpuModel model = rig.Renderer.CreateModel(scene.ToModel());
        RenderSettings settings = Settings(errorPixels: 1f, cull: true, occlusion: true);
        settings.Shadows = true;

        rig.Render(new CrowdSource(model, Count), Looking(9), settings);
        (GpuCullView[] views, int[] survivors) = rig.Renderer.ReadExactViewCounts();

        Assert.True((long)Count * s_grid.Clusters!.Clusters.Count(c => c.Level == 0) * 3 > DrawRanges.MaxCommands);
        GpuCullView lamp = views[^1];
        Assert.Equal(CullViewKind.Sphere, lamp.Kind);
        Assert.True(survivors[^1] > 0);
    }

    [Fact]
    public void TheDebugViewGivesEachClusterAColour()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = GridScene(rig.Renderer);
        Camera camera = Looking(9);

        static int Colours(byte[] pixels)
        {
            var colours = new HashSet<int>();
            for (int i = 0; i < pixels.Length; i += 4)
            {
                // The colour's hue without the shading: its channels' order, which the shading leaves alone.
                colours.Add((pixels[i] / 64 * 16) + (pixels[i + 1] / 64 * 4) + (pixels[i + 2] / 64));
            }

            return colours.Count;
        }

        int whole = Colours(rig.Render(scene, camera, Settings(errorPixels: 0f, debug: DebugView.Clusters)));
        int clustered = Colours(rig.Render(scene, camera, Settings(errorPixels: 1f, debug: DebugView.Clusters)));

        Assert.True(clustered > whole + 8, $"{clustered} colours by cluster, {whole} for the mesh whole");
    }

    [Fact]
    public void TheDebugViewKeepsEachClustersColourFromFrameToFrame()
    {
        // The cull pass gives the clusters' commands their places by atomic additions, in whatever order its threads come: the colours must not follow the places, or the view flickers.
        using var rig = new Rig(Device);
        using RenderScene scene = GridScene(rig.Renderer, s =>
        {
            // More grids beside the first (8 m across each), so that many workgroups list clusters at once.
            for (int x = -2; x <= 2; x++)
            {
                for (int z = -2; z <= 0; z++)
                {
                    if (x != 0 || z != 0)
                    {
                        s.AddMesh(s_grid, Matrix4x4.CreateTranslation(x * 8.5f, 0f, z * 8.5f));
                    }
                }
            }
        });
        Camera camera = Looking(30);
        RenderSettings settings = Settings(errorPixels: 1f, cull: true, debug: DebugView.Clusters);

        byte[] first = rig.Render(scene, camera, settings);
        for (int frame = 1; frame < 8; frame++)
        {
            byte[] next = rig.Render(scene, camera, settings);
            int differing = 0;
            for (int i = 0; i < first.Length; i += 4)
            {
                if (first[i] != next[i] || first[i + 1] != next[i + 1] || first[i + 2] != next[i + 2])
                {
                    differing++;
                }
            }

            Assert.True(differing == 0, $"frame {frame}: {differing} pixels changed colour");
        }
    }

    [Fact]
    public void TheViewOfTheLevelsColoursTheMeshWhiteNearAndOtherwiseFar()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = GridScene(rig.Renderer);

        // White is level 0; the view shades it, but leaves it grey.
        static (int White, int Coloured) Count(byte[] pixels)
        {
            int white = 0;
            int coloured = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int most = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
                int least = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
                if (most - least > 25)
                {
                    coloured++;
                }
                else if (most > 60)
                {
                    white++;
                }
            }

            return (white, coloured);
        }

        (int white, int coloured) = Count(rig.Render(scene, Looking(9), Settings(errorPixels: 1e-6f, debug: DebugView.LodLevels)));
        Assert.True(white > 1000 && coloured == 0, $"as it is: {white} white, {coloured} coloured");
        (white, coloured) = Count(rig.Render(scene, Looking(40), Settings(errorPixels: 8f, debug: DebugView.LodLevels)));
        Assert.True(white == 0 && coloured > 50, $"coarse: {white} white, {coloured} coloured");
    }

    [Fact]
    public void FrozenTheLevelsOfDetailAreThoseOfThePlace()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = GridScene(rig.Renderer);
        RenderSettings settings = Settings(errorPixels: 1f);
        _ = rig.Render(scene, Looking(150), settings);
        long far = rig.Renderer.ReadExactStats()!.LodTriangles;

        settings.DebugOptions.FreezeCulling = true;
        _ = rig.Render(scene, Looking(9), settings);
        long near = rig.Renderer.ReadExactStats()!.LodTriangles;
        _ = rig.Render(scene, Looking(150), settings);
        Assert.Equal(near, rig.Renderer.ReadExactStats()!.LodTriangles);
        Assert.True(near > 2 * far, $"{near} triangles near, {far} far");

        settings.DebugOptions.FreezeCulling = false;
        _ = rig.Render(scene, Looking(150), settings);
        Assert.Equal(far, rig.Renderer.ReadExactStats()!.LodTriangles);
    }
}
