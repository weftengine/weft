using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Materials;
using Weft.Core.Logging;
using Weft.Editor.Assets;

namespace Weft.Editor.Thumbnails;

/// <summary>A thumbnail on the GPU: a small image with a place in the bindless heap, which the asset browser draws. It is freed by <see cref="IDisposable.Dispose"/> only once no frame in flight reads it.</summary>
public interface IThumbnailTexture : IDisposable
{
    /// <summary>The index in the bindless heap (never 0).</summary>
    uint Index { get; }

    /// <summary>The width in pixels.</summary>
    int Width { get; }

    /// <summary>The height in pixels.</summary>
    int Height { get; }

    /// <summary>What the texture takes of the GPU's memory, for the cache's budget.</summary>
    long Bytes { get; }
}

/// <summary>A model that stays on the GPU to be drawn again and again, each time in the pose and from the side that is asked for: a preview that moves. Dispose it once no frame in flight draws its picture.</summary>
public interface ILiveModel : IDisposable
{
    /// <summary>The index in the bindless heap of the picture that was drawn last; 0 before the first.</summary>
    uint Picture { get; }

    /// <summary>Draws the model into the next picture.</summary>
    /// <param name="joints">The skinning matrices of its skeleton; none for the mesh as it is.</param>
    /// <param name="view">Where the camera is.</param>
    /// <exception cref="Exception">The model could not be drawn.</exception>
    void Draw(ReadOnlyMemory<Matrix4x4> joints, in ThumbnailView view);
}

/// <summary>What the service needs of the GPU, so that everything but the real renderer (<see cref="ThumbnailGpu"/>) is tested with a fake.</summary>
public interface IThumbnailGpu
{
    /// <summary>False once the renderer is broken or disposed: nothing more is asked of it.</summary>
    bool IsUsable { get; }

    /// <summary>Puts the pixels of <paramref name="bitmap"/> on the GPU.</summary>
    /// <exception cref="Exception">The GPU could not (out of memory, a lost device): the service shows the placeholder and tries again later.</exception>
    IThumbnailTexture Upload(ThumbnailBitmap bitmap);

    /// <summary>Draws <paramref name="model"/> into a new thumbnail, its first material shaded by <paramref name="shader"/> when there is one (a preview of a material with a custom shader).</summary>
    /// <exception cref="Exception">The model could not be put on the GPU or drawn.</exception>
    IThumbnailTexture Render(ModelData model, MaterialShader? shader = null);

    /// <summary>Puts <paramref name="model"/> on the GPU, to be drawn as often as its owner likes.</summary>
    /// <exception cref="Exception">The model could not be put on the GPU.</exception>
    ILiveModel Open(ModelData model);

    /// <summary>Returns when the GPU has finished everything this renderer submitted and every frame that samples its textures.</summary>
    void WaitIdle();
}

/// <summary>What a worker loaded for a thumbnail: the pixels of an image, or the model to draw (a model of the project, or the sphere of a material).</summary>
public sealed class ThumbnailPayload
{
    /// <summary>The pixels, for an <see cref="ThumbnailKind.Image"/>.</summary>
    public ThumbnailBitmap? Bitmap { get; init; }

    /// <summary>The model to draw, for a <see cref="ThumbnailKind.Model"/> or a <see cref="ThumbnailKind.Material"/>.</summary>
    public ModelData? Model { get; init; }

    /// <summary>The custom shader of the material to draw, for a <see cref="ThumbnailKind.Material"/> that has one.</summary>
    public MaterialShader? Shader { get; init; }
}

/// <summary>
/// What it takes to make the thumbnail of one asset, as it is now.
/// </summary>
/// <param name="Key">Says which version of the asset this is: the same key means the same thumbnail, a different one means the asset changed (it was edited, imported again or moved over) and the thumbnail is made again.</param>
/// <param name="Load">
/// Loads the asset's data on a worker thread. It touches nothing the main thread uses. The token is cancelled when the project is about to close or to replace its files: the load stops as soon as it can (between its steps,
/// and inside the decoding where the decoder allows) by throwing <see cref="OperationCanceledException"/>, because the files it reads are disposed once the service has waited for it (<see cref="ThumbnailService.Dispose"/>).
/// </param>
public sealed record ThumbnailRequest(string Key, Func<CancellationToken, ThumbnailPayload> Load);

/// <summary>Where the thumbnails of a project get their data.</summary>
public interface IThumbnailContent
{
    /// <summary>Changes whenever files of the project may have changed (the hot reloader saw changes, an import ended, the session was replaced): the keys of the assets are looked at again.</summary>
    int Version { get; }

    /// <summary>Called on the main thread: the key of the asset at <paramref name="path"/> and the way to load it, or null when it cannot be read (it is gone). Cheap: it looks at timestamps, it does not read the asset.</summary>
    ThumbnailRequest? Prepare(string path, ThumbnailKind kind);
}

/// <summary>Where the thumbnail of an asset stands.</summary>
public enum ThumbnailState
{
    /// <summary>Nothing was asked for this asset.</summary>
    Unknown,

    /// <summary>Asked for, not started: it waits its turn (or its key is not looked at yet).</summary>
    Waiting,

    /// <summary>A worker is loading its data, or the data waits to go to the GPU.</summary>
    Working,

    /// <summary>The thumbnail is there and current.</summary>
    Ready,

    /// <summary>It could not be made; the placeholder is shown and it is tried again after a delay (see <see cref="ThumbnailRetry"/>), or when the asset changes.</summary>
    Failed,

    /// <summary>The asset has nothing to draw (a model file that holds animation clips and no mesh): the icon stays.</summary>
    Empty,
}

/// <summary>When a thumbnail that could not be made is tried again.</summary>
public static class ThumbnailRetry
{
    /// <summary>The longest wait, in seconds.</summary>
    public const double MaxSeconds = 300;

    /// <summary>The seconds to wait after the <paramref name="failures"/>th failure in a row: 2, 4, 8, and so on up to <see cref="MaxSeconds"/>.</summary>
    public static double DelayAfter(int failures) => failures <= 0 ? 0 : Math.Min(MaxSeconds, Math.Pow(2, Math.Min(failures, 20)));
}

/// <summary>How much the service does and keeps.</summary>
public sealed class ThumbnailOptions
{
    /// <summary>
    /// The most GPU memory the thumbnails keep, in bytes: the pictures of the thumbnails in use, plus the ones that were replaced or evicted and wait for the frame that may still sample them to finish
    /// (<see cref="ThumbnailService.RetiredBytes"/>: they are still on the GPU, so they count). When it is over, the ones asked for longest ago go (a thumbnail the current frame draws never does).
    /// </summary>
    public long ByteBudget { get; init; } = 48L * 1024 * 1024;

    /// <summary>The most assets remembered, with or without a picture (an entry that failed costs no GPU memory but is remembered, so that it is not tried every frame).</summary>
    public int MaxEntries { get; init; } = 4096;

    /// <summary>The most model and material thumbnails drawn in one <see cref="ThumbnailService.Update"/>. One costs a model upload and a render: a frame's share of time, no more.</summary>
    public int ModelsPerUpdate { get; init; } = 2;

    /// <summary>The most image thumbnails put on the GPU in one update (an upload of a few kilobytes).</summary>
    public int UploadsPerUpdate { get; init; } = 8;

    /// <summary>The most keys looked at in one update (each looks at the file's timestamps; a material also reads its document).</summary>
    public int KeyChecksPerUpdate { get; init; } = 48;

    /// <summary>After this many seconds of GPU work in one update no more is started (at least one thumbnail is always done, or none would ever be).</summary>
    public double GpuSecondsPerUpdate { get; init; } = 0.008;

    /// <summary>The most assets being loaded at once by workers.</summary>
    public int MaxWorkers { get; init; } = 2;

    /// <summary>The most assets that are loading or loaded and waiting for the GPU: what bounds the memory of decoded models and images.</summary>
    public int MaxInFlight { get; init; } = 6;

    /// <summary>This many GPU failures in a row and the service stops asking the GPU for anything (the placeholders stay).</summary>
    public int MaxGpuFailures { get; init; } = 5;

    /// <summary>Starts a worker. The default is the thread pool; a test runs it at once, to be deterministic.</summary>
    public Func<Action, Task> RunWorker { get; init; } = static work => Task.Run(work);
}

/// <summary>
/// The thumbnails of the asset browser: it keeps one picture per asset that was asked for, makes them a few at a time without stopping the interface, and frees what is not used. It belongs to a project (what it
/// loads and when it is out of date come from <see cref="IThumbnailContent"/>), and borrows the GPU from <see cref="IThumbnailGpu"/>, which belongs to the editor.
/// <para>
/// <b>How a thumbnail is made.</b> The panel asks for the pictures of the rows it draws, every frame (<see cref="PictureOf"/>, which never waits: it returns the placeholder until the thumbnail is there). Once a frame,
/// <see cref="Update"/> (1) takes in what workers finished, (2) looks at the key of the rows that were asked for (a changed key means the asset changed), (3) starts workers for those that need one, in the order the
/// panel asked, which is the order they are on the screen, and never for a row that scrolled away before its turn, (4) puts what was loaded on the GPU, a few at a time (images are decoded and made smaller on a
/// worker, models and materials are loaded there and drawn by the renderer here), (5) frees the thumbnails that are over the budget.
/// </para>
/// <para>
/// <b>Failures.</b> An asset that cannot be loaded or drawn shows its placeholder, is logged once (per version of the asset), and is tried again after 2, 4, 8… seconds (<see cref="ThumbnailRetry"/>), or at once
/// when its file changes. A GPU that fails <see cref="ThumbnailOptions.MaxGpuFailures"/> times in a row, or says it is broken, is not asked again. With no GPU at all (headless) nothing is loaded and every row has its placeholder.
/// </para>
/// <para>
/// <b>Lifetime.</b> A thumbnail that is replaced or evicted goes to <c>defer</c> (the frame's own deferred disposal), so that it is freed only when the frame that may still sample it has finished. <see cref="Dispose"/> waits
/// for the GPU and frees everything at once: it is for a project that closes, with no frame in flight that draws it. Until then the bytes of a texture handed to <c>defer</c> count against the budget
/// (<see cref="RetiredBytes"/>). The workers read the project's files, so <see cref="Dispose"/> and <see cref="CancelLoads"/> stop them (the token of <see cref="ThumbnailRequest.Load"/>) and wait for every one
/// before the files go. Everything runs on the main thread except the workers' loading.
/// </para>
/// </summary>
public sealed class ThumbnailService : IDisposable
{
    private const string LogCategory = "Thumbnails";

    private sealed class Entry(string path, ThumbnailKind kind)
    {
        public string Path { get; } = path;

        public ThumbnailKind Kind { get; } = kind;

        public IThumbnailTexture? Texture;

        /// <summary>The key of the version that <see cref="Texture"/> shows.</summary>
        public string? Key;

        /// <summary>The key of the asset as it is now, from the last look; the texture is out of date when it differs from <see cref="Key"/>.</summary>
        public string? TargetKey;

        public ThumbnailRequest? Request;
        public int CheckedVersion = -1;
        public long LastUsed = -1;
        public long WantedAt = -1;
        public bool Loading;
        public ThumbnailPayload? Loaded;
        public string? LoadedKey;
        public string? FailedKey;

        /// <summary>The key of the version that has nothing to draw: a model file with clips alone.</summary>
        public string? EmptyKey;
        public int Failures;
        public double RetryAt;
        public string? LoggedKey;
        public bool Removed;
    }

    private readonly record struct Completion(Entry Entry, string Key, ThumbnailPayload? Payload, Exception? Error);

    private readonly IThumbnailContent _content;
    private readonly Func<IThumbnailGpu?> _gpuSource;
    private readonly ThumbnailOptions _options;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Completion> _completed = new();
    private readonly List<Entry> _wanted = [];
    private readonly List<Entry> _loaded = [];
    private readonly List<Task> _tasks = [];
    private CancellationTokenSource _cancel = new();
    private long _frame;
    private long _bytes;
    private long _retiredBytes;
    private double _lastNow;
    private int _loading;
    private int _gpuFailures;
    private IThumbnailGpu? _gpu;
    private bool _gpuDisabled;
    private bool _disposed;

    /// <param name="content">Where the assets' keys and data come from.</param>
    /// <param name="gpuSource">Gives the GPU when work needs it (null when the machine has none: the placeholders stay). Asked only when there is something to make.</param>
    /// <param name="options">The limits; null for the defaults.</param>
    public ThumbnailService(IThumbnailContent content, Func<IThumbnailGpu?> gpuSource, ThumbnailOptions? options = null)
    {
        _content = content ?? throw new ArgumentNullException(nameof(content));
        _gpuSource = gpuSource ?? throw new ArgumentNullException(nameof(gpuSource));
        _options = options ?? new ThumbnailOptions();
    }

    /// <summary>The assets the service remembers.</summary>
    public int EntryCount => _entries.Count;

    /// <summary>How many thumbnails are on the GPU.</summary>
    public int TextureCount => _entries.Values.Count(e => e.Texture is not null);

    /// <summary>The GPU memory the thumbnails in use take (see <see cref="RetiredBytes"/> for what is on its way out).</summary>
    public long Bytes => _bytes;

    /// <summary>
    /// The GPU memory of the thumbnails that were handed to a frame to be freed (replaced by a new version, or evicted) and are not freed yet: a frame in flight may still sample them, so they stay on the GPU until
    /// it has finished. <see cref="ThumbnailOptions.ByteBudget"/> covers <see cref="Bytes"/> and this together. It only counts the thumbnail's picture (<see cref="IThumbnailTexture.Bytes"/>): the staging buffer of an
    /// upload lives until the end of its own frame, and a drawn model until a few thumbnails later (<see cref="ThumbnailGpu"/>), both short and bounded by the per-update limits, so they are not counted.
    /// </summary>
    public long RetiredBytes => Interlocked.Read(ref _retiredBytes);

    /// <summary>The GPU was given up on: it failed too many times in a row, or said it was broken. The thumbnails already made stay; no new one is.</summary>
    public bool GpuDisabled => _gpuDisabled;

    /// <summary>Where the thumbnail of <paramref name="path"/> stands.</summary>
    public ThumbnailState StateOf(string path)
    {
        if (!_entries.TryGetValue(path, out Entry? entry))
        {
            return ThumbnailState.Unknown;
        }

        if (entry.TargetKey is not null && entry.TargetKey == entry.FailedKey)
        {
            return ThumbnailState.Failed;
        }

        if (entry.TargetKey is not null && entry.TargetKey == entry.EmptyKey)
        {
            return ThumbnailState.Empty;
        }

        if (entry.Texture is not null && (entry.TargetKey is null || entry.TargetKey == entry.Key))
        {
            return ThumbnailState.Ready;
        }

        return entry.Loading || entry.Loaded is not null ? ThumbnailState.Working : ThumbnailState.Waiting;
    }

    /// <summary>
    /// What to draw for the asset at <paramref name="path"/> this frame: its thumbnail when there is one (an out-of-date one is kept until the new one is ready, so a tile does not flash), otherwise the placeholder of
    /// <paramref name="icon"/>. Call it for the rows that are on the screen, in the order they are drawn: it is the request for their thumbnails, and the order is the order they are made in. Never waits.
    /// </summary>
    public ThumbnailPicture PictureOf(string path, ThumbnailKind kind, BrowserIcon icon)
    {
        if (kind == ThumbnailKind.Icon || _disposed)
        {
            return AssetThumbnails.IconFor(icon);
        }

        if (!_entries.TryGetValue(path, out Entry? entry))
        {
            entry = new Entry(path, kind);
            _entries[path] = entry;
        }

        entry.LastUsed = _frame;
        if (entry.WantedAt != _frame)
        {
            entry.WantedAt = _frame;
            _wanted.Add(entry);
        }

        return entry.Texture is { } texture ? new ThumbnailPicture(texture.Index, texture.Width, texture.Height, icon) : AssetThumbnails.IconFor(icon);
    }

    /// <summary>
    /// Once a frame, after the panels asked for their pictures and before the frame is submitted: takes in what the workers finished, starts more work for what was asked for, puts a few thumbnails on the GPU and frees
    /// those over the budget.
    /// </summary>
    /// <param name="defer">Disposes a thumbnail when the GPU has finished the frame being recorded (<c>Frame.Defer</c>); null when there is no frame (the window is minimized): nothing is put on the GPU or freed then.</param>
    /// <param name="now">The time in seconds, from any clock that only goes forward (the retry delays are measured on it).</param>
    /// <param name="allowWork">False while the project must not be touched (an import is running, the game is playing): what is cached is kept and drawn, nothing is loaded.</param>
    public void Update(Action<IDisposable>? defer, double now, bool allowWork)
    {
        if (_disposed)
        {
            return;
        }

        List<Entry> wanted = [.. _wanted];
        _wanted.Clear();
        _lastNow = now;
        TakeCompleted(now);

        if (allowWork && (wanted.Count > 0 || _loaded.Count > 0) && !_gpuDisabled && Gpu() is { IsUsable: true })
        {
            CheckKeys(wanted);
            StartWorkers(wanted, now);
            if (defer is not null)
            {
                PutOnGpu(defer, now);
            }
        }

        if (defer is not null)
        {
            Evict(defer);
        }

        _frame++;
    }

    // ---- Steps of an update ------------------------------------------------------------------------------------------------------------

    private void TakeCompleted(double now)
    {
        while (_completed.TryDequeue(out Completion done))
        {
            Entry entry = done.Entry;
            entry.Loading = false;
            _loading--;
            if (entry.Removed || _disposed || done.Error is OperationCanceledException)
            {
                continue; // a cancelled load is not a failure: the next look starts it again
            }

            if (done.Error is not null)
            {
                Fail(entry, done.Key, done.Error.Message, now);
            }
            else if (done.Key == entry.TargetKey)
            {
                entry.Loaded = done.Payload;
                entry.LoadedKey = done.Key;
                _loaded.Add(entry);
            }

            // else: the asset changed while it was loaded; the next look starts the load of the new version.
        }
    }

    private void CheckKeys(List<Entry> wanted)
    {
        int version = _content.Version;
        int budget = _options.KeyChecksPerUpdate;
        foreach (Entry entry in wanted)
        {
            if (entry.CheckedVersion == version)
            {
                continue;
            }

            if (budget-- <= 0)
            {
                break;
            }

            ThumbnailRequest? request = null;
            try
            {
                request = _content.Prepare(entry.Path, entry.Kind);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Warn(LogCategory, $"{entry.Path}: {e.Message}");
            }

            entry.CheckedVersion = version;
            entry.Request = request;
            entry.TargetKey = request?.Key;
            if (request is null || request.Key != entry.FailedKey)
            {
                entry.FailedKey = null;
                entry.Failures = 0;
            }
        }
    }

    private void StartWorkers(List<Entry> wanted, double now)
    {
        foreach (Entry entry in wanted)
        {
            if (_loading >= _options.MaxWorkers || _loading + _loaded.Count >= _options.MaxInFlight)
            {
                break;
            }

            if (entry.Loading || entry.CheckedVersion != _content.Version || entry.Request is not { } request || entry.TargetKey is null || entry.TargetKey == entry.Key
                || (entry.TargetKey == entry.LoadedKey && entry.Loaded is not null) || (entry.TargetKey == entry.FailedKey && now < entry.RetryAt) || entry.TargetKey == entry.EmptyKey)
            {
                continue;
            }

            entry.Loading = true;
            _loading++;
            Entry started = entry;
            string key = request.Key;
            Func<CancellationToken, ThumbnailPayload> load = request.Load;
            CancellationToken token = _cancel.Token;
            Task task;
            try
            {
                task = _options.RunWorker(() =>
                {
                    ThumbnailPayload? payload = null;
                    Exception? error = null;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        payload = load(token);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        error = token.IsCancellationRequested ? new OperationCanceledException(token) : e;      // whatever it failed with after the stop is the stop's doing
                    }

                    _completed.Enqueue(new Completion(started, key, payload, error));
                });
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _completed.Enqueue(new Completion(started, key, null, e));
                continue;
            }

            _tasks.RemoveAll(t => t.IsCompleted);
            _tasks.Add(task);
        }
    }

    /// <summary>The GPU, asked for only when something needs it, and remembered so that a close can wait for it.</summary>
    private IThumbnailGpu? Gpu()
    {
        IThumbnailGpu? gpu = _gpuSource();
        if (gpu is not null)
        {
            _gpu = gpu;
        }

        return gpu;
    }

    private void PutOnGpu(Action<IDisposable> defer, double now)
    {
        if (_loaded.Count == 0)
        {
            return;
        }

        IThumbnailGpu? gpu = _gpuDisabled ? null : Gpu();
        int models = 0;
        int uploads = 0;
        long start = Stopwatch.GetTimestamp();
        var keep = new List<Entry>();
        foreach (Entry entry in _loaded)
        {
            if (entry.Removed || entry.Loaded is null || entry.LoadedKey != entry.TargetKey)
            {
                entry.Loaded = null;
                continue;
            }

            if (gpu is not { IsUsable: true } || _gpuDisabled)
            {
                entry.Loaded = null;
                continue;
            }

            ThumbnailPayload payload = entry.Loaded;
            bool isModel = payload.Model is not null;
            bool timeUp = (models + uploads) > 0 && (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency > _options.GpuSecondsPerUpdate;
            if (timeUp || (isModel ? models >= _options.ModelsPerUpdate : uploads >= _options.UploadsPerUpdate))
            {
                keep.Add(entry);
                continue;
            }

            string key = entry.LoadedKey!;
            if (payload.Model is { Instances.Count: 0 })
            {
                entry.Loaded = null;
                entry.EmptyKey = key;
                if (entry.Texture is { } gone)
                {
                    _bytes -= gone.Bytes;
                    Hand(gone, defer);
                    entry.Texture = null;
                    entry.Key = null;
                }

                continue;
            }

            IThumbnailTexture? texture = null;
            try
            {
                texture = payload.Model is { } model ? gpu.Render(model, payload.Shader) : gpu.Upload(payload.Bitmap ?? throw new InvalidOperationException("The thumbnail has no data."));
                _gpuFailures = 0;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Fail(entry, key, e.Message, now);
                if (++_gpuFailures >= _options.MaxGpuFailures || !gpu.IsUsable)
                {
                    _gpuDisabled = true;
                    Log.Error(LogCategory, "The GPU failed to make thumbnails; the asset browser shows icons from now on.");
                }
            }

            if (isModel)
            {
                models++;
            }
            else
            {
                uploads++;
            }

            entry.Loaded = null;
            if (texture is null)
            {
                continue;
            }

            if (entry.Texture is { } old)
            {
                _bytes -= old.Bytes;
                Hand(old, defer);
            }

            entry.Texture = texture;
            entry.Key = key;
            entry.FailedKey = null;
            entry.Failures = 0;
            _bytes += texture.Bytes;
        }

        _loaded.Clear();
        _loaded.AddRange(keep);
    }

    private void Evict(Action<IDisposable> defer)
    {
        // What waits for a frame to free it is still on the GPU: the thumbnails in use get what the budget leaves of it.
        long allowed = Math.Max(0, _options.ByteBudget - RetiredBytes);
        if (_bytes <= allowed && _entries.Count <= _options.MaxEntries)
        {
            return;
        }

        // The ones asked for longest ago first; what this frame's panels asked for stays (a budget smaller than one screenful of tiles is exceeded rather than flickered).
        foreach (Entry entry in _entries.Values.Where(e => e.LastUsed < _frame && !e.Loading).OrderBy(e => e.LastUsed).ToList())
        {
            if (_bytes <= allowed && _entries.Count <= _options.MaxEntries)
            {
                break;
            }

            if (entry.Texture is null && _entries.Count <= _options.MaxEntries)
            {
                continue; // it frees nothing of the GPU's memory; only the number of entries is over
            }

            Retire(entry, defer);
            _ = _entries.Remove(entry.Path);
        }
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------------------------

    private void Retire(Entry entry, Action<IDisposable>? defer)
    {
        entry.Removed = true;
        entry.Loaded = null;
        if (entry.Texture is { } texture)
        {
            _bytes -= texture.Bytes;
            entry.Texture = null;
            if (defer is not null)
            {
                Hand(texture, defer);
            }
            else
            {
                _gpu?.WaitIdle();
                texture.Dispose();
            }
        }
    }

    /// <summary>Gives a texture to the frame to free, and counts its bytes as retired until the frame does.</summary>
    private void Hand(IThumbnailTexture texture, Action<IDisposable> defer)
    {
        _ = Interlocked.Add(ref _retiredBytes, texture.Bytes);
        defer(new RetiredTexture(texture, this));
    }

    /// <summary>A texture on its way out: freeing it (by the frame, on whichever thread it runs the deferred disposals) takes its bytes off <see cref="RetiredBytes"/> once.</summary>
    private sealed class RetiredTexture(IThumbnailTexture texture, ThumbnailService owner) : IDisposable
    {
        private int _freed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _freed, 1) != 0)
            {
                return;
            }

            try
            {
                texture.Dispose();
            }
            finally
            {
                _ = Interlocked.Add(ref owner._retiredBytes, -texture.Bytes);
            }
        }
    }

    /// <summary>Waits for every worker that was started: they were told to stop (<see cref="_cancel"/>), and what a worker cannot be interrupted in (one decode of one image, bounded by the size limits) ends by itself.</summary>
    private void JoinWorkers()
    {
        Task[] tasks = [.. _tasks];
        _tasks.Clear();
        try
        {
            if (!Task.WaitAll(tasks, TimeSpan.FromSeconds(2)))
            {
                // Not given up on: the files these read go when the caller goes on, so they are waited for as long as it takes.
                Log.Warn(LogCategory, "A thumbnail is still loading; the project waits for it before it closes its files.");
                Task.WaitAll(tasks);
            }
        }
        catch (AggregateException)
        {
            // A worker's own failure was reported when it ended; it is not waited for any more.
        }
    }

    /// <summary>
    /// Stops the loads that are running and waits for them, so that the files they read can be disposed: call it before the project's files are (a session that is replaced, <c>EditorProject.SessionReplacing</c>).
    /// What was loaded is dropped (the next frame asks again, with the new files' keys); the thumbnails already made stay.
    /// </summary>
    public void CancelLoads()
    {
        if (_disposed)
        {
            return;
        }

        _cancel.Cancel();
        JoinWorkers();
        _cancel.Dispose();
        _cancel = new CancellationTokenSource();
        TakeCompleted(_lastNow);
        foreach (Entry entry in _loaded)
        {
            entry.Loaded = null;
        }

        _loaded.Clear();
    }

    private static void Fail(Entry entry, string key, string message, double now)
    {
        entry.FailedKey = key;
        entry.Failures++;
        entry.RetryAt = now + ThumbnailRetry.DelayAfter(entry.Failures);
        if (entry.LoggedKey != key)
        {
            entry.LoggedKey = key; // once for each version of the asset: the retries stay quiet
            Log.Warn(LogCategory, $"No thumbnail for {entry.Path}: {message}");
        }
    }

    /// <summary>
    /// Forgets every thumbnail and starts over: the next frame asks again. The textures are freed through <paramref name="defer"/> (the frame being recorded) when it is given, otherwise after the GPU has
    /// finished with them.
    /// </summary>
    public void Clear(Action<IDisposable>? defer = null)
    {
        foreach (Entry entry in _entries.Values.ToList())
        {
            Retire(entry, defer);
        }

        _entries.Clear();
        _loaded.Clear();
        _wanted.Clear();
    }

    /// <summary>
    /// Stops the workers that are loading and waits for every one of them (a load checks for the stop between its steps, so this is short; it is not given up on after a time, because the files a worker reads are
    /// disposed as soon as this returns, and what it finds is dropped), waits for the GPU and frees every thumbnail. A project that closes calls it before its files and the GPU go; no frame that draws a thumbnail
    /// may be in flight after it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancel.Cancel();
        JoinWorkers();
        _cancel.Dispose();
        _gpu?.WaitIdle();
        foreach (Entry entry in _entries.Values)
        {
            entry.Removed = true;
            entry.Loaded = null;
            entry.Texture?.Dispose();
            entry.Texture = null;
        }

        _entries.Clear();
        _loaded.Clear();
        _wanted.Clear();
        _bytes = 0;
    }
}
