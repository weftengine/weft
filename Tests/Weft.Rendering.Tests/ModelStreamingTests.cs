using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>
/// The model library's loading in the background, its per-frame creation cap and its eviction under a budget, on the GPU: what a frame draws while a model is read, which models go back when the memory is full, and that
/// what a frame in flight may read is freed only when it is done. Nothing sleeps: the worker threads are held and let go by events, and a test waits for them with <see cref="ModelLibrary.WaitForLoads"/>.
/// </summary>
public class ModelStreamingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 96;
    private const uint Height = 96;

    private static readonly TimeSpan s_patience = TimeSpan.FromMinutes(2);
    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    private static bool Hold(ManualResetEventSlim signal) => signal.Wait(s_patience, TestContext.Current.CancellationToken);

    private static bool Hold(CountdownEvent signal) => signal.Wait(s_patience, TestContext.Current.CancellationToken);

    private static string FixtureModel
    {
        get
        {
            string? directory = AppContext.BaseDirectory;
            while (directory is not null && !File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                directory = Path.GetDirectoryName(directory);
            }

            return Path.Combine(directory ?? ".", "Tests", "Weft.Rendering.Tests", "Fixtures", "models", "NormalTangentTest.glb");
        }
    }

    /// <summary>A glTF file with <paramref name="count"/> triangles in the same place, from (<paramref name="x"/>, 0, 0): the more triangles, the more GPU memory, and another <paramref name="x"/> is another picture.</summary>
    private static string Triangles(float x, int count = 1)
    {
        float[] positions = new float[9 * count];
        for (int i = 0; i < count; i++)
        {
            float[] one = [x, 0, 0, x + 1, 0, 0, x, 1, 0];
            one.CopyTo(positions, 9 * i);
        }

        byte[] buffer = new byte[positions.Length * sizeof(float)];
        Buffer.BlockCopy(positions, 0, buffer, 0, buffer.Length);
        return "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":[0]}],\"nodes\":[{\"mesh\":0}],"
            + "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0}}]}],"
            + $"\"accessors\":[{{\"bufferView\":0,\"componentType\":5126,\"count\":{3 * count},\"type\":\"VEC3\",\"min\":[{x},0,0],\"max\":[{x + 1},1,0]}}],"
            + $"\"bufferViews\":[{{\"buffer\":0,\"byteLength\":{buffer.Length}}}],"
            + $"\"buffers\":[{{\"byteLength\":{buffer.Length},\"uri\":\"data:application/octet-stream;base64," + Convert.ToBase64String(buffer) + "\"}]}";
    }

    /// <summary>A renderer, a world, a model library and a frame loop that does not wait for the GPU unless the test asks it to.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;
        private readonly Camera _camera = new() { Position = new Double3(0.5, 0.5, 4) };

        public Rig(GraphicsDevice device)
        {
            NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
            _device = device;
            Folder = Directory.CreateTempSubdirectory("weft-model-streaming").FullName;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(Folder));
            Models = new ModelLibrary(Files, new ContentLoader(Files));
            Models.Attach(Renderer, new TextureCaps(device.SupportsBc, device.SupportsAstc));
            Ecs = new World();
            View = new RenderWorld(Ecs, Models);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Model streaming target");
            _loop = device.CreateFrameLoop();
            _camera.LookAt(new Double3(0.5, 0.5, 0));
        }

        public string Folder { get; }

        public SceneRenderer Renderer { get; }

        public VirtualFileSystem Files { get; }

        public ModelLibrary Models { get; }

        public World Ecs { get; }

        public RenderWorld View { get; }

        /// <summary>Writes a triangle model and gives it an id.</summary>
        public uint Model(string name, float x = 0, int triangles = 1)
        {
            File.WriteAllText(Path.Combine(Folder, name + ".gltf"), Triangles(x, triangles));
            return Models.Load("res://" + name + ".gltf");
        }

        public Entity Spawn(uint model)
        {
            Entity entity = Ecs.CreateEntity();
            Ecs.Set(entity, Transform.Identity);
            Ecs.Set(entity, new ModelRenderer { Model = model });
            return entity;
        }

        public void Show(Entity entity, uint model) => Ecs.Set(entity, new ModelRenderer { Model = model });

        /// <summary>Draws a frame and reads it back (the frame is waited for), or only submits it.</summary>
        public byte[] Draw(bool wait = true)
        {
            Ecs.Progress(1f / 60f);
            Frame frame = _loop.BeginFrame()!;
            Renderer.Render(frame, View, _camera, RenderTarget.Offscreen(_target), Legacy.Settings());
            _loop.EndFrame(frame);
            if (!wait)
            {
                return [];
            }

            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        /// <summary>Draws frames, letting the workers finish between them, until no model is being read or waits for the GPU.</summary>
        public byte[] Settle()
        {
            byte[] image = [];
            for (int i = 0; i < 40; i++)
            {
                image = Draw();
                Assert.True(Models.WaitForLoads(s_patience));
                ModelLibraryStats stats = Models.Stats;
                if (stats.Loading + stats.Decoded == 0 && stats.LoadsInFlight == 0)
                {
                    return Draw(); // one more: the last model made is drawn by this one
                }
            }

            throw new InvalidOperationException("The models did not settle.");
        }

        public int Draws => Renderer.ReadExactStats()!.Draws;

        public void WaitIdle() => _loop.WaitIdle();

        public void Dispose()
        {
            _loop.WaitIdle();
            View.Dispose();
            Models.Dispose();
            Ecs.Dispose();
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
            Directory.Delete(Folder, recursive: true);
        }
    }

    [Fact]
    public void AModelThatIsNotLoadedYetIsLeftOutWhileAWorkerReadsItAndTheFrameLoopKeepsRunning()
    {
        using var rig = new Rig(Device);
        uint id = rig.Model("tri");
        using var release = new ManualResetEventSlim();
        rig.Models.WorkerHook = _ => Hold(release);
        rig.Spawn(id);

        byte[] empty = rig.Draw();
        Assert.Equal(0, rig.Draws);
        Assert.Equal(ModelState.Loading, rig.Models.StateOf(id));
        Assert.Null(rig.Models.Find(id));
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(empty, rig.Draw()); // the frames go on, the entity is not drawn
            Assert.Equal(1, rig.Models.Stats.LoadsInFlight);
        }

        // What the entity's box is does not wait for the load.
        var bounds = rig.Models.BoundsOf(id)!.Value;
        Assert.Equal(System.Numerics.Vector3.Zero, bounds.Min);
        Assert.Equal(new System.Numerics.Vector3(1, 1, 0), bounds.Max);

        release.Set();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        Assert.Equal(ModelState.Loading, rig.Models.StateOf(id)); // read, and waiting for a frame to put it on the GPU
        byte[] drawn = rig.Draw();
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
        Assert.True(rig.Draws > 0);
        Assert.NotEqual(empty, drawn);
        Assert.NotNull(rig.Models.Find(id));
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void AViewThatWaitsForModelsDrawsThemInTheFirstFrame()
    {
        using var rig = new Rig(Device);
        rig.View.WaitForModels = true;
        uint id = rig.Model("tri");
        rig.Spawn(id);

        rig.Draw();
        Assert.True(rig.Draws > 0);
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
    }

    [Fact]
    public void FindBlockingReturnsTheModelOnTheGpuAtOnceAndFindNeverWaits()
    {
        using var rig = new Rig(Device);
        uint id = rig.Model("tri");
        GpuModel? model = rig.Models.FindBlocking(id);

        Assert.NotNull(model);
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
        Assert.Same(model, rig.Models.Find(id));
        Assert.Same(model, rig.Models.FindBlocking(id));
        Assert.Null(rig.Models.FindBlocking(0));
        Assert.Null(rig.Models.FindBlocking(9999));
        Assert.True(model.GpuBytes > 0);
        Assert.Equal(model.GpuBytes, rig.Models.Stats.GpuBytes);
    }

    [Fact]
    public void FindBlockingWaitsForAReadThatIsInFlight()
    {
        using var rig = new Rig(Device);
        uint id = rig.Model("tri");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        rig.Models.WorkerHook = _ =>
        {
            entered.Set();
            Hold(release);
        };

        Assert.Null(rig.Models.Find(id));
        Assert.True(Hold(entered));
        _ = ThreadPool.QueueUserWorkItem(_ => release.Set());

        Assert.NotNull(rig.Models.FindBlocking(id)); // the worker has started: it is waited for, not read twice
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
    }

    [Fact]
    public void FindBlockingReadsAModelNoWorkerHasStartedItself()
    {
        using var rig = new Rig(Device);
        uint first = rig.Model("a", 0);
        uint second = rig.Model("b", 1);
        uint third = rig.Model("c", 2);
        using var entered = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        var read = new ConcurrentQueue<string>();
        rig.Models.WorkerHook = path =>
        {
            read.Enqueue(path);
            entered.Signal();
            Hold(release);
        };

        Assert.Null(rig.Models.Find(first));
        Assert.Null(rig.Models.Find(second));
        Assert.True(Hold(entered)); // both workers are busy
        Assert.Null(rig.Models.Find(third));   // so this one waits in the queue

        Assert.NotNull(rig.Models.FindBlocking(third));
        release.Set();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        Assert.Equal(2, read.Count);
        Assert.DoesNotContain(read, path => path.EndsWith("c.gltf", StringComparison.Ordinal)); // the queued job was taken over and no worker read it
        rig.Settle();
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(first));
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(second));
    }

    [Fact]
    public void AtMostOneModelIsPutOnTheGpuInAFrameAndTheOnesAskedForMostRecentlyGoFirst()
    {
        using var rig = new Rig(Device);
        uint a = rig.Model("a", 0);
        uint b = rig.Model("b", 0.5f);
        uint c = rig.Model("c", 1);
        Entity forA = rig.Spawn(a);
        rig.Spawn(b);
        rig.Spawn(c);

        using var release = new ManualResetEventSlim();
        rig.Models.WorkerHook = _ => Hold(release);
        rig.Draw();                    // all three are asked for
        rig.Show(forA, 0);              // then a is not, from now on
        rig.Draw();                    // b and c are asked for again
        release.Set();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        Assert.Equal(0, rig.Models.Stats.Ready);

        rig.Draw();
        Assert.Equal(1, rig.Models.Stats.Ready); // the cap
        Assert.Equal(ModelState.Decoded, rig.Models.StateOf(a)); // a was asked for the longest ago: it waits
        rig.Draw();
        Assert.Equal(2, rig.Models.Stats.Ready);
        Assert.Equal(ModelState.Decoded, rig.Models.StateOf(a));
        rig.Draw();
        Assert.Equal(3, rig.Models.Stats.Ready);
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(a));
    }

    [Fact]
    public void ARaisedCapPutsMoreModelsOnTheGpuInOneFrame()
    {
        using var rig = new Rig(Device);
        rig.Models.MaxModelCreationsPerFrame = 2;
        rig.Models.CreationBudgetMilliseconds = 1e6;
        foreach (string name in new[] { "a", "b", "c" })
        {
            rig.Spawn(rig.Model(name));
        }

        rig.Draw();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        rig.Draw();
        Assert.Equal(2, rig.Models.Stats.Ready);
        rig.Draw();
        Assert.Equal(3, rig.Models.Stats.Ready);
    }

    [Fact]
    public void WhenTheBudgetIsFullTheModelsNobodyDrawsGoBackLongestUndrawnFirstAndTheOnesInUseStay()
    {
        using var rig = new Rig(Device);
        rig.Models.EvictAfterFrames = 3;
        uint a = rig.Model("a", 0, triangles: 40);
        uint b = rig.Model("b", 0, triangles: 40);
        uint c = rig.Model("c", 0, triangles: 40);
        Entity forA = rig.Spawn(a);
        Entity forB = rig.Spawn(b);
        rig.Spawn(c);
        rig.Settle();
        ulong total = rig.Models.Stats.GpuBytes;
        ulong bytesOfA = rig.Models.FindBlocking(a)!.GpuBytes;

        rig.Models.GeometryBudgetBytes = total - bytesOfA; // one of them has to go
        for (int i = 0; i < 6; i++)
        {
            rig.Draw();
        }

        Assert.Equal(0, rig.Models.Stats.Evictions); // all three are drawn: nothing goes, though the models take more than the budget
        Assert.True(rig.Models.Stats.OverBudget);
        Assert.Equal(total, rig.Models.Stats.GpuBytes);

        rig.Show(forA, 0); // nobody draws a from now on, and b a frame later
        rig.Draw();
        rig.Show(forB, 0);
        rig.Draw();
        Assert.Equal(0, rig.Models.Stats.Evictions);
        for (int i = 0; i < 6; i++)
        {
            rig.Draw();
        }

        Assert.Equal(ModelState.Evicted, rig.Models.StateOf(a)); // the longest undrawn
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(b));   // idle too, but the models are under the budget without it
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(c));
        ModelLibraryStats stats = rig.Models.Stats;
        Assert.Equal(1, stats.Evictions);
        Assert.Equal(1, stats.Evicted);
        Assert.Equal(total - bytesOfA, stats.GpuBytes);
        Assert.False(stats.OverBudget);
        Assert.NotNull(rig.Models.BoundsOf(a)); // its box is still known
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ADrawnModelIsNeverGivenBackAndNeitherIsOneMadeInCode()
    {
        using var rig = new Rig(Device);
        rig.Models.EvictAfterFrames = 0;
        rig.Models.GeometryBudgetBytes = 1;
        uint inUse = rig.Model("a");
        rig.Spawn(inUse);
        uint made = rig.Models.Add(GoldenScene.Build());
        uint idle = rig.Model("idle");
        rig.Models.FindBlocking(idle);
        for (int i = 0; i < 10; i++)
        {
            rig.Draw();
            Assert.True(rig.Models.WaitForLoads(s_patience));
        }

        Assert.Equal(ModelState.Ready, rig.Models.StateOf(inUse));
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(made));
        Assert.Equal(ModelState.Evicted, rig.Models.StateOf(idle));
        Assert.True(rig.Models.Stats.OverBudget);
        Assert.NotNull(rig.Models.Find(made));
    }

    [Fact]
    public void AGivenBackModelIsReadAgainWhenItIsDrawnAndLooksTheSame()
    {
        using var rig = new Rig(Device);
        rig.Models.EvictAfterFrames = 2;
        uint id = rig.Model("tri", 0.25f);
        Entity entity = rig.Spawn(id);
        byte[] before = rig.Settle();
        Assert.True(rig.Draws > 0);

        rig.Models.GeometryBudgetBytes = 1;
        rig.Show(entity, 0);
        for (int i = 0; i < 5; i++)
        {
            rig.Draw();
        }

        Assert.Equal(ModelState.Evicted, rig.Models.StateOf(id));
        Assert.Equal(0UL, rig.Models.Stats.GpuBytes);
        Assert.Equal(0, rig.Renderer.TextureStats.Textures);

        rig.Models.GeometryBudgetBytes = 0;
        rig.Show(entity, id);
        byte[] gone = rig.Draw();
        Assert.Equal(ModelState.Loading, rig.Models.StateOf(id)); // asked for again: read in the background
        Assert.NotEqual(before, gone);
        byte[] after = rig.Settle();
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
        Assert.Equal(before, after);
    }

    [Fact]
    public void AGivenBackModelIsFreedOnlyWhenTheFramesInFlightAreDone()
    {
        using var rig = new Rig(Device);
        rig.Renderer.TextureStreaming = false; // every texture is uploaded whole: the counts below are exact (the streamed ones are the next test's)
        File.Copy(FixtureModel, Path.Combine(rig.Folder, "thing.glb"));
        rig.Models.EvictAfterFrames = 0;
        rig.Spawn(rig.Models.Add(GoldenScene.Build())); // something is drawn all along (a renderer makes some of its own images only when it draws), and it is never given back
        for (int i = 0; i < 8; i++)
        {
            rig.Draw(); // the renderer makes its own images in its first frames
        }

        int bare = Device.Bindless.SampledImageCount;
        ulong bareIndices = rig.Renderer.Geometry.UsedIndices;
        uint id = rig.Models.Load("res://thing.glb");
        Entity entity = rig.Spawn(id);
        rig.Settle();
        int withModel = Device.Bindless.SampledImageCount;
        Assert.True(withModel > bare, "the model has textures");
        ulong indices = rig.Renderer.Geometry.UsedIndices;
        Assert.True(indices > bareIndices);

        rig.Models.GeometryBudgetBytes = 1;
        rig.Show(entity, 0);
        // Frames are submitted without waiting: the frame that drew the model may still run when the one that gives it back is recorded.
        int guard = 0;
        while (rig.Models.StateOf(id) != ModelState.Evicted)
        {
            Assert.True(++guard < 10);
            rig.Draw(wait: false);
        }

        Assert.Equal(indices, rig.Renderer.Geometry.UsedIndices); // its range of the pool waits for the frame that gives the model back to be done (the renderer's own images come and go, so the image count is not looked at yet)
        rig.Draw(wait: false);
        rig.Draw(wait: false);
        rig.Draw(wait: false);
        rig.WaitIdle();
        Assert.Equal(bare, Device.Bindless.SampledImageCount);
        Assert.Equal(bareIndices, rig.Renderer.Geometry.UsedIndices);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void CyclesOfGivingBackAndLoadingAgainLeakNothing()
    {
        using var rig = new Rig(Device);
        File.Copy(FixtureModel, Path.Combine(rig.Folder, "thing.glb"));
        rig.Models.EvictAfterFrames = 0;
        uint id = rig.Models.Load("res://thing.glb");
        Entity entity = rig.Spawn(id);
        rig.Settle();
        rig.Renderer.FlushTextures(); // every level in: nothing changes the images and slots while the cycles are counted
        int images = Device.Bindless.SampledImageCount;
        ulong indices = rig.Renderer.Geometry.UsedIndices;
        ulong bytes = rig.Models.Stats.GpuBytes;
        int textures = rig.Renderer.TextureStats.Textures;
        Assert.True(bytes > 0 && textures > 0);

        for (int cycle = 0; cycle < 3; cycle++)
        {
            rig.Models.GeometryBudgetBytes = 1;
            rig.Show(entity, 0);
            for (int i = 0; i < 5; i++)
            {
                rig.Draw();
            }

            Assert.Equal(ModelState.Evicted, rig.Models.StateOf(id));
            Assert.Equal(0UL, rig.Renderer.Geometry.UsedIndices);
            rig.Models.GeometryBudgetBytes = 0;
            rig.Show(entity, id);
            rig.Settle();
            rig.Renderer.FlushTextures();
            Assert.Equal(images, Device.Bindless.SampledImageCount);
            Assert.Equal(indices, rig.Renderer.Geometry.UsedIndices);
            Assert.Equal(bytes, rig.Models.Stats.GpuBytes);
            Assert.Equal(textures, rig.Renderer.TextureStats.Textures);
        }

        Assert.Equal(3, rig.Models.Stats.Evictions);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void AReloadedModelIsDrawnAsItWasUntilTheNewOneIsOnTheGpuAndNoFrameIsEmpty()
    {
        using var rig = new Rig(Device);
        uint id = rig.Model("tri", 0);
        rig.Spawn(id);
        byte[] oldImage = rig.Settle();
        GpuModel old = rig.Models.Find(id)!;
        Assert.True(rig.Draws > 0);

        using var release = new ManualResetEventSlim();
        rig.Models.WorkerHook = _ => Hold(release);
        File.WriteAllText(Path.Combine(rig.Folder, "tri.gltf"), Triangles(0.5f));
        Assert.True(rig.Models.Reload("res://tri.gltf"));
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(oldImage, rig.Draw()); // the old model is still what is drawn
            Assert.True(rig.Draws > 0);
            Assert.Same(old, rig.Models.Find(id));
            Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
        }

        release.Set();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        Assert.Same(old, rig.Models.Find(id));   // read, not swapped yet
        byte[] swapped = rig.Draw();            // the frame that swaps is the first to draw the new one
        Assert.True(rig.Draws > 0);
        Assert.NotSame(old, rig.Models.Find(id));
        Assert.NotEqual(oldImage, swapped);
        Assert.Equal(swapped, rig.Draw());
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void AReloadThatIsReplacedByAnotherDropsTheFirstResult()
    {
        using var rig = new Rig(Device);
        uint id = rig.Model("tri", 0);
        rig.Spawn(id);
        rig.Settle();
        using var first = new ManualResetEventSlim();
        using var second = new ManualResetEventSlim();
        int reads = 0;
        rig.Models.WorkerHook = _ => (Interlocked.Increment(ref reads) == 1 ? first : second).Wait(s_patience);

        File.WriteAllText(Path.Combine(rig.Folder, "tri.gltf"), Triangles(0.5f, 2));
        rig.Models.Reload("res://tri.gltf");
        File.WriteAllText(Path.Combine(rig.Folder, "tri.gltf"), Triangles(0.75f, 3));
        rig.Models.Reload("res://tri.gltf");
        first.Set();
        second.Set();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        rig.Draw();
        rig.Draw();

        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
        Assert.Equal(0, rig.Models.Stats.LoadsInFlight);
        Assert.Equal(1, rig.Models.Stats.Ready);
        Assert.Equal(rig.Models.FindBlocking(id)!.GpuBytes, rig.Models.Stats.GpuBytes); // one model, not two
    }

    [Fact]
    public void ARemovedModelWhoseReadIsInFlightIsThrownAwayWhenItIsDone()
    {
        using var rig = new Rig(Device);
        uint id = rig.Model("tri");
        rig.Spawn(id);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        rig.Models.WorkerHook = _ =>
        {
            entered.Set();
            Hold(release);
        };

        rig.Draw();
        Assert.True(Hold(entered));
        Assert.True(rig.Models.Remove(id));
        release.Set();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        rig.Draw();
        rig.Draw();

        Assert.Equal(0, rig.Models.Count);
        ModelLibraryStats stats = rig.Models.Stats;
        Assert.Equal(0, stats.Ready + stats.Loading + stats.Decoded + stats.Unloaded);
        Assert.Equal(0UL, stats.GpuBytes);
        Assert.Equal(0UL, rig.Renderer.Geometry.UsedIndices);
        Assert.Null(rig.Models.Find(id));
    }

    [Fact]
    public void AFileThatDoesNotLoadFailsOnceDrawsNothingAndIsTriedAgainWhenReloaded()
    {
        using var rig = new Rig(Device);
        File.WriteAllText(Path.Combine(rig.Folder, "bad.gltf"), "not a gltf");
        uint id = rig.Models.Load("res://bad.gltf");
        rig.Spawn(id);
        int reads = 0;
        rig.Models.WorkerHook = _ => Interlocked.Increment(ref reads);

        byte[] empty = rig.Draw();
        Assert.True(rig.Models.WaitForLoads(s_patience));
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(empty, rig.Draw());
            Assert.Null(rig.Models.Find(id));
        }

        Assert.Equal(ModelState.Failed, rig.Models.StateOf(id));
        Assert.Equal(1, rig.Models.Stats.Failed);
        Assert.Equal(1, reads); // not read again every frame
        Assert.Null(rig.Models.FindBlocking(id));
        Assert.Null(rig.Models.BoundsOf(id));

        File.WriteAllText(Path.Combine(rig.Folder, "bad.gltf"), Triangles(0));
        Assert.True(rig.Models.Reload("res://bad.gltf"));
        Assert.Equal(ModelState.Unloaded, rig.Models.StateOf(id));
        rig.Settle();
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
        Assert.True(rig.Draws > 0);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void DisposingTheLibraryWithReadsInFlightLeavesNoThreadRunning()
    {
        using var rig = new Rig(Device);
        uint a = rig.Model("a");
        uint b = rig.Model("b", 1);
        using var entered = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        rig.Models.WorkerHook = _ =>
        {
            entered.Signal();
            Hold(release);
        };

        Assert.Null(rig.Models.Find(a));
        Assert.Null(rig.Models.Find(b));
        Assert.True(Hold(entered));
        Thread[] workers = [.. rig.Models.WorkerThreads];
        Assert.NotEmpty(workers);
        Assert.All(workers, w => Assert.True(w.IsAlive));

        var disposing = new Thread(rig.Models.Dispose); // waits for the workers: they are let go now
        disposing.Start();
        release.Set();
        Assert.True(disposing.Join(s_patience));

        Assert.All(workers, w => Assert.False(w.IsAlive));
        Assert.Empty(rig.Models.WorkerThreads);
    }

    [Fact]
    public void DetachingStopsTheWorkersAndAttachingAgainStartsThemWhenAModelIsAskedFor()
    {
        using var rig = new Rig(Device);
        uint id = rig.Model("tri");
        rig.Spawn(id);
        rig.Settle();
        Thread[] workers = [.. rig.Models.WorkerThreads];
        Assert.NotEmpty(workers);

        rig.Models.Detach();
        Assert.All(workers, w => Assert.False(w.IsAlive));
        Assert.Empty(rig.Models.WorkerThreads);
        Assert.Equal(ModelState.Unloaded, rig.Models.StateOf(id));
        Assert.Equal(0UL, rig.Models.Stats.GpuBytes);

        rig.Models.Attach(rig.Renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        rig.Settle();
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(id));
        Assert.True(rig.Draws > 0);
    }

    [Fact]
    public void TheBudgetIsAQuarterOfTheGpuMemoryUnlessItIsSet()
    {
        using var rig = new Rig(Device);
        ulong local = Device.DeviceLocalBytes;
        Assert.Equal((local == 0 ? 1UL << 30 : local) / 4, rig.Models.EffectiveBudgetBytes);
        Assert.Equal(rig.Models.EffectiveBudgetBytes, rig.Models.Stats.BudgetBytes);
        rig.Models.GeometryBudgetBytes = 12345;
        Assert.Equal(12345UL, rig.Models.EffectiveBudgetBytes);
    }

    [Fact]
    public void TheStatsCountTheModelsByState()
    {
        using var rig = new Rig(Device);
        uint ready = rig.Model("ready");
        uint loading = rig.Model("loading", 1);
        File.WriteAllText(Path.Combine(rig.Folder, "bad.gltf"), "not a gltf");
        uint bad = rig.Models.Load("res://bad.gltf");
        uint unloaded = rig.Model("unloaded", 2);
        uint made = rig.Models.Add(GoldenScene.Build());
        Assert.NotNull(rig.Models.FindBlocking(ready));
        Assert.Null(rig.Models.FindBlocking(bad));
        using var release = new ManualResetEventSlim();
        rig.Models.WorkerHook = _ => Hold(release);
        Assert.Null(rig.Models.Find(loading));

        ModelLibraryStats stats = rig.Models.Stats;
        Assert.Equal((1, 1, 0, 2, 1, 0), (stats.Unloaded, stats.Loading, stats.Decoded, stats.Ready, stats.Failed, stats.Evicted));
        Assert.Equal(1, stats.LoadsInFlight);
        Assert.Equal(ModelState.Unloaded, rig.Models.StateOf(unloaded));
        Assert.Equal(ModelState.Ready, rig.Models.StateOf(made));
        release.Set();
        Assert.True(rig.Models.WaitForLoads(s_patience));
    }
}
