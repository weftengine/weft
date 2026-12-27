using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Materials;
using Weft.Core.Logging;
using Weft.Editor.Assets;
using Weft.Editor.Thumbnails;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A texture that is not on any GPU: it says when it was freed.</summary>
internal sealed class FakeThumbnail(uint index, int width, int height, FakeThumbnailGpu gpu) : IThumbnailTexture
{
    public uint Index { get; } = index;

    public int Width { get; } = width;

    public int Height { get; } = height;

    public long Bytes => (long)Width * Height * 4;

    public bool Disposed { get; private set; }

    public void Dispose()
    {
        Assert.False(Disposed, "A thumbnail was freed twice.");
        Disposed = true;
        gpu.Events.Add("free " + Index);
    }
}

/// <summary>A model that is on no GPU: it keeps how it was drawn last.</summary>
internal sealed class FakeLiveModel(ModelData model) : ILiveModel
{
    public ModelData Model { get; } = model;

    public uint Picture { get; private set; }

    public int Draws { get; private set; }

    public Matrix4x4[] Joints { get; private set; } = [];

    public ThumbnailView View { get; private set; }

    public bool Disposed { get; private set; }

    public void Draw(ReadOnlyMemory<Matrix4x4> joints, in ThumbnailView view)
    {
        Assert.False(Disposed, "A model was drawn after it was freed.");
        Draws++;
        Picture = 100 + (uint)(Draws % 5);
        Joints = joints.ToArray();
        View = view;
    }

    public void Dispose()
    {
        Assert.False(Disposed, "A model was freed twice.");
        Disposed = true;
    }
}

/// <summary>The GPU of the service in tests: counts what it was asked, can fail, remembers the order.</summary>
internal sealed class FakeThumbnailGpu : IThumbnailGpu
{
    private uint _next = 10;

    public bool Usable { get; set; } = true;

    public bool IsUsable => Usable;

    public int Uploads { get; private set; }

    public int Renders { get; private set; }

    public Func<bool>? Fails { get; set; }

    public List<FakeThumbnail> Made { get; } = [];

    public List<string> Events { get; } = [];

    public List<string> Order { get; } = [];

    /// <summary>The shader of each model that was rendered (null for none).</summary>
    public List<MaterialShader?> Shaders { get; } = [];

    public IThumbnailTexture Upload(ThumbnailBitmap bitmap)
    {
        Uploads++;
        Order.Add("upload " + bitmap.Width);
        return Make(bitmap.Width, bitmap.Height);
    }

    public IThumbnailTexture Render(ModelData model, MaterialShader? shader = null)
    {
        Renders++;
        Shaders.Add(shader);
        Order.Add("render " + model.Name);
        return Make(64, 64);
    }

    /// <summary>The models that were opened to be drawn again and again.</summary>
    public List<FakeLiveModel> Live { get; } = [];

    public ILiveModel Open(ModelData model)
    {
        if (Fails?.Invoke() == true)
        {
            throw new InvalidOperationException("the GPU said no");
        }

        var live = new FakeLiveModel(model);
        Live.Add(live);
        return live;
    }

    public void WaitIdle() => Events.Add("wait");

    private FakeThumbnail Make(int width, int height)
    {
        if (Fails?.Invoke() == true)
        {
            throw new InvalidOperationException("the GPU said no");
        }

        var texture = new FakeThumbnail(_next++, width, height, this);
        Made.Add(texture);
        return texture;
    }
}

/// <summary>The data of the assets: a key and a payload each, as the content of a project would give them.</summary>
internal sealed class FakeThumbnailContent : IThumbnailContent
{
    private readonly Dictionary<string, (string Key, Func<CancellationToken, ThumbnailPayload> Load)> _items = new(StringComparer.Ordinal);

    public int Version { get; set; }

    public List<string> Prepared { get; } = [];

    public List<string> Loaded { get; } = [];

    public void Set(string path, string key, Func<CancellationToken, ThumbnailPayload>? load = null) =>
        _items[path] = (key, token =>
        {
            lock (Loaded)
            {
                Loaded.Add(path + "@" + key);
            }

            return (load ?? (_ => Image(8)))(token);
        });

    public void Set(string path, string key, Func<ThumbnailPayload> load) => Set(path, key, _ => load());

    public void Remove(string path) => _items.Remove(path);

    public ThumbnailRequest? Prepare(string path, ThumbnailKind kind)
    {
        Prepared.Add(path);
        return _items.TryGetValue(path, out var item) ? new ThumbnailRequest(item.Key, item.Load) : null;
    }

    public static ThumbnailPayload Image(int size) => new() { Bitmap = new ThumbnailBitmap(size, size, new byte[size * size * 4]) };

    public static ThumbnailPayload Model(string name, bool empty = false) => new() { Model = new ModelData { Name = name, Meshes = [], Instances = empty ? [] : [new MeshInstance(0, Matrix4x4.Identity)], Materials = [], Textures = [], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One } };
}

/// <summary>The thumbnail service, without a window or a GPU: a fake GPU and fake content, workers that run at once (or by hand, to hold one back).</summary>
[Collection("editor")]
public sealed class ThumbnailServiceTests
{
    private static Task Now(Action work)
    {
        work();
        return Task.CompletedTask;
    }

    /// <summary>The service, one fake frame at a time: the paths asked for, then the update, and the frame's deferred frees, which run when the frame is "done".</summary>
    private sealed class Rig
    {
        private readonly List<IDisposable> _deferred = [];

        public Rig(ThumbnailOptions? options = null, bool gpu = true)
        {
            Gpu = new FakeThumbnailGpu();
            Content = new FakeThumbnailContent();
            Service = new ThumbnailService(Content, () => gpu ? Gpu : null, options ?? new ThumbnailOptions { RunWorker = Now });
        }

        public FakeThumbnailGpu Gpu { get; }

        public FakeThumbnailContent Content { get; }

        public ThumbnailService Service { get; }

        public double Time { get; set; }

        /// <summary>What was handed to the frame to free and has not been freed yet.</summary>
        public IReadOnlyList<IDisposable> Deferred => _deferred;

        public ThumbnailKind Kind { get; set; } = ThumbnailKind.Image;

        /// <summary>What a frame's <c>Defer</c> does.</summary>
        public void Defer(IDisposable item) => _deferred.Add(item);

        public ThumbnailPicture Ask(string path) => Service.PictureOf(path, Kind, BrowserIcon.Texture);

        /// <summary>One frame: the panel asks for <paramref name="paths"/> (in this order), the service updates, and the frame ends (what it deferred is freed).</summary>
        public void Frame(IEnumerable<string> paths, bool allowWork = true, bool hasFrame = true)
        {
            foreach (string path in paths)
            {
                _ = Ask(path);
            }

            Service.Update(hasFrame ? _deferred.Add : null, Time, allowWork);
            Time += 0.016;
        }

        /// <summary>The frame the deferred things belong to has been finished by the GPU.</summary>
        public void FrameFinished()
        {
            foreach (IDisposable item in _deferred)
            {
                item.Dispose();
            }

            _deferred.Clear();
        }

        /// <summary>Frames until the service has nothing left to do for <paramref name="paths"/> (a few: each stage of the pipeline takes one).</summary>
        public void Settle(params string[] paths)
        {
            for (int i = 0; i < 6; i++)
            {
                Frame(paths);
            }
        }
    }

    [Fact]
    public void ThePlaceholderStandsInUntilTheThumbnailIsOnTheGpuAndThenTheTextureIsShown()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "k1");

        ThumbnailPicture first = rig.Ask("res://a.png");
        Assert.True(first.IsPlaceholder);
        Assert.Equal(BrowserIcon.Texture, first.Icon);
        Assert.Equal(ThumbnailState.Waiting, rig.Service.StateOf("res://a.png"));
        Assert.Equal(0, rig.Gpu.Uploads);                              // asking never does the work

        rig.Settle("res://a.png");
        ThumbnailPicture ready = rig.Ask("res://a.png");
        Assert.False(ready.IsPlaceholder);
        Assert.Equal(rig.Gpu.Made[0].Index, ready.Texture);
        Assert.Equal((8, 8), (ready.Width, ready.Height));
        Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://a.png"));
        Assert.Equal(1, rig.Gpu.Uploads);
        Assert.Single(rig.Content.Loaded);
    }

    [Fact]
    public void ImagesAreUploadedAndModelsAreRendered()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "k", () => FakeThumbnailContent.Image(8));
        rig.Content.Set("res://car.glb", "k", () => FakeThumbnailContent.Model("car"));
        rig.Content.Set("res://paint.wmat", "k", () => FakeThumbnailContent.Model("paint"));

        for (int i = 0; i < 6; i++)
        {
            _ = rig.Service.PictureOf("res://a.png", ThumbnailKind.Image, BrowserIcon.Texture);
            _ = rig.Service.PictureOf("res://car.glb", ThumbnailKind.Model, BrowserIcon.Model);
            _ = rig.Service.PictureOf("res://paint.wmat", ThumbnailKind.Material, BrowserIcon.Material);
            rig.Service.Update(rig.Defer, i * 0.016, true);
        }

        Assert.Equal(1, rig.Gpu.Uploads);
        Assert.Equal(2, rig.Gpu.Renders);
        Assert.Equal(3, rig.Service.TextureCount);
    }

    [Fact]
    public void AModelFileWithNothingToDrawKeepsItsIconAndIsNotLoadedAgainUntilItChanges()
    {
        var rig = new Rig();
        rig.Content.Set("res://walk.glb", "k1", () => FakeThumbnailContent.Model("walk", empty: true));
        rig.Settle("res://walk.glb");
        Assert.True(rig.Ask("res://walk.glb").IsPlaceholder);
        Assert.Equal(ThumbnailState.Empty, rig.Service.StateOf("res://walk.glb"));
        Assert.Equal(0, rig.Gpu.Renders);
        Assert.Single(rig.Content.Loaded);

        rig.Content.Set("res://walk.glb", "k2", () => FakeThumbnailContent.Model("walk"));
        rig.Content.Version++;
        rig.Settle("res://walk.glb");
        Assert.False(rig.Ask("res://walk.glb").IsPlaceholder);
        Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://walk.glb"));

        rig.Content.Set("res://walk.glb", "k3", () => FakeThumbnailContent.Model("walk", empty: true));
        rig.Content.Version++;
        rig.Settle("res://walk.glb");
        Assert.True(rig.Ask("res://walk.glb").IsPlaceholder);          // the picture of what it was is gone
        Assert.Equal(0, rig.Service.Bytes);
        rig.FrameFinished();
        Assert.True(rig.Gpu.Made[0].Disposed);
    }

    [Fact]
    public void AMaterialsShaderIsHandedToTheRendererWithItsModel()
    {
        var rig = new Rig();
        var shader = new MaterialShader("res://s.slang", "// source", [], ["res://s.slang"], []);
        rig.Content.Set("res://shiny.wmat", "k", () => new ThumbnailPayload { Model = FakeThumbnailContent.Model("shiny").Model, Shader = shader });
        rig.Content.Set("res://plain.wmat", "k", () => FakeThumbnailContent.Model("plain"));

        for (int i = 0; i < 4; i++)
        {
            _ = rig.Service.PictureOf("res://shiny.wmat", ThumbnailKind.Material, BrowserIcon.Material);
            _ = rig.Service.PictureOf("res://plain.wmat", ThumbnailKind.Material, BrowserIcon.Material);
            rig.Service.Update(rig.Defer, i * 0.016, true);
        }

        Assert.Equal(2, rig.Gpu.Shaders.Count);
        Assert.Equal(1, rig.Gpu.Shaders.Count(s => ReferenceEquals(s, shader)));
        Assert.Equal(1, rig.Gpu.Shaders.Count(s => s is null));
    }

    [Fact]
    public void AChangedKeyMakesANewThumbnailKeepsTheOldOneUntilThenAndFreesItThroughTheFrame()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "v1", () => FakeThumbnailContent.Image(8));
        rig.Settle("res://a.png");
        uint first = rig.Ask("res://a.png").Texture;
        Assert.Equal(1, rig.Gpu.Uploads);

        // The file is imported again: the project says files changed, and the key is different. The tile keeps the old picture until the new one is ready.
        rig.Content.Set("res://a.png", "v2", () => FakeThumbnailContent.Image(16));
        rig.Content.Version++;
        rig.Frame(["res://a.png"]);
        Assert.Equal(first, rig.Ask("res://a.png").Texture);
        Assert.NotEqual(ThumbnailState.Ready, rig.Service.StateOf("res://a.png"));
        rig.Settle("res://a.png");

        ThumbnailPicture second = rig.Ask("res://a.png");
        Assert.NotEqual(first, second.Texture);
        Assert.Equal(16, second.Width);
        Assert.Equal(2, rig.Gpu.Uploads);

        // The old one was handed to the frame, not freed under it.
        FakeThumbnail old = rig.Gpu.Made[0];
        Assert.False(old.Disposed);
        rig.FrameFinished();
        Assert.True(old.Disposed);
        Assert.False(rig.Gpu.Made[1].Disposed);
    }

    [Fact]
    public void AVersionThatChangedNothingForThisAssetMakesNoNewThumbnail()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "v1");
        rig.Settle("res://a.png");
        int prepared = rig.Content.Prepared.Count;

        rig.Content.Version++;
        rig.Settle("res://a.png");

        Assert.True(rig.Content.Prepared.Count > prepared);            // the key was looked at again
        Assert.Equal(1, rig.Gpu.Uploads);                              // and it was the same
        Assert.Single(rig.Content.Loaded);
    }

    [Fact]
    public void ThumbnailsOverTheBudgetAreFreedOldestFirstThroughTheFrameAndNeverWhatTheFrameDraws()
    {
        // Each fake image is 8x8x4 = 256 bytes; the budget holds two.
        var rig = new Rig(new ThumbnailOptions { RunWorker = Now, ByteBudget = 600 });
        foreach (string name in new[] { "a", "b", "c" })
        {
            rig.Content.Set($"res://{name}.png", name);
        }

        rig.Settle("res://a.png");
        rig.Settle("res://a.png", "res://b.png");
        rig.Settle("res://b.png", "res://c.png");                      // a was not asked for since: it goes when c arrives and the budget is over

        Assert.Equal(ThumbnailState.Unknown, rig.Service.StateOf("res://a.png"));
        Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://b.png"));
        Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://c.png"));
        Assert.True(rig.Service.Bytes <= 600);
        FakeThumbnail evicted = rig.Gpu.Made[0];
        Assert.False(evicted.Disposed);                                // handed to the frame, not freed under it
        Assert.NotEmpty(rig.Deferred);
        Assert.Equal(256, rig.Service.RetiredBytes);                   // and still on the GPU until the frame has finished
        rig.FrameFinished();
        Assert.True(evicted.Disposed);
        Assert.Equal(0, rig.Service.RetiredBytes);
        Assert.Equal(2, rig.Service.TextureCount);

        // A budget smaller than one screenful is exceeded, not flickered: everything asked for in the frame stays.
        var small = new Rig(new ThumbnailOptions { RunWorker = Now, ByteBudget = 100 });
        small.Content.Set("res://a.png", "a");
        small.Content.Set("res://b.png", "b");
        small.Settle("res://a.png", "res://b.png");
        Assert.Equal(2, small.Service.TextureCount);
        Assert.All(small.Gpu.Made, t => Assert.False(t.Disposed));
        Assert.Empty(small.Deferred);
    }

    [Fact]
    public void TheRowsAreServedInTheOrderTheyWereAskedForAndARowThatScrolledAwayIsNeverStarted()
    {
        var rig = new Rig(new ThumbnailOptions { RunWorker = Now, MaxWorkers = 1, UploadsPerUpdate = 1 });
        foreach (string name in new[] { "a", "b", "c" })
        {
            rig.Content.Set($"res://{name}.png", name);
        }

        rig.Frame(["res://a.png", "res://b.png", "res://c.png"]);      // one worker: a starts, b and c wait their turn
        rig.Frame(["res://c.png"]);                                    // b scrolled out of view; c is on the screen
        rig.Frame(["res://c.png"]);
        rig.Frame(["res://c.png"]);

        Assert.Equal(["res://a.png@a", "res://c.png@c"], rig.Content.Loaded);
        Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://c.png"));
        Assert.Equal(ThumbnailState.Waiting, rig.Service.StateOf("res://b.png"));
    }

    [Fact]
    public void NoMoreThanTheBudgetOfModelsAreDrawnInAnUpdate()
    {
        var rig = new Rig(new ThumbnailOptions { RunWorker = Now, ModelsPerUpdate = 2, MaxWorkers = 8, MaxInFlight = 8 });
        rig.Kind = ThumbnailKind.Model;
        string[] paths = [.. Enumerable.Range(0, 5).Select(i => $"res://m{i}.glb")];
        foreach (string path in paths)
        {
            rig.Content.Set(path, "k", () => FakeThumbnailContent.Model(path));
        }

        rig.Frame(paths);                                              // loads start
        int before = rig.Gpu.Renders;
        rig.Frame(paths);                                              // loaded: at most two are drawn
        Assert.Equal(before + 2, rig.Gpu.Renders);
        rig.Frame(paths);
        Assert.Equal(before + 4, rig.Gpu.Renders);
        rig.Frame(paths);
        Assert.Equal(5, rig.Gpu.Renders);
    }

    [Fact]
    public void AFailedAssetShowsThePlaceholderIsLoggedOnceAndIsTriedAgainWithABackoff()
    {
        var sink = new CountingSink();
        Log.AddSink(sink);
        try
        {
            var rig = new Rig();
            int attempts = 0;
            rig.Content.Set("res://a.png", "v1", () => ++attempts <= 3 ? throw new ContentException("the file is damaged") : FakeThumbnailContent.Image(8));

            rig.Time = 0;
            rig.Frame(["res://a.png"]);
            rig.Frame(["res://a.png"]);                                // the failure is taken in
            Assert.Equal(ThumbnailState.Failed, rig.Service.StateOf("res://a.png"));
            Assert.True(rig.Ask("res://a.png").IsPlaceholder);
            Assert.Equal(1, attempts);

            rig.Time = 1;                                              // too soon: 2 seconds after the first failure
            rig.Frame(["res://a.png"]);
            rig.Frame(["res://a.png"]);
            Assert.Equal(1, attempts);

            rig.Time = 2.5;                                            // the second attempt, which fails; the next is 4 seconds on
            rig.Frame(["res://a.png"]);
            rig.Frame(["res://a.png"]);
            Assert.Equal(2, attempts);
            rig.Time = 5;
            rig.Frame(["res://a.png"]);
            rig.Frame(["res://a.png"]);
            Assert.Equal(2, attempts);

            rig.Time = 7;                                              // the third fails (8 seconds on); the fourth succeeds
            rig.Frame(["res://a.png"]);
            rig.Frame(["res://a.png"]);
            Assert.Equal(3, attempts);
            rig.Time = 20;
            rig.Settle("res://a.png");
            Assert.Equal(4, attempts);
            Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://a.png"));
            Assert.False(rig.Ask("res://a.png").IsPlaceholder);

            Assert.Equal(1, sink.Count("No thumbnail for res://a.png"));  // three failures, one line
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public void AChangedFileIsTriedAtOnceWhateverTheBackoffAndLogsAgain()
    {
        var sink = new CountingSink();
        Log.AddSink(sink);
        try
        {
            var rig = new Rig();
            rig.Content.Set("res://a.png", "v1", () => throw new ContentException("broken"));
            rig.Settle("res://a.png");
            Assert.Equal(ThumbnailState.Failed, rig.Service.StateOf("res://a.png"));

            rig.Content.Set("res://a.png", "v2", () => throw new ContentException("broken in another way"));
            rig.Content.Version++;
            rig.Time += 0.05;                                          // far before the retry of v1 would be due
            rig.Settle("res://a.png");
            Assert.Equal(["res://a.png@v1", "res://a.png@v2"], rig.Content.Loaded);
            Assert.Equal(2, sink.Count("No thumbnail for res://a.png"));

            rig.Content.Set("res://a.png", "v3");                      // fixed
            rig.Content.Version++;
            rig.Settle("res://a.png");
            Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://a.png"));
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public void AGpuThatFailsAThumbnailIsTriedAgainAndOneThatKeepsFailingIsGivenUpOn()
    {
        var rig = new Rig(new ThumbnailOptions { RunWorker = Now, MaxGpuFailures = 3 });
        rig.Content.Set("res://ok.png", "k");
        rig.Settle("res://ok.png");
        Assert.Equal(ThumbnailState.Ready, rig.Service.StateOf("res://ok.png"));

        rig.Gpu.Fails = () => true;
        foreach (string name in new[] { "a", "b", "c", "d" })
        {
            rig.Content.Set($"res://{name}.png", name);
        }

        rig.Settle("res://ok.png", "res://a.png", "res://b.png", "res://c.png", "res://d.png");
        Assert.True(rig.Service.GpuDisabled);
        int uploads = rig.Gpu.Uploads;
        Assert.Equal(4, uploads);                                      // the one that worked, then three that failed: the third was the last try
        Assert.Single(rig.Gpu.Made);

        // Given up: nothing more is asked of the GPU, and what was made is still drawn.
        rig.Gpu.Fails = null;
        rig.Content.Set("res://e.png", "e");
        rig.Settle("res://ok.png", "res://e.png");
        Assert.Equal(uploads, rig.Gpu.Uploads);
        Assert.False(rig.Ask("res://ok.png").IsPlaceholder);
        Assert.True(rig.Ask("res://e.png").IsPlaceholder);
    }

    [Fact]
    public void ARendererThatSaysItIsBrokenIsNotAskedAgain()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "a");
        rig.Gpu.Usable = false;
        rig.Settle("res://a.png");

        Assert.Equal(0, rig.Gpu.Uploads);
        Assert.Empty(rig.Content.Loaded);                              // nothing was even loaded
        Assert.True(rig.Ask("res://a.png").IsPlaceholder);
    }

    [Fact]
    public void WithNoGpuEveryRowHasItsPlaceholderAndNothingIsLoaded()
    {
        var rig = new Rig(gpu: false);
        rig.Content.Set("res://a.png", "a");

        rig.Settle("res://a.png");

        Assert.True(rig.Ask("res://a.png").IsPlaceholder);
        Assert.Empty(rig.Content.Loaded);
        Assert.Empty(rig.Content.Prepared);
        Assert.Equal(0, rig.Service.TextureCount);
        rig.Service.Dispose();                                         // closing it is fine too
    }

    [Fact]
    public void WhileTheProjectIsBusyNothingIsLoadedAndWhatIsCachedIsStillDrawn()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "a");
        rig.Content.Set("res://b.png", "b");
        rig.Settle("res://a.png");
        uint a = rig.Ask("res://a.png").Texture;

        for (int i = 0; i < 5; i++)
        {
            rig.Frame(["res://a.png", "res://b.png"], allowWork: false);   // an import is running
        }

        Assert.Equal(a, rig.Ask("res://a.png").Texture);
        Assert.True(rig.Ask("res://b.png").IsPlaceholder);
        Assert.Single(rig.Content.Loaded);

        rig.Settle("res://a.png", "res://b.png");                      // the import ended
        Assert.False(rig.Ask("res://b.png").IsPlaceholder);
    }

    [Fact]
    public void WithoutAFrameNothingIsPutOnTheGpuOrFreed()
    {
        var rig = new Rig(new ThumbnailOptions { RunWorker = Now, ByteBudget = 1 });
        rig.Content.Set("res://a.png", "a");
        rig.Frame(["res://a.png"], hasFrame: false);                   // the window is minimized
        rig.Frame(["res://a.png"], hasFrame: false);
        Assert.Equal(0, rig.Gpu.Uploads);

        rig.Settle("res://a.png");
        Assert.Equal(1, rig.Gpu.Uploads);
    }

    [Fact]
    public void AnAssetThatChangesWhileItIsBeingLoadedDropsWhatTheWorkerFoundAndLoadsTheNewVersion()
    {
        var work = new Queue<Action>();
        var rig = new Rig(new ThumbnailOptions { RunWorker = a => { work.Enqueue(a); return Task.CompletedTask; } });
        rig.Content.Set("res://a.png", "v1", () => FakeThumbnailContent.Image(8));

        rig.Frame(["res://a.png"]);                                    // the worker has v1 (not run yet)
        rig.Content.Set("res://a.png", "v2", () => FakeThumbnailContent.Image(16));
        rig.Content.Version++;
        rig.Frame(["res://a.png"]);                                    // v2 is the key now; the worker is still busy with v1
        while (work.Count > 0)
        {
            work.Dequeue()();
        }

        for (int i = 0; i < 3; i++)
        {
            rig.Frame(["res://a.png"]);
            while (work.Count > 0)
            {
                work.Dequeue()();
            }
        }

        Assert.Equal(1, rig.Gpu.Uploads);
        Assert.Equal(16, rig.Ask("res://a.png").Width);
    }

    [Fact]
    public void DisposingWaitsForTheGpuFreesEveryThumbnailAndAnswersWithPlaceholdersAfterwards()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "a");
        rig.Content.Set("res://b.png", "b");
        rig.Settle("res://a.png", "res://b.png");
        Assert.Equal(2, rig.Service.TextureCount);

        rig.Service.Dispose();

        Assert.All(rig.Gpu.Made, t => Assert.True(t.Disposed));
        int firstFree = rig.Gpu.Events.FindIndex(e => e.StartsWith("free", StringComparison.Ordinal));
        Assert.True(rig.Gpu.Events.IndexOf("wait") is var wait && wait >= 0 && wait < firstFree, "the GPU is waited for before anything is freed");
        Assert.True(rig.Ask("res://a.png").IsPlaceholder);
        rig.Service.Update(_ => { }, 100, true);                       // nothing happens, nothing is touched
        rig.Service.Dispose();                                         // a second time is fine
        Assert.Equal(2, rig.Gpu.Events.Count(e => e.StartsWith("free", StringComparison.Ordinal)));
    }

    [Fact]
    public void ClearingForgetsEverythingAndHandsTheTexturesToTheFrame()
    {
        var rig = new Rig();
        rig.Content.Set("res://a.png", "a");
        rig.Settle("res://a.png");

        rig.Service.Clear(rig.Defer);

        Assert.Equal(0, rig.Service.EntryCount);
        Assert.Equal(0, rig.Service.TextureCount);
        Assert.Equal(0, rig.Service.Bytes);
        Assert.Equal(ThumbnailState.Unknown, rig.Service.StateOf("res://a.png"));
    }

    [Fact]
    public void RowsWithoutAThumbnailKindGetTheirIconAndAreNeverRemembered()
    {
        var rig = new Rig();
        ThumbnailPicture picture = rig.Service.PictureOf("res://song.ogg", ThumbnailKind.Icon, BrowserIcon.Sound);

        Assert.True(picture.IsPlaceholder);
        Assert.Equal(BrowserIcon.Sound, picture.Icon);
        Assert.Equal(0, rig.Service.EntryCount);
        Assert.Equal(AssetThumbnails.IconFor(BrowserIcon.Sound), picture);
    }

    // ---- Workers never outlive what they read -------------------------------------------------------------------------------------------

    /// <summary>A service on real worker threads, with a load that runs <paramref name="load"/> after saying it has started.</summary>
    private static (ThumbnailService Service, FakeThumbnailGpu Gpu, ManualResetEventSlim Started) Running(Func<CancellationToken, ThumbnailPayload> load)
    {
        var gpu = new FakeThumbnailGpu();
        var content = new FakeThumbnailContent();
        var started = new ManualResetEventSlim();
        content.Set("res://a.png", "k", token =>
        {
            started.Set();
            return load(token);
        });
        var service = new ThumbnailService(content, () => gpu);
        _ = service.PictureOf("res://a.png", ThumbnailKind.Image, BrowserIcon.Texture);
        service.Update(_ => { }, 0, true);
        Assert.True(started.Wait(10_000, TestContext.Current.CancellationToken));
        return (service, gpu, started);
    }

    [Fact]
    public void DisposeStopsALoadingWorkerAndWaitsUntilItHasStopped()
    {
        bool finished = false;
        (ThumbnailService service, FakeThumbnailGpu gpu, ManualResetEventSlim started) = Running(token =>
        {
            _ = token.WaitHandle.WaitOne();                            // a load that waits for the stop...
            Thread.Sleep(300);                                         // ...and takes a moment to wind up
            finished = true;
            token.ThrowIfCancellationRequested();
            return FakeThumbnailContent.Image(8);
        });
        using (started)
        {
            service.Dispose();

            Assert.True(finished, "Dispose returned while the worker was still reading.");
            Assert.Equal(0, gpu.Uploads);                              // what it found, if it found anything, is dropped
            Assert.Equal(0, service.TextureCount);
        }
    }

    [Fact]
    public void DisposeWaitsPastTwoSecondsForAWorkerThatCannotBeInterrupted()
    {
        // A decode that is not interrupted: the files it reads must stay until it ends, however long that takes.
        bool finished = false;
        (ThumbnailService service, FakeThumbnailGpu gpu, ManualResetEventSlim started) = Running(_ =>
        {
            Thread.Sleep(2600);
            finished = true;
            return FakeThumbnailContent.Image(8);
        });
        using (started)
        {
            service.Dispose();

            Assert.True(finished, "Dispose gave up on a worker that was still reading.");
            Assert.Equal(0, gpu.Uploads);
        }
    }

    [Fact]
    public void CancellingLoadsWaitsForTheWorkersDoesNotCountThemAsFailuresAndStartsThemAgain()
    {
        bool cancelled = false;
        int calls = 0;
        (ThumbnailService service, FakeThumbnailGpu gpu, ManualResetEventSlim started) = Running(token =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = token.WaitHandle.WaitOne();
                cancelled = true;
                token.ThrowIfCancellationRequested();
            }

            return FakeThumbnailContent.Image(8);
        });
        using (started)
        {
            service.CancelLoads();

            Assert.True(cancelled);
            Assert.NotEqual(ThumbnailState.Failed, service.StateOf("res://a.png"));
            for (int i = 0; i < 400 && service.TextureCount == 0; i++)    // the same asset is loaded again, with a token that is not cancelled
            {
                _ = service.PictureOf("res://a.png", ThumbnailKind.Image, BrowserIcon.Texture);
                service.Update(_ => { }, i * 0.016, true);
                Thread.Sleep(5);
            }

            Assert.Equal(1, service.TextureCount);
            Assert.Equal(1, gpu.Uploads);
            service.Dispose();
        }
    }

    [Fact]
    public void AnAssetWhoseKeyWasNotLookedAtAgainAfterTheFilesChangedIsNotRetriedWithTheOldRequest()
    {
        var rig = new Rig(new ThumbnailOptions { RunWorker = Now, KeyChecksPerUpdate = 2, MaxWorkers = 4, MaxInFlight = 8 });
        rig.Content.Set("res://b.png", "b1", () => throw new InvalidOperationException("no"));
        rig.Frame(["res://b.png"]);
        rig.Frame(["res://b.png"]);                                    // it failed, and is due to be tried again in two seconds
        Assert.Equal(ThumbnailState.Failed, rig.Service.StateOf("res://b.png"));

        // The files change (the session is replaced): the old request reads files that may be gone, and the budget of key looks of this frame goes to x and y.
        rig.Content.Set("res://x.png", "x");
        rig.Content.Set("res://y.png", "y");
        rig.Content.Version++;
        rig.Time += 10;
        rig.Frame(["res://x.png", "res://y.png", "res://b.png"]);

        Assert.Single(rig.Content.Loaded, "res://b.png@b1");
    }

    // ---- The byte budget ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void WhatIsHandedToAFrameStillCountsAgainstTheBudgetUntilTheFrameHasFinished()
    {
        // Each fake image is 256 bytes; the budget holds two, and a new version of a picture is on the GPU beside the old one until the frame that may sample the old one is done.
        var rig = new Rig(new ThumbnailOptions { RunWorker = Now, ByteBudget = 600 });
        rig.Content.Set("res://a.png", "a1");
        rig.Content.Set("res://b.png", "b");
        rig.Settle("res://a.png", "res://b.png");
        Assert.Equal(512, rig.Service.Bytes);

        rig.Content.Set("res://a.png", "a2");
        rig.Content.Version++;
        for (int i = 0; i < 6; i++)
        {
            rig.Frame(["res://a.png"]);                                // the panel scrolled: b is not asked for any more
        }

        Assert.Equal(512, rig.Service.RetiredBytes);                   // the old a and the evicted b, until their frame is done
        Assert.Equal(ThumbnailState.Unknown, rig.Service.StateOf("res://b.png"));   // 512 live + 256 retired was over: the older b went (without the retired bytes counted it would have stayed)
        Assert.Equal(1, rig.Service.TextureCount);

        rig.FrameFinished();
        Assert.Equal(0, rig.Service.RetiredBytes);
    }

    private sealed class CountingSink : ILogSink
    {
        private readonly List<string> _lines = [];

        public int Count(string text)
        {
            lock (_lines)
            {
                return _lines.Count(l => l.Contains(text, StringComparison.Ordinal));
            }
        }

        public void Write(in LogEntry entry)
        {
            if (entry.Category == "Thumbnails")
            {
                lock (_lines)
                {
                    _lines.Add(entry.Message);
                }
            }
        }
    }
}
