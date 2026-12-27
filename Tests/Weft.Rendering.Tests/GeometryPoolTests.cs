using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Reflection;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>What turns the normals of a mesh of a model (<see cref="GpuModel.NormalMatrix"/>). No GPU.</summary>
public class NormalMatrixTests
{
    [Fact]
    public void ANodeFlattenedOnAnAxisHasNormalsThatFaceOffItsPlane()
    {
        // Flattened along its own y, then turned so that the plane faces x.
        Matrix4x4 turn = Matrix4x4.CreateRotationZ(-MathF.PI / 2);
        Matrix4x4 normal = GpuModel.NormalMatrix(Matrix4x4.CreateScale(2, 0, 3) * turn);

        foreach (Vector3 up in new[] { Vector3.UnitY, Vector3.Normalize(new Vector3(1, 1, 1)) })
        {
            Vector3 turned = Vector3.Normalize(Vector3.TransformNormal(up, normal));
            Assert.True(Vector3.Distance(Vector3.UnitX, turned) < 0.01f, $"{up} became {turned}");
        }

        // One that lies in the plane still is a direction.
        Vector3 side = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, normal));
        Assert.True(Vector3.Distance(Vector3.UnitZ, side) < 0.01f, $"{side}");
    }

    [Fact]
    public void ANodeWithAnInverseHasTheTransposeOfIt()
    {
        Matrix4x4 world = Matrix4x4.CreateScale(1, 2, -3) * Matrix4x4.CreateFromYawPitchRoll(0.3f, 0.5f, 0.7f);
        Matrix4x4.Invert(world, out Matrix4x4 inverse);

        Assert.Equal(Matrix4x4.Transpose(inverse), GpuModel.NormalMatrix(world));
    }
}

/// <summary>The suballocator under the geometry pool: ranges of units, first fit, merging when freed. No GPU.</summary>
public class RangeAllocatorTests
{
    [Fact]
    public void RangesAreGivenFromTheStartInOrderAndDoNotOverlap()
    {
        var allocator = new RangeAllocator(100);

        Assert.True(allocator.TryAllocate(30, out uint a));
        Assert.True(allocator.TryAllocate(20, out uint b));
        Assert.True(allocator.TryAllocate(50, out uint c));

        Assert.Equal(0u, a);
        Assert.Equal(30u, b);
        Assert.Equal(50u, c);
        Assert.Equal(0u, allocator.FreeCount);
    }

    [Fact]
    public void ARangeThatDoesNotFitIsRefusedAndNothingChanges()
    {
        var allocator = new RangeAllocator(10);
        Assert.True(allocator.TryAllocate(8, out _));

        Assert.False(allocator.TryAllocate(3, out _));
        Assert.False(allocator.TryAllocate(0, out _));
        Assert.Equal(2u, allocator.FreeCount);
        Assert.True(allocator.TryAllocate(2, out uint last));
        Assert.Equal(8u, last);
        Assert.False(allocator.TryAllocate(1, out _));      // exhausted
    }

    [Fact]
    public void FreedRangesAreReusedFirstFit()
    {
        var allocator = new RangeAllocator(100);
        allocator.TryAllocate(10, out uint a);
        allocator.TryAllocate(10, out uint b);
        allocator.TryAllocate(10, out uint c);
        allocator.Free(a, 10);
        allocator.Free(c, 10);

        Assert.True(allocator.TryAllocate(5, out uint first));      // the hole at the start, not the bigger run at the end
        Assert.Equal(a, first);
        Assert.True(allocator.TryAllocate(10, out uint second));    // too big for the 5 left of the first hole: the one where c was merged with the free tail
        Assert.Equal(c, second);
        Assert.Equal(10u, b);
    }

    [Fact]
    public void NeighboursMergeWhenFreedInAnyOrder()
    {
        foreach (int[] order in new[] { new[] { 0, 1, 2 }, new[] { 2, 1, 0 }, new[] { 1, 0, 2 }, new[] { 0, 2, 1 } })
        {
            var allocator = new RangeAllocator(30);
            uint[] firsts = new uint[3];
            for (int i = 0; i < 3; i++)
            {
                Assert.True(allocator.TryAllocate(10, out firsts[i]));
            }

            foreach (int i in order)
            {
                allocator.Free(firsts[i], 10);
            }

            Assert.Equal(1, allocator.FreeRuns);
            Assert.Equal(30u, allocator.LargestFree);
            Assert.True(allocator.TryAllocate(30, out uint all));      // one range of everything again: nothing was left split
            Assert.Equal(0u, all);
        }
    }

    [Fact]
    public void FreeingARangeTwiceOrOutsideTheAllocatorIsRefused()
    {
        var allocator = new RangeAllocator(20);
        allocator.TryAllocate(10, out uint a);
        allocator.TryAllocate(10, out _);
        allocator.Free(a, 10);

        Assert.Throws<ArgumentException>(() => allocator.Free(a, 10));
        Assert.Throws<ArgumentException>(() => allocator.Free(5, 10));
        Assert.Throws<ArgumentException>(() => allocator.Free(15, 10));
        Assert.Throws<ArgumentException>(() => allocator.Free(0, 0));
    }

    [Fact]
    public void ARandomRunOfAllocationsAndFreesKeepsEveryLiveRangeApartAndEndsWhole()
    {
        var random = new Random(5);
        var allocator = new RangeAllocator(4096);
        var live = new System.Collections.Generic.List<(uint First, uint Count)>();
        for (int step = 0; step < 4000; step++)
        {
            if (live.Count > 0 && (random.Next(3) == 0 || allocator.LargestFree < 64))
            {
                int pick = random.Next(live.Count);
                allocator.Free(live[pick].First, live[pick].Count);
                live.RemoveAt(pick);
            }
            else
            {
                uint count = (uint)random.Next(1, 64);
                if (allocator.TryAllocate(count, out uint first))
                {
                    foreach ((uint otherFirst, uint otherCount) in live)
                    {
                        Assert.True(first + count <= otherFirst || otherFirst + otherCount <= first, "two live ranges overlap");
                    }

                    live.Add((first, count));
                }
            }
        }

        foreach ((uint first, uint count) in live)
        {
            allocator.Free(first, count);
        }

        Assert.Equal(1, allocator.FreeRuns);
        Assert.Equal(4096u, allocator.FreeCount);
    }
}

/// <summary>The geometry pool on a device: blocks that grow by chaining, and models whose indices live in it.</summary>
public class GeometryPoolTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Width = 64;
    private const int Height = 64;

    [Fact]
    public void ARangeIsInTheFirstBlockWithRoomAndABlockIsMadeOnlyWhenNoneHasIt()
    {
        using var pool = new GeometryPool(Device, firstBlockIndices: 100, maxBlockIndices: 400);

        IndexRange a = pool.Allocate(60);
        IndexRange b = pool.Allocate(30);
        Assert.Equal(1, pool.BlockCount);
        Assert.Same(a.Buffer, b.Buffer);
        Assert.Equal(60u, b.First);

        IndexRange c = pool.Allocate(50);      // only 10 are left in the first block
        Assert.Equal(2, pool.BlockCount);
        Assert.NotSame(a.Buffer, c.Buffer);
        Assert.Equal(0u, c.First);

        IndexRange big = pool.Allocate(1000);  // more than a block of the growth policy: a block of exactly its size
        Assert.Equal(3, pool.BlockCount);
        Assert.Equal(1000UL * sizeof(uint), big.Buffer.Size);

        Assert.Equal(1140UL, pool.UsedIndices);
        pool.Free(a);
        Assert.Equal(1080UL, pool.UsedIndices);
        IndexRange again = pool.Allocate(40);  // the room a gave back, in the first block, not a new one
        Assert.Same(a.Buffer, again.Buffer);
        Assert.Equal(0u, again.First);
        Assert.Equal(3, pool.BlockCount);
    }

    [Fact]
    public void BlocksDoubleUpToTheCap()
    {
        using var pool = new GeometryPool(Device, firstBlockIndices: 64, maxBlockIndices: 256);

        IndexRange first = pool.Allocate(64);
        IndexRange second = pool.Allocate(64);
        IndexRange third = pool.Allocate(256);
        IndexRange fourth = pool.Allocate(256);

        Assert.Equal(64UL * sizeof(uint), first.Buffer.Size);
        Assert.Equal(128UL * sizeof(uint), second.Buffer.Size);
        Assert.Equal(256UL * sizeof(uint), third.Buffer.Size);
        Assert.Equal(256UL * sizeof(uint), fourth.Buffer.Size);
        Assert.Equal(4, pool.BlockCount);
    }

    [Fact]
    public void FreeingToAPoolThatIsGoneDoesNothing()
    {
        var pool = new GeometryPool(Device, 64, 64);
        IndexRange range = pool.Allocate(10);
        pool.Dispose();

        pool.Free(range);      // a model disposed after its renderer
        Assert.Throws<ObjectDisposedException>(() => pool.Allocate(1));
    }

    [Fact]
    public void ARendererPoolIsSharedByTheRenderersOfADeviceAndGoesWithTheLast()
    {
        var first = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        var second = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        Assert.Same(first.Geometry, second.Geometry);

        GeometryPool pool = first.Geometry;
        first.Dispose();
        pool.Allocate(1);      // still alive for the second
        second.Dispose();
        Assert.Throws<ObjectDisposedException>(() => pool.Allocate(1));
    }

    /// <summary>A model or a material whose data is wrong halfway throws, and what it had put on the GPU by then goes with it: a library marks it failed and carries on, and it may be read again at every save of its file.</summary>
    [Fact]
    public void AModelOrAMaterialThatCannotBeMadeLeavesNothingOnTheGpu()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        TextureData streamed = Texture("streamed", 512);
        TextureData whole = Texture("whole", 4);
        ModelData good = Quad("good", Vector3.Zero, Vector4.One);
        using (renderer.CreateModel(good))
        {
            // The pool has its first block and the renderer what it makes on first use.
        }

        int images = Device.Bindless.SampledImageCount;
        ulong indices = renderer.Geometry.UsedIndices;
        int streams = renderer.Textures.Count;

        void Unchanged()
        {
            Assert.Equal(images, Device.Bindless.SampledImageCount);
            Assert.Equal(indices, renderer.Geometry.UsedIndices);
            Assert.Equal(streams, renderer.Textures.Count);
        }

        // A mesh instance with a material that does not exist: found after the indices have their range.
        ModelData badInstance = With(good, [streamed, whole], good.Materials, 7);
        Assert.ThrowsAny<Exception>(() => renderer.CreateModel(badInstance));
        Unchanged();

        // A material with a texture that does not exist: found after the textures.
        var badMaterial = new MaterialData { Name = "bad", BaseColorTexture = new TextureRef(9, 0, Vector2.Zero, Vector2.One, 0) };
        Assert.ThrowsAny<Exception>(() => renderer.CreateModel(With(good, [streamed, whole], [badMaterial], 0)));
        Unchanged();
        Assert.ThrowsAny<Exception>(() => renderer.CreateMaterial(badMaterial, [streamed, whole]));
        Unchanged();

        // A texture that cannot be put there, after two that could.
        Assert.ThrowsAny<Exception>(() => renderer.CreateMaterial(new MaterialData { Name = "null" }, [streamed, whole, null!]));
        Unchanged();
    }

    /// <summary>The heap has <see cref="BindlessHeap.MaxSamplers"/> samplers: textures that are sampled alike share one, whichever model or material they are of.</summary>
    [Fact]
    public void MoreTexturedModelsAndMaterialsThanThereAreSamplersFit()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        ModelData quad = Quad("quad", Vector3.Zero, Vector4.One);
        ModelData textured = With(quad, [Texture("small", 4)], quad.Materials, 0);
        var made = new System.Collections.Generic.List<IDisposable>();
        try
        {
            for (int i = 0; i < BindlessHeap.MaxSamplers; i++)
            {
                made.Add(renderer.CreateModel(textured));
                made.Add(renderer.CreateMaterial(new MaterialData { Name = "m" }, textured.Textures));
            }
        }
        finally
        {
            made.ForEach(m => m.Dispose());
        }
    }

    private static TextureData Texture(string name, int size)
    {
        var mips = new System.Collections.Generic.List<byte[]>();
        for (int s = size; s > 0; s /= 2)
        {
            mips.Add(new byte[s * s * 4]);
        }

        return new TextureData(name, PixelFormat.R8G8B8A8Unorm, size, size, mips, srgb: false, SamplerData.Default);
    }

    private static ModelData With(ModelData model, TextureData[] textures, System.Collections.Generic.IReadOnlyList<MaterialData> materials, int material)
    {
        MeshData mesh = model.Meshes[0];
        return new ModelData
        {
            Name = model.Name,
            Meshes = [new MeshData(mesh.Name, mesh.Vertices, mesh.Indices, material, mesh.BoundsMin, mesh.BoundsMax)],
            Instances = model.Instances,
            Materials = materials,
            Textures = textures,
            Lights = [],
            BoundsMin = model.BoundsMin,
            BoundsMax = model.BoundsMax,
        };
    }

    private static ModelData Quad(string name, Vector3 center, Vector4 color)
    {
        Vector3 min = center - new Vector3(0.5f, 0.5f, 0f);
        Vector3 max = center + new Vector3(0.5f, 0.5f, 0f);
        var vertices = new Vertex[]
        {
            new() { Position = new(min.X, min.Y, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(max.X, min.Y, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(max.X, max.Y, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(min.X, max.Y, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        };
        return new ModelData
        {
            Name = name,
            Meshes = [new MeshData(name, vertices, [0, 1, 2, 0, 2, 3], 0, min, max)],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [new MaterialData { Name = name, BaseColorFactor = color, Unlit = true }],
            Textures = [],
            Lights = [],
            BoundsMin = min,
            BoundsMax = max,
        };
    }

    private sealed class Rig : IDisposable
    {
        public Rig(GraphicsDevice device)
        {
            Device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            var files = new VirtualFileSystem();
            Models = new ModelLibrary(files, new ContentLoader(files));
            Models.Attach(Renderer, new TextureCaps(device.SupportsBc, device.SupportsAstc));
            World = new World();
            View = new RenderWorld(World, Models) { WaitForModels = true };
        }

        public GraphicsDevice Device { get; }

        public SceneRenderer Renderer { get; }

        public ModelLibrary Models { get; }

        public World World { get; }

        public RenderWorld View { get; }

        public void Spawn(uint model, Double3 at)
        {
            Entity entity = World.CreateEntity();
            World.Set(entity, Transform.At(at));
            World.Set(entity, new ModelRenderer { Model = model });
        }

        /// <summary>Draws the world and gives the colours at the middle of the left half and of the right half.</summary>
        public ((byte R, byte G, byte B) Left, (byte R, byte G, byte B) Right) Render()
        {
            World.Progress(0f);
            using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "PoolOut");
            using FrameLoop loop = Device.CreateFrameLoop(framesInFlight: 1);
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
            };

            Frame frame = loop.BeginFrame()!;
            Renderer.Render(frame, View, camera, RenderTarget.Offscreen(target), settings);
            loop.EndFrame(frame);
            Device.WaitIdle();
            byte[] pixels = Device.ReadImage(target, ImageState.TransferSource);
            (byte, byte, byte) At(int x)
            {
                int at = ((Height / 2 * Width) + x) * 4;
                return (pixels[at], pixels[at + 1], pixels[at + 2]);
            }

            return (At(Width / 4), At(Width * 3 / 4));
        }

        public void Dispose()
        {
            View.Dispose();
            Models.Dispose();
            World.Dispose();
            Renderer.Dispose();
        }
    }

    private static void AssertColor((byte R, byte G, byte B) actual, string name, bool r, bool g, bool b)
    {
        bool Matches(byte channel, bool on) => on ? channel > 200 : channel < 50;
        Assert.True(Matches(actual.R, r) && Matches(actual.G, g) && Matches(actual.B, b), $"Expected {name}, got ({actual.R},{actual.G},{actual.B})");
    }

    [Fact]
    public void TwoModelsDrawnInOneFrameEachUseTheirOwnRangeAndDisposingOneFreesIt()
    {
        using var rig = new Rig(Device);
        GeometryPool pool = rig.Renderer.Geometry;
        ulong before = pool.UsedIndices;

        // Quads of different colours, each 6 indices (a model with indices of its own: the same local numbers 0 to 3 in both, in different places of the pool).
        uint green = rig.Models.Add(Quad("green", Vector3.Zero, new Vector4(0f, 1f, 0f, 1f)));
        uint yellow = rig.Models.Add(Quad("yellow", Vector3.Zero, new Vector4(1f, 1f, 0f, 1f)));
        rig.Spawn(green, new Double3(-0.7, 0, 0));
        rig.Spawn(yellow, new Double3(0.7, 0, 0));

        IndexRange greenRange = rig.Models.FindBlocking(green)!.IndexRange;
        IndexRange yellowRange = rig.Models.FindBlocking(yellow)!.IndexRange;
        Assert.Same(greenRange.Buffer, yellowRange.Buffer);
        Assert.True(greenRange.First + greenRange.Count <= yellowRange.First || yellowRange.First + yellowRange.Count <= greenRange.First, "the two models share indices");
        Assert.Equal(before + greenRange.Count + yellowRange.Count, pool.UsedIndices);
        Assert.Equal(2, rig.Models.FindBlocking(green)!.Nodes.Length + rig.Models.FindBlocking(yellow)!.Nodes.Length);
        Assert.Equal(greenRange.First, rig.Models.FindBlocking(green)!.Nodes[0].FirstIndex);      // pool-absolute: counted from the start of the buffer
        Assert.Equal(yellowRange.First, rig.Models.FindBlocking(yellow)!.Nodes[0].FirstIndex);

        (var left, var right) = rig.Render();
        AssertColor(left, "the green quad", false, true, false);
        AssertColor(right, "the yellow quad", true, true, false);

        // Disposing one gives its range back, and the next model takes it (same place, same buffer) and still draws.
        Assert.True(rig.Models.Remove(green));
        Assert.Equal(before + yellowRange.Count, pool.UsedIndices);
        uint blue = rig.Models.Add(Quad("blue", Vector3.Zero, new Vector4(0f, 0f, 1f, 1f)));
        rig.Spawn(blue, new Double3(-0.7, 0, 0));
        IndexRange blueRange = rig.Models.FindBlocking(blue)!.IndexRange;
        Assert.Equal(greenRange.First, blueRange.First);
        Assert.Same(greenRange.Buffer, blueRange.Buffer);

        (left, right) = rig.Render();
        AssertColor(left, "the blue quad in the range the green one left", false, false, true);
        AssertColor(right, "the yellow quad, unchanged", true, true, false);
    }
}
