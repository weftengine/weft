using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Diagnostics;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>Where a model of the <see cref="ModelLibrary"/> is on its way to the GPU.</summary>
public enum ModelState
{
    /// <summary>Nobody has asked for it yet (or the library has no renderer).</summary>
    Unloaded,

    /// <summary>A worker thread is reading and decoding the file.</summary>
    Loading,

    /// <summary>The file is decoded; the model waits for the render thread to put it on the GPU (a few a frame).</summary>
    Decoded,

    /// <summary>The model is on the GPU.</summary>
    Ready,

    /// <summary>The file did not load (it was logged once); not tried again until <see cref="ModelLibrary.Reload"/>.</summary>
    Failed,

    /// <summary>The model was on the GPU and was given back, because the GPU memory set aside for models was full and nobody had drawn it for a while. Asking for it again loads it again.</summary>
    Evicted,
}

/// <summary>What <see cref="ModelLibrary"/> holds and is doing, for the overlay and the profiler.</summary>
/// <param name="Unloaded">Models nobody has asked for.</param>
/// <param name="Loading">Models a worker is reading.</param>
/// <param name="Decoded">Models read, waiting for the GPU.</param>
/// <param name="Ready">Models on the GPU (those made in code included).</param>
/// <param name="Failed">Models whose file did not load.</param>
/// <param name="Evicted">Models given back to the GPU's memory.</param>
/// <param name="GpuBytes">What the models on the GPU take (their buffers and index ranges; the textures are the texture streamer's).</param>
/// <param name="BudgetBytes">What they may take before the ones nobody draws are given back.</param>
/// <param name="LoadsInFlight">Loads started and not yet turned into a model (including reloads of models that are drawn meanwhile).</param>
/// <param name="Evictions">How many models have been given back since the library was made.</param>
/// <param name="OverBudget">Whether the models take more than the budget although every one that could go has gone (the others were drawn lately, or were made in code).</param>
public readonly record struct ModelLibraryStats(int Unloaded, int Loading, int Decoded, int Ready, int Failed, int Evicted, ulong GpuBytes, ulong BudgetBytes, int LoadsInFlight, long Evictions, bool OverBudget);

/// <summary>
/// The models that entities draw (<see cref="ModelRenderer.Model"/> is an id from here; scripts see this as <c>models</c>). A model is loaded once per path whatever the number of entities
/// that show it, and reloaded in place when its file changes, so entities keep their id. Ids are never reused.
/// </summary>
/// <remarks>
/// Ids are handed out as soon as a path names a readable file, even before there is a GPU: a game's scripts run first and the renderer comes later (or never, in a headless run). A model is read on a worker thread the
/// first time something draws it after <see cref="Attach"/> and is put on the GPU by the render thread, a few a frame (<see cref="MaxModelCreationsPerFrame"/>): <see cref="Find"/> never waits, and the entity is not drawn
/// until its model is <see cref="ModelState.Ready"/>. A model nobody has drawn for a while is given back when the models take more than <see cref="GeometryBudgetBytes"/>. A file that does not load is logged once and
/// draws nothing until it is reloaded. Everything but the reading runs on the thread that renders. See <c>Docs/engine/graphics/model-streaming.md</c>.
/// </remarks>
[WeftClass]
public sealed partial class ModelLibrary : EngineObject, IDisposable
{
    private const int WorkerCount = 2;
    private const int StateCount = 6;

    private static readonly ProfilerPlot s_bytesPlot = Profiler.PlotName("Model GPU memory (MB)");
    private static readonly ProfilerPlot s_loadsPlot = Profiler.PlotName("Model loads in flight");
    private static readonly ProfilerPlot s_evictionsPlot = Profiler.PlotName("Model evictions");

    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _models = [];
    private readonly List<Entry> _decoded = [];
    private readonly int[] _stateCounts = new int[StateCount];
    private readonly List<LoadJob> _queue = [];
    private readonly object _queueLock = new();
    private readonly ConcurrentQueue<LoadResult> _results = new();
    private readonly ManualResetEventSlim _resultSignal = new(false);
    private Thread[]? _workers;
    private bool _stopping;
    private int _busy;
    private SceneRenderer? _renderer;
    private ContentOptions _options = new();
    private uint _next = 1;
    private long _frame;
    private ulong _gpuBytes;
    private ulong _budgetOverride;
    private long _evictions;
    private bool _overBudget;

    private sealed class Entry(string? path)
    {
        public string? Path { get; } = path;

        public GpuModel? Model { get; set; }

        public ModelState State { get; set; } = ModelState.Unloaded;

        /// <summary>The model's box, measured from the file when it is first asked for (a picking ray needs it with no GPU).</summary>
        public (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)? Bounds { get; set; }

        /// <summary>The boxes of the model's mesh instances, read from the file when they are first asked for (picking needs them with no GPU).</summary>
        public IReadOnlyList<ModelPart>? Parts { get; set; }

        /// <summary>The names of the model's materials, read from the file when they are first asked for (the inspector needs them with no GPU).</summary>
        public IReadOnlyList<string>? MaterialNames { get; set; }

        /// <summary>Cached skins and animation clips for headless evaluation before a GPU is attached.</summary>
        public (IReadOnlyList<SkinData> Skins, IReadOnlyList<AnimationClipData> Animations)? Animation { get; set; }

        /// <summary>The model's sockets, kept with <see cref="Animation"/>.</summary>
        public IReadOnlyList<ImportSocket> Sockets { get; set; } = [];

        /// <summary>The skeleton that the model names, kept with <see cref="Animation"/>.</summary>
        public AssetRef Skeleton { get; set; }

        /// <summary>What <see cref="SocketsOf"/> made of the model's sockets and its skeleton's, and what it was made from.</summary>
        public (SkinData? Skin, IReadOnlyList<ImportSocket> Own, int Version, IReadOnlyList<ImportSocket> List)? AllSockets { get; set; }

        /// <summary>What <see cref="JointsOf"/> made of the skin and the sockets it was made from.</summary>
        public (SkinData? Skin, IReadOnlyList<ImportSocket> Sockets, IReadOnlyList<Animation.ModelJoint> List)? Joints { get; set; }

        /// <summary>What <see cref="HumanoidOf"/> made of the skin and the skeleton it was made from.</summary>
        public (SkinData Skin, SkeletonAsset? Skeleton, HumanoidMap Map)? Humanoid { get; set; }

        /// <summary>What <see cref="SkeletonOf"/> found, and when (<see cref="SkeletonLibrary.Version"/>).</summary>
        public (AssetRef Reference, int Version, SkeletonAsset? Skeleton)? FoundSkeleton { get; set; }

        /// <summary>What <see cref="MovedJointsOf"/> made, as <see cref="Humanoid"/>.</summary>
        public (SkinData Skin, SkeletonAsset Skeleton, Animation.JointConstraints? Constraints, Animation.JointSprings? Springs)? MovedJoints { get; set; }

        /// <summary>What a worker read, until the render thread has made the model from it.</summary>
        public ModelData? Decoded { get; set; }

        /// <summary>The load in flight: its result is used only while it is still this one (a reload or a removal replaces it).</summary>
        public LoadJob? Job { get; set; }

        /// <summary>The last frame (<see cref="ModelLibrary"/>'s count) in which something asked for the model to draw.</summary>
        public long LastUsedFrame;
    }

    private enum JobState
    {
        Queued,
        Running,
        Cancelled,
    }

    private sealed class LoadJob(Entry entry, ContentOptions options)
    {
        public Entry Entry { get; } = entry;

        public ContentOptions Options { get; } = options;

        public int State;
    }

    private readonly record struct LoadResult(LoadJob Job, ModelData? Data, Exception? Error);

    /// <param name="files">Where models are read from.</param>
    /// <param name="content">Reads them (imported ones when there is an artifact).</param>
    public ModelLibrary(VirtualFileSystem files, ContentLoader content)
    {
        _files = files;
        _content = content;
        Animations = new Animation.AnimationLibrary(files, content);
        AnimationGraphs = new Animation.AnimationGraphLibrary(files, content);
        Skeletons = new Animation.SkeletonLibrary(files, content);
    }

    /// <summary>The clips that the models play from other files.</summary>
    public Animation.AnimationLibrary Animations { get; }

    /// <summary>The animation graphs that the characters play.</summary>
    public Animation.AnimationGraphLibrary AnimationGraphs { get; }

    /// <summary>The skeletons that the models share.</summary>
    public Animation.SkeletonLibrary Skeletons { get; }

    /// <summary>The names of joints and sockets that components hold as numbers.</summary>
    public Animation.JointNames Joints { get; } = new();

    /// <summary>True once models can be put on the GPU.</summary>
    public bool IsAttached => _renderer is not null;

    /// <summary>How many models have an id.</summary>
    public int Count => _models.Count;

    /// <summary>The virtual paths of the models loaded by path.</summary>
    public IReadOnlyCollection<string> Paths => _byPath.Keys;

    /// <summary>
    /// The most models a frame puts on the GPU (default 1): reading is on worker threads, but creating the buffers and sending the vertices is not, and a frame that made many would stall. A model that is on the GPU waits
    /// at most this many frames behind the others, the most recently asked for first.
    /// </summary>
    public int MaxModelCreationsPerFrame { get; set; } = 1;

    /// <summary>
    /// When a frame has put a model on the GPU and has spent more than this many milliseconds doing it, it makes no more (default 4). A model bigger than that still goes: the first of a frame always does.
    /// </summary>
    public double CreationBudgetMilliseconds { get; set; } = 4;

    /// <summary>For how many frames a model must have gone undrawn before it can be given back (default 300), and in any case it is not given back in the frame it was drawn or the one after.</summary>
    public int EvictAfterFrames { get; set; } = 300;

    /// <summary>
    /// What the models may take on the GPU (their buffers and index ranges, <see cref="GpuModel.GpuBytes"/>; not their textures), in bytes; 0 (the default) is a quarter of the GPU's memory. The setting
    /// <c>graphics.model_budget_mb</c> sets it, live. When the models take more, the ones that have not been drawn for <see cref="EvictAfterFrames"/> frames are given back, the longest undrawn first.
    /// </summary>
    public ulong GeometryBudgetBytes
    {
        get => _budgetOverride;
        set => _budgetOverride = value;
    }

    /// <summary>The budget in use: <see cref="GeometryBudgetBytes"/>, or a quarter of the GPU's memory (a quarter of 1 GiB when the API does not say), or 0 without a renderer.</summary>
    public ulong EffectiveBudgetBytes
    {
        get
        {
            if (_budgetOverride != 0)
            {
                return _budgetOverride;
            }

            if (_renderer is null)
            {
                return 0;
            }

            ulong local = _renderer.Device.DeviceLocalBytes;
            return (local == 0 ? 1UL << 30 : local) / 4;
        }
    }

    /// <summary>What the library holds and is doing.</summary>
    public ModelLibraryStats Stats => new(
        _stateCounts[(int)ModelState.Unloaded],
        _stateCounts[(int)ModelState.Loading],
        _stateCounts[(int)ModelState.Decoded],
        _stateCounts[(int)ModelState.Ready],
        _stateCounts[(int)ModelState.Failed],
        _stateCounts[(int)ModelState.Evicted],
        _gpuBytes,
        EffectiveBudgetBytes,
        _models.Values.Count(e => e.Job is not null),
        _evictions,
        _overBudget);

    /// <summary>Where model <paramref name="id"/> is on its way to the GPU; <see cref="ModelState.Unloaded"/> for an id the library does not know.</summary>
    public ModelState StateOf(uint id) => _models.TryGetValue(id, out Entry? entry) ? entry.State : ModelState.Unloaded;

    /// <summary>For tests: the worker threads that are running (none before the first load and after <see cref="Detach"/>).</summary>
    internal IReadOnlyList<Thread> WorkerThreads
    {
        get
        {
            lock (_queueLock)
            {
                return _workers ?? [];
            }
        }
    }

    /// <summary>For tests: called on a worker thread just before it reads a model, with its path.</summary>
    internal Action<string>? WorkerHook { get; set; }

    /// <summary>Lets models go on the GPU of <paramref name="renderer"/>; <paramref name="caps"/> are the compressed texture formats it samples.</summary>
    public void Attach(SceneRenderer renderer, TextureCaps caps)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        Detach();
        _renderer = renderer;
        _options = new ContentOptions { TextureCaps = caps };
        Animations.ReadsOnWorker = true;
    }

    /// <summary>
    /// Frees the GPU side (before the device goes away): the worker threads are stopped (a model they are reading is finished first, and thrown away) and the models are disposed. The ids stay, and the models come back on the next
    /// <see cref="Attach"/>.
    /// </summary>
    public void Detach()
    {
        StopWorkers();
        while (_results.TryDequeue(out _))
        {
        }

        foreach (Entry entry in _models.Values)
        {
            entry.Job = null;
            entry.Decoded = null;
            entry.Model?.Dispose();
            entry.Model = null;
            SetState(entry, ModelState.Unloaded);
        }

        _decoded.Clear();
        _gpuBytes = 0;
        _overBudget = false;
        _renderer = null;
        Animations.ReadsOnWorker = false;
    }

    private void SetState(Entry entry, ModelState state)
    {
        _stateCounts[(int)entry.State]--;
        entry.State = state;
        _stateCounts[(int)state]++;
    }

    /// <summary>
    /// The id of the model at <paramref name="path"/>, which is the same for every call with that path. <paramref name="path"/> may also be the <c>uid://…</c> of a model, which is the file that has it.
    /// The file has to exist (or, in a game that shipped only its imported artifacts, be an imported one); whether it is a model shows when it is first drawn.
    /// </summary>
    [Method]
    public uint Load(string path)
    {
        path = _content.ResolveAssetPath(path);
        string canonical = VfsPath.Normalize(path);
        if (_byPath.TryGetValue(canonical, out uint id))
        {
            return id;
        }

        if (!_files.FileExists(canonical) && _content.ArtifactPathFor(canonical) is null)
        {
            throw new System.IO.FileNotFoundException($"There is no model file at {path}.");
        }

        id = _next++;
        _models[id] = new Entry(canonical);
        _stateCounts[(int)ModelState.Unloaded]++;
        _byPath[canonical] = id;
        return id;
    }

    /// <summary>Puts a model made in code on the GPU and returns its id. There has to be a renderer (<see cref="Attach"/>). Such a model is never given back.</summary>
    public uint Add(ModelData model)
    {
        ArgumentNullException.ThrowIfNull(model);
        SceneRenderer renderer = _renderer ?? throw new InvalidOperationException("Attach a renderer first.");
        uint id = _next++;
        var entry = new Entry(null)
        {
            Model = renderer.CreateModel(model),
            Animation = (model.Skins, model.Animations),
            Sockets = model.Sockets,
            Skeleton = model.Skeleton,
            MaterialNames = [.. model.Materials.Select(m => m.Name)],
            State = ModelState.Ready,
            LastUsedFrame = _frame,
        };
        _models[id] = entry;
        _stateCounts[(int)ModelState.Ready]++;
        _gpuBytes += entry.Model.GpuBytes;
        return id;
    }

    /// <summary>
    /// The model with that id on the GPU, or null. It never waits: when the model is not <see cref="ModelState.Ready"/> yet (it was never asked for, or was given back) this starts reading it on a worker thread and returns
    /// null, and a caller that draws leaves the entity out of the frame until a later call finds it. Null also for an id the library does not know (0, or one that was removed), when there is no renderer, and for a file that does not
    /// load. Asking is what keeps a model from being given back: call it every frame the model is drawn. The model is put on the GPU by <see cref="BeginFrame"/> (a <see cref="RenderWorld"/> calls it each frame).
    /// </summary>
    public GpuModel? Find(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        entry.LastUsedFrame = _frame;
        if (entry.Model is null && entry.Job is null && entry.Decoded is null && entry.State is ModelState.Unloaded or ModelState.Evicted)
        {
            RequestLoad(entry);
        }

        return entry.Model;
    }

    /// <summary>
    /// As <see cref="Find"/>, but when the model is not on the GPU it is there when this returns (a load in flight is waited for, else the model is read and created here, which stalls the caller for as long as that takes), and a
    /// reload that is in flight is finished first, so that the model returned is the new one. For what needs the mesh now: a render that is compared with another, a thumbnail, a picture to keep.
    /// </summary>
    public GpuModel? FindBlocking(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        entry.LastUsedFrame = _frame;
        if (entry.Path is null || _renderer is null)
        {
            return entry.Model;
        }

        bool stolen = false;
        if (entry.Job is { } job)
        {
            if (Interlocked.CompareExchange(ref job.State, (int)JobState.Cancelled, (int)JobState.Queued) == (int)JobState.Queued)
            {
                entry.Job = null; // no worker has started it: it is read here instead
                stolen = true;
            }
            else
            {
                while (ReferenceEquals(entry.Job, job))
                {
                    _resultSignal.Reset();
                    Drain();
                    if (ReferenceEquals(entry.Job, job))
                    {
                        _resultSignal.Wait();
                    }
                }
            }
        }

        if (entry.Decoded is { } data)
        {
            Create(entry, data, null);
        }
        else if (stolen || (entry.Model is null && entry.State is not ModelState.Failed))
        {
            try
            {
                Create(entry, _content.LoadModel(entry.Path, _options), null);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Fail(entry, exception);
            }
        }

        return entry.Model;
    }

    private void Fail(Entry entry, Exception exception)
    {
        Log.Error("Models", $"{entry.Path} does not load: {exception.Message}");
        if (entry.Model is null)
        {
            SetState(entry, ModelState.Failed);
        }
    }

    // ---- Reading on workers ----------------------------------------------------------------------------------------------

    private void RequestLoad(Entry entry)
    {
        if (_renderer is null || entry.Path is null)
        {
            return;
        }

        if (entry.Job is { } older)
        {
            _ = Interlocked.CompareExchange(ref older.State, (int)JobState.Cancelled, (int)JobState.Queued);
        }

        var job = new LoadJob(entry, _options);
        entry.Job = job;
        if (entry.Model is null)
        {
            SetState(entry, ModelState.Loading);
        }

        lock (_queueLock)
        {
            _queue.Add(job);
            _busy++;
            if (_workers is null)
            {
                _stopping = false;
                _workers = new Thread[WorkerCount];
                for (int i = 0; i < _workers.Length; i++)
                {
                    _workers[i] = new Thread(Work) { IsBackground = true, Name = $"Model loading {i}" };
                    _workers[i].Start();
                }
            }

            Monitor.Pulse(_queueLock);
        }
    }

    private void Work()
    {
        while (true)
        {
            LoadJob job;
            lock (_queueLock)
            {
                while (_queue.Count == 0 && !_stopping)
                {
                    Monitor.Wait(_queueLock);
                }

                if (_stopping)
                {
                    return;
                }

                // The model asked for most recently first.
                int best = 0;
                for (int i = 1; i < _queue.Count; i++)
                {
                    if (Volatile.Read(ref _queue[i].Entry.LastUsedFrame) > Volatile.Read(ref _queue[best].Entry.LastUsedFrame))
                    {
                        best = i;
                    }
                }

                job = _queue[best];
                _queue.RemoveAt(best);
            }

            try
            {
                if (Interlocked.CompareExchange(ref job.State, (int)JobState.Running, (int)JobState.Queued) == (int)JobState.Queued)
                {
                    ModelData? data = null;
                    Exception? error = null;
                    try
                    {
                        WorkerHook?.Invoke(job.Entry.Path!);
                        data = _content.LoadModel(job.Entry.Path!, job.Options);
                        _ = Skeletons.Find(data.Skeleton); // read here, for no frame to do it
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        error = exception;
                    }

                    _results.Enqueue(new LoadResult(job, data, error));
                }
            }
            finally
            {
                lock (_queueLock)
                {
                    _busy--;
                    if (_busy == 0)
                    {
                        Monitor.PulseAll(_queueLock);
                    }
                }

                _resultSignal.Set();
            }
        }
    }

    private void StopWorkers()
    {
        Thread[]? workers;
        lock (_queueLock)
        {
            workers = _workers;
            _workers = null;
            _stopping = true;
            _queue.Clear();
            _busy = 0;
            Monitor.PulseAll(_queueLock);
        }

        if (workers is not null)
        {
            foreach (Thread worker in workers)
            {
                worker.Join();
            }
        }
    }

    /// <summary>Waits until every worker is idle and every load that was started has its result in the queue the next <see cref="BeginFrame"/> reads, and the clips of other files are read: tests wait on this instead of sleeping. False when <paramref name="timeout"/> passed first.</summary>
    public bool WaitForLoads(TimeSpan timeout)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        lock (_queueLock)
        {
            while (_busy > 0)
            {
                long left = deadline - Stopwatch.GetTimestamp();
                if (left <= 0 || !Monitor.Wait(_queueLock, TimeSpan.FromSeconds(left / (double)Stopwatch.Frequency)))
                {
                    return _busy == 0;
                }
            }
        }

        return Animations.WaitForReads(TimeSpan.FromSeconds(Math.Max(0, deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency));
    }

    // ---- The frame ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Once a frame, on the render thread, before the frame asks for its models (<see cref="RenderWorld"/> does it as it gathers): takes what the workers have read, puts up to <see cref="MaxModelCreationsPerFrame"/> of those
    /// models on the GPU, the most recently asked for first, swaps in reloaded models, and gives back the models nobody draws when the GPU memory for models is full. The GPU memory of a model that goes (given back, or
    /// replaced by a reload) is freed through <paramref name="retired"/> when it is not null: the renderer frees it when the frames in flight that may use it have finished. With null the device is waited for.
    /// </summary>
    /// <param name="retired">Where what a frame in flight may still use goes; the renderer frees it after those frames.</param>
    internal void BeginFrame(List<IDisposable>? retired)
    {
        _frame++;
        if (_renderer is null)
        {
            return;
        }

        Drain();
        CreateDecoded(retired);
        Evict(retired);
        Profiler.Plot(s_bytesPlot, _gpuBytes / (1024.0 * 1024.0));
        Profiler.Plot(s_loadsPlot, _stateCounts[(int)ModelState.Loading] + _stateCounts[(int)ModelState.Decoded]);
        Profiler.Plot(s_evictionsPlot, _evictions);
    }

    private void Drain()
    {
        while (_results.TryDequeue(out LoadResult result))
        {
            Entry entry = result.Job.Entry;
            if (!ReferenceEquals(entry.Job, result.Job))
            {
                continue; // reloaded again, removed or detached while it was read: the result is dropped
            }

            entry.Job = null;
            if (result.Data is not { } data)
            {
                Fail(entry, result.Error ?? new InvalidOperationException("The model was not read."));
                continue;
            }

            entry.Decoded = data;
            if (entry.Model is null)
            {
                SetState(entry, ModelState.Decoded);
            }

            _decoded.Add(entry);
        }
    }

    private void CreateDecoded(List<IDisposable>? retired)
    {
        if (_decoded.Count == 0)
        {
            return;
        }

        _decoded.Sort(static (a, b) => b.LastUsedFrame.CompareTo(a.LastUsedFrame));
        long start = Stopwatch.GetTimestamp();
        int made = 0;
        while (_decoded.Count > 0 && made < Math.Max(1, MaxModelCreationsPerFrame))
        {
            if (made > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds > CreationBudgetMilliseconds)
            {
                break;
            }

            Entry entry = _decoded[0];
            _decoded.RemoveAt(0);
            if (entry.Decoded is not { } data)
            {
                continue;
            }

            try
            {
                Create(entry, data, retired);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Fail(entry, exception);
            }

            made++;
        }
    }

    /// <summary>Puts the model on the GPU and makes it the entry's (a model it had is retired). The decoded data is let go.</summary>
    private void Create(Entry entry, ModelData data, List<IDisposable>? retired)
    {
        entry.Decoded = null;
        _decoded.Remove(entry);
        GpuModel fresh = _renderer!.CreateModel(data);
        GpuModel? old = entry.Model;
        entry.Model = fresh;
        _gpuBytes += fresh.GpuBytes;
        SetState(entry, ModelState.Ready);
        if (old is not null)
        {
            Retire(old, retired);
        }
    }

    private void Retire(GpuModel model, List<IDisposable>? retired)
    {
        _gpuBytes -= model.GpuBytes;
        if (retired is not null)
        {
            model.Retire(retired.Add);
        }
        else
        {
            model.Dispose();
        }
    }

    private void Evict(List<IDisposable>? retired)
    {
        ulong budget = EffectiveBudgetBytes;
        _overBudget = false;
        if (_gpuBytes <= budget)
        {
            return;
        }

        long minimumIdle = Math.Max(EvictAfterFrames, 2);
        var candidates = new List<Entry>();
        foreach (Entry entry in _models.Values)
        {
            if (entry.Path is not null && entry.Model is not null && entry.Job is null && entry.Decoded is null && _frame - entry.LastUsedFrame >= minimumIdle)
            {
                candidates.Add(entry);
            }
        }

        candidates.Sort(static (a, b) => a.LastUsedFrame.CompareTo(b.LastUsedFrame));
        foreach (Entry entry in candidates)
        {
            if (_gpuBytes <= budget)
            {
                break;
            }

            GpuModel model = entry.Model!;
            entry.Bounds = (model.BoundsMin, model.BoundsMax);
            entry.Parts = model.Parts;
            entry.MaterialNames = model.MaterialNames;
            entry.Animation = (model.Skins, model.Animations);
            entry.Sockets = model.Sockets;
            entry.Skeleton = model.Skeleton;
            entry.Model = null;
            Retire(model, retired);
            SetState(entry, ModelState.Evicted);
            _evictions++;
        }

        _overBudget = _gpuBytes > budget;
    }

    /// <summary>
    /// The box of the model in its own space, for picking and framing: from the model on the GPU when it is there, otherwise measured from the file once (the file is read, but nothing is put on the
    /// GPU). Null for an id the library does not know or a file that does not load.
    /// </summary>
    public (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)? BoundsOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return (onGpu.BoundsMin, onGpu.BoundsMax);
        }

        if (entry.Bounds is null && entry.State is not ModelState.Failed && entry.Path is not null && Read(entry) is { } data)
        {
            entry.Bounds = (data.BoundsMin, data.BoundsMax);
            entry.MaterialNames ??= [.. data.Materials.Select(m => m.Name)];
        }

        return entry.Bounds;
    }

    /// <summary>
    /// The names of the materials of model <paramref name="id"/>, in slot order (what <see cref="MaterialSlots"/> overrides one by one), or null for an id the library does not know or a file that does not
    /// load. From the model on the GPU when it is there, otherwise read from the file once (nothing is put on the GPU).
    /// </summary>
    public IReadOnlyList<string>? MaterialNamesOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return onGpu.MaterialNames;
        }

        if (entry.MaterialNames is null && entry.State is not ModelState.Failed && entry.Path is not null && Read(entry) is { } data)
        {
            entry.Bounds ??= (data.BoundsMin, data.BoundsMax);
            entry.MaterialNames = [.. data.Materials.Select(m => m.Name)];
        }

        return entry.MaterialNames;
    }

    /// <summary>
    /// The mesh instances of model <paramref name="id"/>, each with its box and the material slot it is drawn with, for finding what is under a pointer; null for an id the library does not know or a
    /// file that does not load. From the model on the GPU when it is there, otherwise read from the file once (nothing is put on the GPU).
    /// </summary>
    public IReadOnlyList<ModelPart>? PartsOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return onGpu.Parts;
        }

        if (entry.Parts is null && entry.State is not ModelState.Failed && entry.Path is not null && Read(entry) is { } data)
        {
            entry.Parts = ModelPart.Of(data);
            entry.Bounds ??= (data.BoundsMin, data.BoundsMax);
            entry.MaterialNames ??= [.. data.Materials.Select(m => m.Name)];
        }

        return entry.Parts;
    }

    /// <summary>How many material slots model <paramref name="id"/> has (the materials its meshes use, which a <see cref="MaterialSlots"/> can replace); 0 for a model that is not known or does not load.</summary>
    [Method]
    public int SlotCount(uint model) => MaterialNamesOf(model)?.Count ?? 0;

    /// <summary>The name of slot <paramref name="index"/> (counted from 0) of model <paramref name="model"/>: the name of its material in the file; an empty string for a slot it does not have.</summary>
    [Method]
    public string SlotName(uint model, int index) => MaterialNamesOf(model) is { } names && (uint)index < (uint)names.Count ? names[index] : "";

    /// <summary>The index (counted from 0) of the first slot of model <paramref name="model"/> that is called <paramref name="name"/>, or -1 when it has none.</summary>
    [Method]
    public int SlotIndex(uint model, string name)
    {
        if (MaterialNamesOf(model) is not { } names)
        {
            return -1;
        }

        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Makes the material <paramref name="material"/> (an id from <c>materials:load</c>; 0 puts the slot back) the one that slot <paramref name="slot"/> of the model of <paramref name="entity"/> is drawn with:
    /// adds the entity's <see cref="MaterialSlots"/> when it has none. <paramref name="slot"/> is a slot's name (the first slot that has it) or its index counted from 0. Returns false, and changes nothing,
    /// when the entity has no <see cref="ModelRenderer"/>, or the model has no such slot (or it is beyond the <see cref="MaterialSlots.Capacity"/> that can be overridden).
    /// </summary>
    [Method]
    public bool SetMaterialSlot(World world, Entity entity, Value slot, uint material)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!world.IsAlive(entity) || !world.TryGet(entity, out ModelRenderer renderer))
        {
            return false;
        }

        int index = slot.Kind == ValueKind.String ? SlotIndex(renderer.Model, slot.ToStringValue()) : slot.ToInt32();
        if (index < 0 || index >= MaterialSlots.Capacity || index >= SlotCount(renderer.Model))
        {
            return false;
        }

        ref MaterialSlots slots = ref world.Ensure<MaterialSlots>(entity);
        slots.Set(index, material);
        world.Modified<MaterialSlots>(entity);
        return true;
    }

    /// <summary>
    /// Returns the skins and animation clips of model <paramref name="id"/>, or <c>null</c> if the id is unknown or fails to load.
    /// Works both with a GPU attached and headlessly (loading from disk once if needed).
    /// </summary>
    public (IReadOnlyList<SkinData> Skins, IReadOnlyList<AnimationClipData> Animations)? AnimationDataOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return (onGpu.Skins, onGpu.Animations);
        }

        if (entry.Animation is null && entry.State is not ModelState.Failed && entry.Path is not null && Read(entry) is { } data)
        {
            entry.Bounds ??= (data.BoundsMin, data.BoundsMax);
            entry.MaterialNames ??= [.. data.Materials.Select(m => m.Name)];
            entry.Animation = (data.Skins, data.Animations);
            entry.Sockets = data.Sockets;
            entry.Skeleton = data.Skeleton;
        }

        return entry.Animation;
    }

    /// <summary>
    /// The attachment points of model <paramref name="id"/>, read with its skins and clips (<see cref="AnimationDataOf"/>): its own, then those of its skeleton (<see cref="SkeletonOf"/>) that have another name and, when they are on a joint,
    /// on one that the model has. None for an id the library does not know. The list is the same one until a socket may have changed.
    /// </summary>
    public IReadOnlyList<ImportSocket> SocketsOf(uint id)
    {
        if (AnimationDataOf(id) is not { } data || !_models.TryGetValue(id, out Entry? entry))
        {
            return [];
        }

        IReadOnlyList<ImportSocket> own = entry.Model?.Sockets ?? entry.Sockets;
        AssetRef reference = entry.Model?.Skeleton ?? entry.Skeleton;
        if (reference.IsEmpty)
        {
            return own;
        }

        SkinData? skin = data.Skins.Count > 0 ? data.Skins[0] : null;
        int version = Skeletons.Version;
        if (entry.AllSockets is not { } known || known.Version != version || !ReferenceEquals(known.Own, own) || !ReferenceEquals(known.Skin, skin))
        {
            entry.AllSockets = known = (skin, own, version, WithSkeleton(own, skin, Skeletons.Find(reference), entry.Path));
        }

        return known.List;
    }

    private static IReadOnlyList<ImportSocket> WithSkeleton(IReadOnlyList<ImportSocket> own, SkinData? skin, SkeletonAsset? skeleton, string? path)
    {
        if (skeleton is null || skeleton.Sockets.Count == 0)
        {
            return own;
        }

        List<ImportSocket> all = [.. own];
        List<string>? left = null;
        foreach (ImportSocket socket in skeleton.Sockets)
        {
            if (own.Any(mine => mine.Name == socket.Name))
            {
                continue;
            }

            if (socket.Node.Length == 0 || skin?.FindJoint(socket.Node) is >= 0)
            {
                all.Add(socket);
            }
            else
            {
                (left ??= []).Add($"'{socket.Name}' (on '{socket.Node}')");
            }
        }

        if (left is not null)
        {
            Log.Warn("Animation", $"{path} does not have the joints of some sockets of its skeleton, which are left out: {string.Join(", ", left)}.");
        }

        return all;
    }

    /// <summary>The skeleton (<c>.wskl</c>) that model <paramref name="id"/> shares with others: the one its import settings name. Null when it names none, when that does not load, and for an id the library does not know.</summary>
    public SkeletonAsset? SkeletonOf(uint id)
    {
        if (AnimationDataOf(id) is null || !_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        // Asked for each character in each frame: the file is not looked for again until one may have changed.
        AssetRef reference = entry.Model?.Skeleton ?? entry.Skeleton;
        int version = Skeletons.Version;
        if (entry.FoundSkeleton is not { } known || known.Version != version || known.Reference != reference)
        {
            entry.FoundSkeleton = known = (reference, version, Skeletons.Find(reference));
        }

        return known.Skeleton;
    }

    /// <summary>
    /// What the joints of model <paramref name="id"/> are in a person: as its skeleton says (<see cref="SkeletonOf"/>), and by their names for a model without one. <see cref="HumanoidMap.None"/> for a model without joints, for an id the
    /// library does not know, and while the model is being read.
    /// </summary>
    public HumanoidMap HumanoidOf(uint id)
    {
        if (IsReadingAnimationOf(id) || AnimationDataOf(id) is not { Skins: [{ Joints.Length: > 0 } skin, ..] } || !_models.TryGetValue(id, out Entry? entry))
        {
            return HumanoidMap.None;
        }

        SkeletonAsset? skeleton = SkeletonOf(id);
        if (entry.Humanoid is not { } known || !ReferenceEquals(known.Skin, skin) || !ReferenceEquals(known.Skeleton, skeleton))
        {
            entry.Humanoid = known = (skin, skeleton, skeleton?.HumanoidOf(skin) ?? HumanoidMap.Guess(skin));
        }

        return known.Map;
    }

    /// <summary>What the skeleton of model <paramref name="id"/> does with the joints of its skin, whatever is played: its constraints and its springs. Null for what it has none of.</summary>
    internal (Animation.JointConstraints? Constraints, Animation.JointSprings? Springs) MovedJointsOf(uint id)
    {
        if (SkeletonOf(id) is not { } skeleton || AnimationDataOf(id) is not { Skins: [{ } skin, ..] } || !_models.TryGetValue(id, out Entry? entry))
        {
            return default;
        }

        if (entry.MovedJoints is not { } known || !ReferenceEquals(known.Skin, skin) || !ReferenceEquals(known.Skeleton, skeleton))
        {
            var constraints = new Animation.JointConstraints(skeleton.Constraints, skin);
            var springs = new Animation.JointSprings(skeleton.Springs, skeleton.Colliders, skin);
            entry.MovedJoints = known = (skin, skeleton, constraints.Count > 0 ? constraints : null, springs.Count > 0 ? springs : null);
        }

        return (known.Constraints, known.Springs);
    }

    /// <summary>
    /// The joints and the sockets of model <paramref name="id"/>, for tools that show them or let a person choose one. Empty for a model without any, for an id the library does not know, and while the model is being read.
    /// </summary>
    public IReadOnlyList<Animation.ModelJoint> JointsOf(uint id)
    {
        if (IsReadingAnimationOf(id) || AnimationDataOf(id) is not { } data || !_models.TryGetValue(id, out Entry? entry))
        {
            return [];
        }

        SkinData? skin = data.Skins.Count > 0 ? data.Skins[0] : null;
        IReadOnlyList<ImportSocket> sockets = SocketsOf(id);
        if (entry.Joints is not { } known || !ReferenceEquals(known.Skin, skin) || !ReferenceEquals(known.Sockets, sockets))
        {
            entry.Joints = known = (skin, sockets, Animation.ModelJoint.ListOf(skin, sockets));
        }

        return known.List;
    }

    /// <summary>
    /// Whether the skins and clips of model <paramref name="id"/> are being read by a worker, which is asked for them when nobody has: what plays the model every frame waits for them instead of reading the file on its own
    /// thread. False when <see cref="AnimationDataOf"/> has them at hand, or when only it can read them (no GPU is attached, the model does not load).
    /// </summary>
    internal bool IsReadingAnimationOf(uint id)
    {
        if (_renderer is null || !_models.TryGetValue(id, out Entry? entry) || entry.Path is null || entry.Model is not null || entry.Animation is not null || entry.Decoded is not null || entry.State is ModelState.Failed)
        {
            return false;
        }

        if (entry.Job is null)
        {
            entry.LastUsedFrame = _frame;
            RequestLoad(entry);
        }

        return true;
    }

    /// <summary>The path the model <paramref name="id"/> was loaded from, or null for an id the library does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => _models.TryGetValue(id, out Entry? entry) ? entry.Path : null;

    /// <summary>The id of the model loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// Reads the model at <paramref name="path"/> again, if it has an id, and swaps it in under the same id. The reading is on a worker thread: the old model stays drawn until the new one is on the GPU (the frame that
    /// swaps it is the first to draw the new one), and when the file no longer loads the error is logged and the old model stays. The clips that other models play from the file are read again too. Returns false when neither the
    /// model nor a clip of it has an id.
    /// </summary>
    public bool Reload(string path)
    {
        string canonical = VfsPath.Normalize(path);
        bool clips = Animations.Reload(canonical);
        if (!_byPath.TryGetValue(canonical, out uint id))
        {
            return clips;
        }

        Entry entry = _models[id];
        entry.Animation = null;
        entry.Bounds = null;
        entry.Parts = null;
        entry.MaterialNames = null;
        entry.Decoded = null; // what was read from the old file
        _decoded.Remove(entry);
        if (entry.Job is { } job)
        {
            _ = Interlocked.CompareExchange(ref job.State, (int)JobState.Cancelled, (int)JobState.Queued);
            entry.Job = null;
        }

        if (entry.Model is not null)
        {
            RequestLoad(entry);
        }
        else
        {
            SetState(entry, ModelState.Unloaded); // not on the GPU: the next draw reads the new file
        }

        return true;
    }

    /// <summary>Frees a model; entities that still name its id draw nothing. A load of it that is in flight is thrown away when it is done. Returns false when there was none.</summary>
    public bool Remove(uint id)
    {
        if (!_models.Remove(id, out Entry? entry))
        {
            return false;
        }

        if (entry.Path is not null)
        {
            _byPath.Remove(entry.Path);
        }

        if (entry.Job is { } job)
        {
            _ = Interlocked.CompareExchange(ref job.State, (int)JobState.Cancelled, (int)JobState.Queued);
            entry.Job = null;
        }

        entry.Decoded = null;
        _decoded.Remove(entry);
        _stateCounts[(int)entry.State]--;
        if (entry.Model is { } model)
        {
            _gpuBytes -= model.GpuBytes;
            model.Dispose();
        }

        return true;
    }

    /// <summary>The model's data from the file, for what is asked of a model that is not on the GPU: what a worker read when it has, else the file read here once. Null (and the model failed) when it does not load.</summary>
    private ModelData? Read(Entry entry)
    {
        if (entry.Decoded is { } decoded)
        {
            return decoded;
        }

        try
        {
            // What the callers want is the meshes, bounds, parts and material names: the textures, which take most of a model's reading, are not decoded (the background load reads them).
            return _content.LoadModel(entry.Path!, new ContentOptions { TextureCaps = _options.TextureCaps, SkipTextures = true });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Fail(entry, exception);
            return null;
        }
    }

    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        Detach();
        _ = Animations.WaitForReads(TimeSpan.FromMinutes(1)); // the files it reads from go away next
        _models.Clear();
        _byPath.Clear();
        Array.Clear(_stateCounts);
        _resultSignal.Dispose();
    }
}
