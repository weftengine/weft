using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Weft.Content;
using Weft.Core.Diagnostics;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>What <see cref="TextureStreamer"/> holds and is doing, for the overlay and the profiler.</summary>
/// <param name="ResidentBytes">What the streamed textures take on the GPU now (not counting the old image of a texture that was just replaced, which goes when the frames in flight have finished).</param>
/// <param name="BudgetBytes">What they may take.</param>
/// <param name="Textures">How many streamed textures there are.</param>
/// <param name="BelowTarget">How many of them have less detail than the camera asked for.</param>
/// <param name="UploadedLastFrame">The bytes of texels sent to the GPU by the last frame.</param>
/// <param name="QueuedLevels">The levels being read, or read and waiting for a frame to send them.</param>
/// <param name="OverBudget">Whether the textures take more than the budget although each is as small as it may be (only the always-resident tails are left).</param>
/// <param name="Observed">How many textures the GPU's feedback has seen lately (the others are asked for by the estimate for a while, or not at all).</param>
public readonly record struct TextureStreamStats(ulong ResidentBytes, ulong BudgetBytes, int Textures, int BelowTarget, ulong UploadedLastFrame, int QueuedLevels, bool OverBudget, int Observed = 0);

/// <summary>Where the bytes of a texture's mip levels come from. A level is read on a worker thread: an implementation must be safe to call from several threads at once.</summary>
internal interface ITextureSource
{
    /// <summary>The texels of mip level <paramref name="level"/> (0 is the largest) in the GPU format of the texture, tightly packed.</summary>
    ReadOnlyMemory<byte> ReadLevel(int level);
}

/// <summary>The levels of a <see cref="TextureData"/> that is in memory already: a slice of its buffer when it is packed, else the array of the level. Nothing is copied.</summary>
internal sealed class TextureDataSource(TextureData texture) : ITextureSource
{
    public ReadOnlyMemory<byte> ReadLevel(int level)
    {
        if (!texture.IsPacked)
        {
            return texture.Mips[level];
        }

        int size = checked((int)FormatInfo.LevelSize(texture.Format, (uint)Math.Max(1, texture.Width >> level), (uint)Math.Max(1, texture.Height >> level)));
        return texture.Texels.Slice((int)texture.LevelOffsets[level], size);
    }
}

/// <summary>
/// A world texture whose resident mip levels change while the game runs (see <see cref="TextureStreamer"/>). It always has an image holding its levels from <see cref="ResidentTop"/> to the last and the bindless slot of that
/// image: both are replaced when levels come or go, so a material never keeps the slot: it is written to the material's buffer again (<see cref="AddReference"/>).
/// </summary>
internal sealed class StreamedTexture
{
    internal enum LevelState : byte
    {
        None,
        Queued,
        Ready,
    }

    private readonly List<(GpuBuffer Buffer, uint Offset)> _references = [];

    internal StreamedTexture(TextureStreamer owner, string name, PixelFormat format, int width, int height, int levelCount, int cap, int tail, ITextureSource source)
    {
        Owner = owner;
        Name = name;
        Format = format;
        Width = width;
        Height = height;
        LevelCount = levelCount;
        Cap = cap;
        Tail = tail;
        Source = source;
        LevelBytes = new ulong[levelCount];
        for (int level = 0; level < levelCount; level++)
        {
            LevelBytes[level] = FormatInfo.LevelSize(format, (uint)Math.Max(1, width >> level), (uint)Math.Max(1, height >> level));
        }

        Suffix = TextureStreamPolicy.SuffixSums(LevelBytes);
        States = new LevelState[levelCount];
        Loaded = new ReadOnlyMemory<byte>[levelCount];
        Target = tail;
        ResidentTop = tail;
        Planned = tail;
        RequestedTop = int.MaxValue;
    }

    internal TextureStreamer Owner { get; }

    public string Name { get; }

    public PixelFormat Format { get; }

    public int Width { get; }

    public int Height { get; }

    public int LevelCount { get; }

    /// <summary>The finest level the texture may reach (the texture quality skips the levels above it).</summary>
    public int Cap { get; }

    /// <summary>The finest level of the always-resident tail.</summary>
    public int Tail { get; }

    /// <summary>The finest level that is resident: the image holds levels <see cref="ResidentTop"/> to <c>LevelCount - 1</c>.</summary>
    public int ResidentTop { get; internal set; }

    /// <summary>The image that is bound now.</summary>
    internal GpuImage Image { get; set; } = null!;

    /// <summary>Where the bound image is in the bindless heap: it changes with the image.</summary>
    public uint Slot { get; internal set; }

    internal ITextureSource Source { get; }

    internal ulong[] LevelBytes { get; }

    internal ulong[] Suffix { get; }

    internal LevelState[] States { get; }

    internal ReadOnlyMemory<byte>[] Loaded { get; }

    internal int Index { get; set; } = -1;

    /// <summary>Whether the forward pass records the levels this texture is sampled at (the GPU's feedback decides what it asks for, see <see cref="TextureStreamer.ApplyFeedback"/>): false for a texture only a custom material shader samples.</summary>
    public bool Instrumented { get; internal set; }

    /// <summary>The texture's number in the feedback buffer (1 or more, reused after the texture is released); 0 when it is not instrumented.</summary>
    public uint StreamId { get; internal set; }

    internal TextureStreamPolicy.FeedbackState Feedback = TextureStreamPolicy.FeedbackState.New;

    /// <summary>The finest level the feedback wants this tick (merged over the renderers) and the estimate does (<see cref="TextureStreamPolicy.None"/> for none).</summary>
    internal int FeedbackTop = TextureStreamPolicy.None;

    internal int EstimateTop = TextureStreamPolicy.None;

    /// <summary>Whether the texture is in the streamer's list of textures to ask the demand policy about every tick.</summary>
    internal bool InActive { get; set; }

    /// <summary>Whether the demand policy asked for nothing: the texture wants only its tail (instrumented textures only; the others are unneeded by the time since they were requested).</summary>
    internal bool FeedbackIdle { get; set; } = true;

    internal int Target { get; set; }

    internal long LastNeeded { get; set; }

    internal long LastRequested { get; set; }

    internal int RequestedTop { get; set; }

    internal bool InRequestList { get; set; }

    internal int Planned { get; set; }

    internal bool Released { get; set; }

    internal bool Failed { get; set; }

    /// <summary>The finest level asked for lately (what the demand settled on), for tests and the overlay.</summary>
    public int TargetTop => Target;

    /// <summary>The bytes the levels from <see cref="ResidentTop"/> take.</summary>
    public ulong ResidentBytes => Suffix[ResidentTop];

    internal IReadOnlyList<(GpuBuffer Buffer, uint Offset)> References => _references;

    /// <summary>Says that the four bytes at <paramref name="offset"/> of <paramref name="buffer"/> hold this texture's slot: they are written again whenever the slot changes.</summary>
    public void AddReference(GpuBuffer buffer, uint offset) => _references.Add((buffer, offset));

    /// <summary>Asks for levels down to <paramref name="top"/> (see <see cref="TextureStreamer.Request"/>).</summary>
    public void Request(int top) => Owner.Request(this, top);
}

/// <summary>
/// Keeps the mip levels of world textures resident as far as the camera needs them, within a budget, and loads them without stalling a frame. A texture starts as its small tail (levels up to 128 texels, at least the
/// last four) and grows toward the level <see cref="Request"/> asks for; when the memory is full, textures nobody asks for lose their top levels first. See <c>Docs/engine/graphics/texture-streaming.md</c>.
/// </summary>
/// <remarks>
/// Levels are read on worker threads (<see cref="ITextureSource"/>) and wait in a queue. At the start of a frame (<see cref="Pump"/>, called by the renderer after it has gathered the frame), up to
/// <see cref="MaxUploadBytesPerFrame"/> of them are copied into a staging buffer of the frame and a new image with the levels from the new top is made: the old image's levels are copied on the GPU, the new
/// ones come from the staging buffer. The new image has a new bindless slot, which is written into the buffers of the materials that use the texture by copies in the same command buffer (a descriptor that a frame
/// in flight is reading is never rewritten); the old image and slot are freed when the frame has finished. Everything is on the render thread except reading the levels. Only the frames of one frame loop are pumped:
/// a frame of another loop that draws streamed textures could still be running when the frame that replaced them has finished, so a renderer that draws on a second loop turns <see cref="SceneRenderer.TextureStreaming"/> off.
/// </remarks>
internal sealed unsafe class TextureStreamer : IDisposable
{
    private const int PatchAreaBytes = 64 * 1024;
    private const int StagingAlignment = 256;
    private const int MaxQueuedLevels = 96;

    private static readonly ProfilerPlot s_residentPlot = Profiler.PlotName("Streamed textures (MB)");
    private static readonly ProfilerPlot s_uploadPlot = Profiler.PlotName("Texture upload (KB)");

    private readonly GraphicsDevice _device;
    private readonly List<StreamedTexture> _textures = [];
    private readonly List<StreamedTexture> _requested = [];
    private readonly List<StreamedTexture> _wanting = [];
    private readonly List<StreamedTexture> _active = [];
    private readonly List<StreamedTexture?> _idOwners = [null];
    private readonly Stack<uint> _freeIds = new();
    private readonly Queue<(uint Id, long Tick)> _quarantinedIds = new();
    private readonly Dictionary<int, GpuBuffer> _frameStaging = [];
    private readonly Queue<Job> _jobs = new();
    private readonly ConcurrentQueue<Completed> _completed = new();
    private readonly object _lock = new();
    private readonly Thread[] _workers;
    private TextureStreamPolicy.BudgetEntry[] _entries = [];
    private ulong _budgetOverride;
    private ulong _residentBytes;
    private ulong _uploadedLastFrame;
    private long _tick;
    private Frame? _lastPumpFrame;
    private bool _dirty = true;
    private long _nextStaleTick = long.MaxValue;
    private bool _overBudget;
    private int _belowTarget;
    private int _observed;
    private int _pending;
    private bool _stopping;
    private bool _disposed;

    private readonly record struct Job(StreamedTexture Texture, ITextureSource Source, int Level);

    private readonly record struct Completed(StreamedTexture Texture, int Level, ReadOnlyMemory<byte> Data, Exception? Error);

    /// <summary>A texture that was replaced: its image and slot are freed together, once the frames that may use them have finished.</summary>
    private sealed class Retired(GraphicsDevice device, GpuImage image, uint slot) : IDisposable
    {
        public void Dispose()
        {
            device.Bindless.RemoveSampledImage(slot);
            image.Dispose();
        }
    }

    /// <summary>The commands and memory of the pass that is changing images: a frame's, or the immediate context's.</summary>
    private sealed class Batch(CommandRecorder recorder, GpuBuffer staging, Action<IDisposable> retire)
    {
        public CommandRecorder Recorder { get; } = recorder;

        public GpuBuffer Staging { get; set; } = staging;

        public Action<IDisposable> Retire { get; } = retire;

        /// <summary>The next free byte of the texel area of <see cref="Staging"/> (after the patch area).</summary>
        public ulong Cursor { get; set; } = PatchAreaBytes;

        public int Patches { get; set; }

        public List<(int Source, GpuBuffer Buffer, uint Offset)> PatchList { get; } = [];

        public ulong UploadedBytes { get; set; }
    }

    /// <param name="device">The device whose images these are.</param>
    /// <param name="workerCount">How many threads read levels.</param>
    public TextureStreamer(GraphicsDevice device, int workerCount = 2)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        _device = device;
        _workers = new Thread[workerCount];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(Work) { IsBackground = true, Name = $"Texture streaming {i}" };
            _workers[i].Start();
        }
    }

    /// <summary>The most bytes of texels a frame sends to the GPU (a field so that tests can set it). One level that is bigger than this is sent alone, in a frame that sends nothing else.</summary>
    public ulong MaxUploadBytesPerFrame = 8UL * 1024 * 1024;

    /// <summary>For how many ticks (frames) a texture that nobody asks for is kept at the detail it has before it counts as unneeded: then it is what is made smaller first when the memory is full.</summary>
    public int GraceFrames = 120;

    /// <summary>For how many ticks a coarser level than the target has to be asked for before the target gives detail up.</summary>
    public int DropDelayFrames = 30;

    /// <summary>For how many ticks the GPU's feedback has the last word on a texture it has seen: an occluded or off-screen texture gives its detail up this long after the last time a pixel sampled it.</summary>
    public int FeedbackGraceFrames = 30;

    /// <summary>For how many ticks after a texture comes into view (by the estimate) it is asked for although the feedback has not seen it: the time the feedback takes to see it, and the levels to load.</summary>
    public int PrefetchFrames = 60;

    /// <summary>How many levels coarser than the estimate a prefetch asks for.</summary>
    public int PrefetchSlack = 2;

    /// <summary>For how many ticks a released stream id waits before another texture can have it: feedback from frames in flight may still name it.</summary>
    public int IdQuarantineFrames = 8;

    /// <summary>
    /// What the streamed textures may take, in bytes; 0 (the default) is half of what the GPU has (<see cref="GraphicsDevice.DeviceLocalBytes"/>, 1 GiB when the API does not say).
    /// </summary>
    public ulong BudgetBytes
    {
        get => _budgetOverride;
        set
        {
            _budgetOverride = value;
            _dirty = true;
        }
    }

    /// <summary>The budget in use: <see cref="BudgetBytes"/>, or the default.</summary>
    public ulong EffectiveBudgetBytes
    {
        get
        {
            if (_budgetOverride != 0)
            {
                return _budgetOverride;
            }

            ulong local = _device.DeviceLocalBytes;
            return local == 0 ? 1UL << 30 : local / 2;
        }
    }

    /// <summary>How many streamed textures there are.</summary>
    public int Count => _textures.Count;

    /// <summary>What the streamer holds and is doing.</summary>
    public TextureStreamStats Stats => new(_residentBytes, EffectiveBudgetBytes, _textures.Count, _belowTarget, _uploadedLastFrame, QueuedLevels, _overBudget, _observed);

    /// <summary>How many levels are being read or wait for a frame to send them.</summary>
    public int QueuedLevels
    {
        get
        {
            int ready = 0;
            foreach (StreamedTexture texture in _textures)
            {
                foreach (StreamedTexture.LevelState state in texture.States)
                {
                    ready += state == StreamedTexture.LevelState.None ? 0 : 1;
                }
            }

            return ready;
        }
    }

    /// <summary>The current streamed textures, for tests.</summary>
    internal IReadOnlyList<StreamedTexture> Textures => _textures;

    // ---- Making and freeing ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Puts a texture in a streamed image that holds its always-resident tail (made at once: the tail is small), with its slot; null when there is nothing to stream (the texture has no more than a tail below the
    /// level the quality allows, is not mipmapped, or is a user interface texture), and the caller uploads it whole.
    /// </summary>
    /// <param name="texture">The texture.</param>
    /// <param name="quality">The texture quality: it decides the finest level the texture may reach.</param>
    /// <param name="source">Where the levels above the tail are read from (on a worker thread); null reads them from <paramref name="texture"/>, which already has them in memory.</param>
    /// <param name="instrumented">Whether the forward pass records the levels the texture is sampled at (the texture is given a stream id the materials carry): true for the textures the engine's own shaders sample.</param>
    public StreamedTexture? TryCreate(TextureData texture, TextureQuality quality, ITextureSource? source = null, bool instrumented = false)
    {
        ArgumentNullException.ThrowIfNull(texture);
        int cap = GpuTextureUpload.MipsToSkip(texture, quality);
        if (texture.Group == Weft.Content.Textures.WtexGroup.Ui || !texture.Sampler.Mipmaps || texture.Sampler.Filter != TextureFilter.Linear)
        {
            return null;
        }

        int tail = TextureStreamPolicy.TailTop(texture.Width, texture.Height, texture.LevelCount, cap);
        if (tail <= cap)
        {
            return null;
        }

        var inMemory = new TextureDataSource(texture);
        var streamed = new StreamedTexture(this, texture.Name, texture.Format, texture.Width, texture.Height, texture.LevelCount, cap, tail, source ?? inMemory) { LastNeeded = _tick, LastRequested = _tick };
        GpuImage image = _device.CreateImage(DescriptionOf(streamed, tail), streamed.Name);
        try
        {
            var regions = new ImageRegion[texture.LevelCount - tail];
            ulong total = 0;
            for (int level = tail; level < texture.LevelCount; level++)
            {
                total += streamed.LevelBytes[level];
            }

            byte[] blob = new byte[total];
            ulong offset = 0;
            for (int level = tail; level < texture.LevelCount; level++)
            {
                inMemory.ReadLevel(level).CopyTo(blob.AsMemory((int)offset));
                regions[level - tail] = new ImageRegion(offset, (uint)(level - tail), 0, (uint)Math.Max(1, texture.Width >> level), (uint)Math.Max(1, texture.Height >> level));
                offset += streamed.LevelBytes[level];
            }

            _device.UploadImage(image, blob, regions, ImageState.ShaderRead);
            streamed.Image = image;
            streamed.Slot = _device.Bindless.AddSampledImage(image);
        }
        catch
        {
            image.Dispose();
            throw;
        }

        streamed.Index = _textures.Count;
        if (instrumented)
        {
            streamed.Instrumented = true;
            streamed.StreamId = TakeId(streamed);
        }

        _textures.Add(streamed);
        _residentBytes += streamed.ResidentBytes;
        _dirty = true;
        return streamed;
    }

    /// <summary>Frees the texture's image and slot at once: the GPU must be done with them (the model that owns the texture waits for the device before it frees it).</summary>
    public void Release(StreamedTexture texture) => Release(texture, null);

    /// <summary>
    /// Stops managing the texture at once (its levels leave the budget, its stream id is quarantined, nothing more is read or sent for it) and frees its image and slot through <paramref name="retire"/>, which does it when the
    /// frames in flight have finished (<see cref="Frame.Defer"/>); with null they are freed now, as in <see cref="Release(StreamedTexture)"/>.
    /// </summary>
    public void Release(StreamedTexture texture, Action<IDisposable>? retire)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (texture.Released)
        {
            return;
        }

        texture.Released = true;
        if (texture.StreamId != 0)
        {
            _idOwners[(int)texture.StreamId] = null;
            _quarantinedIds.Enqueue((texture.StreamId, _tick));
        }
        if (texture.Index >= 0 && texture.Index < _textures.Count && ReferenceEquals(_textures[texture.Index], texture))
        {
            StreamedTexture last = _textures[^1];
            _textures[texture.Index] = last;
            last.Index = texture.Index;
            _textures.RemoveAt(_textures.Count - 1);
            texture.Index = -1;
            _residentBytes -= texture.ResidentBytes;
            _dirty = true;
        }

        if (retire is null)
        {
            _device.Bindless.RemoveSampledImage(texture.Slot);
            texture.Image.Dispose();
        }
        else
        {
            retire(new Retired(_device, texture.Image, texture.Slot));
        }

        Array.Clear(texture.Loaded);
    }

    private static ImageDescription DescriptionOf(StreamedTexture texture, int top) =>
        new(texture.Format, (uint)Math.Max(1, texture.Width >> top), (uint)Math.Max(1, texture.Height >> top), ImageUsage.Sampled, MipLevels: (uint)(texture.LevelCount - top));

    // ---- Demand ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Says that this frame can use the texture down to <paramref name="top"/> (0 is the largest level): the finest level asked for in a frame is what counts. The single way detail is asked for; the renderer's estimate
    /// from the placements calls it, and so will the GPU's feedback.
    /// </summary>
    public void Request(StreamedTexture texture, int top)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (texture.Released)
        {
            return;
        }

        top = Math.Clamp(top, texture.Cap, texture.Tail);
        if (top < texture.RequestedTop)
        {
            texture.RequestedTop = top;
        }

        if (texture.Instrumented && texture.FeedbackIdle)
        {
            // Someone asks for it directly: it is needed this tick, and the demand policy looks at it again after.
            texture.FeedbackIdle = false;
            _dirty = true;
            Activate(texture);
        }

        if (!texture.InRequestList)
        {
            texture.InRequestList = true;
            _requested.Add(texture);
        }
    }

    // ---- Feedback ----------------------------------------------------------------------------------------------------------

    /// <summary>How many entries the feedback buffer needs: one for each stream id there is, and entry 0, which no texture has. It only grows (ids are reused, see <see cref="TakeId"/>).</summary>
    public int IdCapacity => _idOwners.Count;

    private uint TakeId(StreamedTexture texture)
    {
        uint id;
        if (_freeIds.Count > 0)
        {
            id = _freeIds.Pop();
            _idOwners[(int)id] = texture;
        }
        else
        {
            id = (uint)_idOwners.Count;
            _idOwners.Add(texture);
        }

        return id;
    }

    /// <summary>
    /// Says what the CPU's estimate (<see cref="TextureDemand"/>) thinks a texture could be sampled at this frame. For a texture the GPU's feedback watches it is only a prefetch (<see cref="TextureStreamPolicy.Demand"/>);
    /// for any other (one only a custom material shader samples, or one made without a streamer's ids) it is a <see cref="Request"/>.
    /// </summary>
    public void Estimate(StreamedTexture texture, int top)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (!texture.Instrumented)
        {
            Request(texture, top);
            return;
        }

        if (texture.Released)
        {
            return;
        }

        top = Math.Clamp(top, texture.Cap, texture.Tail);
        texture.EstimateTop = Math.Min(texture.EstimateTop, top);
        Activate(texture);
    }

    /// <summary>
    /// Hands over what the GPU's feedback buffer held for a frame: <paramref name="values"/>[id] is the finest level the forward pass sampled the texture with that stream id at, <see cref="TextureStreamPolicy.NoFeedback"/>
    /// when nothing did. The texture wants the level one finer (a margin), between its cap and its tail. Several renderers on the device each hand over their frames: the finest level wins for a tick.
    /// </summary>
    public void ApplyFeedback(ReadOnlySpan<uint> values)
    {
        int count = Math.Min(values.Length, _idOwners.Count);
        for (int id = 1; id < count; id++)
        {
            uint value = values[id];
            if (value == TextureStreamPolicy.NoFeedback || _idOwners[id] is not { Released: false } texture)
            {
                continue;
            }

            int top = TextureStreamPolicy.WantedFromFeedback(value, texture.Cap, texture.Tail);
            texture.FeedbackTop = Math.Min(texture.FeedbackTop, top);
            Activate(texture);
        }
    }

    private void Activate(StreamedTexture texture)
    {
        if (!texture.InActive)
        {
            texture.InActive = true;
            _active.Add(texture);
        }
    }

    /// <summary>
    /// Runs the demand policy for every texture the feedback or the estimate told something about, or whose feedback still stands (<see cref="TextureStreamPolicy.Demand"/>), and requests what it says. A texture that
    /// asks for nothing is unneeded: it wants only its tail.
    /// </summary>
    private void ResolveFeedbackDemand()
    {
        int observed = 0;
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            StreamedTexture texture = _active[i];
            int feedback = texture.FeedbackTop;
            int estimate = texture.EstimateTop;
            texture.FeedbackTop = TextureStreamPolicy.None;
            texture.EstimateTop = TextureStreamPolicy.None;
            int top = texture.Released
                ? TextureStreamPolicy.None
                : TextureStreamPolicy.Demand(ref texture.Feedback, _tick, feedback, estimate, texture.Cap, texture.Tail, FeedbackGraceFrames, PrefetchFrames, PrefetchSlack);
            if (top != TextureStreamPolicy.None)
            {
                observed += _tick - texture.Feedback.LastObserved <= FeedbackGraceFrames ? 1 : 0;
                if (texture.FeedbackIdle)
                {
                    texture.FeedbackIdle = false;
                    _dirty = true;
                }

                Request(texture, top);
                continue;
            }

            // It asks for nothing: it wants only its tail from now on, and leaves the list until something is told about it again. (A request made to the streamer directly this tick keeps it needed for the tick.)
            if (texture.InRequestList && !texture.Released)
            {
                continue;
            }

            if (!texture.FeedbackIdle)
            {
                texture.FeedbackIdle = true;
                _dirty = true;
            }

            texture.InActive = false;
            _active[i] = _active[^1];
            _active.RemoveAt(_active.Count - 1);
        }

        _observed = observed;
    }

    // ---- Workers -----------------------------------------------------------------------------------------------------------

    private void Work()
    {
        while (true)
        {
            Job job;
            lock (_lock)
            {
                while (_jobs.Count == 0)
                {
                    if (_stopping)
                    {
                        return;
                    }

                    Monitor.Wait(_lock);
                }

                job = _jobs.Dequeue();
            }

            ReadOnlyMemory<byte> data = default;
            Exception? error = null;
            try
            {
                data = job.Source.ReadLevel(job.Level);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                error = exception;
            }

            _completed.Enqueue(new Completed(job.Texture, job.Level, data, error));
            lock (_lock)
            {
                _pending--;
                Monitor.PulseAll(_lock);
            }
        }
    }

    /// <summary>Waits until the workers have read every level that was asked of them. False when that took longer than <paramref name="timeout"/>. For tests, and what <see cref="FlushAll"/> waits on.</summary>
    public bool WaitForWorkers(TimeSpan timeout)
    {
        DateTime end = DateTime.UtcNow + timeout;
        lock (_lock)
        {
            while (_pending > 0)
            {
                TimeSpan left = end - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Monitor.Wait(_lock, left))
                {
                    return _pending == 0;
                }
            }
        }

        return true;
    }

    private void Enqueue(StreamedTexture texture, int level)
    {
        lock (_lock)
        {
            _jobs.Enqueue(new Job(texture, texture.Source, level));
            _pending++;
            Monitor.PulseAll(_lock);
        }

        texture.States[level] = StreamedTexture.LevelState.Queued;
    }

    private int Pending
    {
        get
        {
            lock (_lock)
            {
                return _pending;
            }
        }
    }

    private void DrainCompleted()
    {
        while (_completed.TryDequeue(out Completed done))
        {
            StreamedTexture texture = done.Texture;
            if (texture.Released || texture.States[done.Level] != StreamedTexture.LevelState.Queued)
            {
                continue;
            }

            if (done.Error is not null)
            {
                texture.States[done.Level] = StreamedTexture.LevelState.None;
                if (!texture.Failed)
                {
                    texture.Failed = true;
                    Log.Error("Textures", $"{texture.Name}: level {done.Level} does not load, the texture stays as it is: {done.Error.Message}");
                }

                continue;
            }

            texture.Loaded[done.Level] = done.Data;
            texture.States[done.Level] = StreamedTexture.LevelState.Ready;
        }
    }

    // ---- The frame ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Settles what was asked for since the last call, makes the plan, starts reading the levels that are needed and records into <paramref name="frame"/> the images that were finished: call it once a frame, after
    /// the frame's demand is in and before its passes are recorded. A second call for the same frame does nothing.
    /// </summary>
    public void Pump(Frame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_disposed || ReferenceEquals(frame, _lastPumpFrame))
        {
            return;
        }

        _lastPumpFrame = frame;
        BeginTick();
        Replan(force: false);
        DrainCompleted();
        ScheduleLoads();

        _uploadedLastFrame = 0;
        if (HasWork())
        {
            GpuBuffer staging = StagingFor(frame, MaxUploadBytesPerFrame);
            var batch = new Batch(frame.Recorder, staging, frame.Defer);
            using FrameScope scope = frame.Scope("Texture streaming");
            Apply(batch, MaxUploadBytesPerFrame, frame);
            FlushPatches(batch);
            _uploadedLastFrame = batch.UploadedBytes;
        }

        Profiler.Plot(s_residentPlot, _residentBytes / (1024.0 * 1024.0));
        Profiler.Plot(s_uploadPlot, _uploadedLastFrame / 1024.0);
    }

    private void BeginTick()
    {
        _tick++;
        while (_quarantinedIds.Count > 0 && _tick - _quarantinedIds.Peek().Tick >= IdQuarantineFrames)
        {
            _freeIds.Push(_quarantinedIds.Dequeue().Id);
        }

        ResolveFeedbackDemand();
        foreach (StreamedTexture texture in _requested)
        {
            int before = texture.Target;
            int target = texture.Target;
            long lastNeeded = texture.LastNeeded;
            TextureStreamPolicy.Settle(ref target, ref lastNeeded, texture.RequestedTop, _tick, DropDelayFrames);
            texture.Target = target;
            texture.LastNeeded = lastNeeded;
            _dirty |= target != before || _tick - texture.LastRequested > GraceFrames; // a texture that was unneeded is needed again
            texture.LastRequested = _tick;
            texture.RequestedTop = int.MaxValue;
            texture.InRequestList = false;
        }

        _requested.Clear();
        _dirty |= _tick >= _nextStaleTick; // a texture nobody has asked for lately has become unneeded
    }

    /// <summary>Whether a texture is to be made smaller, or has the level above its top read already.</summary>
    private bool HasWork()
    {
        foreach (StreamedTexture texture in _textures)
        {
            if (texture.ResidentTop < texture.Planned || (texture.ResidentTop > texture.Planned && texture.States[texture.ResidentTop - 1] == StreamedTexture.LevelState.Ready))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Makes the plan again when something changed (a target, the budget, the textures that exist, the levels that are resident) and now and then (a texture that nobody asked for lately counts as unneeded).</summary>
    private void Replan(bool force)
    {
        if (!force && !_dirty && (_tick & 15) != 0)
        {
            return;
        }

        _dirty = false;
        _nextStaleTick = long.MaxValue;
        if (_entries.Length < _textures.Count)
        {
            _entries = new TextureStreamPolicy.BudgetEntry[Math.Max(_textures.Count, _entries.Length * 2)];
        }

        for (int i = 0; i < _textures.Count; i++)
        {
            StreamedTexture t = _textures[i];

            // A texture nobody asked for lately wants nothing but its tail; one that does not load stays as it is.
            // (One the feedback watches is unneeded when the demand policy has nothing to ask for: that is sooner than the grace period, and set when it happens.)
            bool unneeded = t.Instrumented ? t.FeedbackIdle : _tick - t.LastRequested > GraceFrames;
            if (!unneeded && !t.Instrumented)
            {
                _nextStaleTick = Math.Min(_nextStaleTick, t.LastRequested + GraceFrames + 1);
            }

            int target = t.Failed ? t.ResidentTop : unneeded ? t.Tail : t.Target;
            _entries[i] = new TextureStreamPolicy.BudgetEntry
            {
                SuffixBytes = t.Suffix,
                Resident = t.ResidentTop,
                Target = target,
                Tail = t.Tail,
                Cap = t.Cap,
                LastNeeded = t.LastNeeded,
            };
        }

        TextureStreamPolicy.BudgetResult result = TextureStreamPolicy.Plan(_entries.AsSpan(0, _textures.Count), EffectiveBudgetBytes);
        _overBudget = result.OverBudget;
        int below = 0;
        for (int i = 0; i < _textures.Count; i++)
        {
            StreamedTexture t = _textures[i];
            t.Planned = _entries[i].Planned;
            below += t.ResidentTop > t.Target && !t.Failed ? 1 : 0;
        }

        _belowTarget = below;
    }

    /// <summary>Starts reading the levels the plan needs, the texture that lacks the most first.</summary>
    private void ScheduleLoads()
    {
        _wanting.Clear();
        foreach (StreamedTexture t in _textures)
        {
            if (!t.Failed && t.ResidentTop > t.Planned)
            {
                _wanting.Add(t);
            }
        }

        _wanting.Sort(static (a, b) =>
        {
            int byDeficit = (b.ResidentTop - b.Planned).CompareTo(a.ResidentTop - a.Planned);
            return byDeficit != 0 ? byDeficit : b.LastNeeded.CompareTo(a.LastNeeded);
        });

        int pending = Pending;
        foreach (StreamedTexture t in _wanting)
        {
            for (int level = t.ResidentTop - 1; level >= t.Planned; level--)
            {
                if (t.States[level] != StreamedTexture.LevelState.None)
                {
                    continue;
                }

                if (pending >= MaxQueuedLevels)
                {
                    return;
                }

                Enqueue(t, level);
                pending++;
            }
        }
    }

    /// <summary>Records the changes the plan wants and the staging memory allows: shrinks first (they send nothing), then the levels that have been read, up to <paramref name="uploadCap"/> bytes.</summary>
    private void Apply(Batch batch, ulong uploadCap, Frame? frame)
    {
        // Textures that are finer than planned are made smaller.
        foreach (StreamedTexture t in _textures.ToArray())
        {
            if (t.ResidentTop < t.Planned && batch.Patches + t.References.Count <= PatchAreaBytes / 4)
            {
                Rebuild(batch, t, t.Planned, 0);
            }
        }

        // Levels that were read are sent, the texture that lacks the most first.
        foreach (StreamedTexture t in _wanting)
        {
            if (t.Released || t.ResidentTop <= t.Planned || batch.Patches + t.References.Count > PatchAreaBytes / 4)
            {
                continue;
            }

            int count = 0;
            ulong raw = 0;
            ulong staged = 0;
            for (int level = t.ResidentTop - 1; level >= t.Planned && t.States[level] == StreamedTexture.LevelState.Ready; level--)
            {
                bool first = batch.UploadedBytes == 0 && count == 0;
                if (!first && batch.UploadedBytes + raw + t.LevelBytes[level] > uploadCap)
                {
                    break;
                }

                ulong aligned = Align(t.LevelBytes[level]);
                if (batch.Cursor + staged + aligned > batch.Staging.Size)
                {
                    if (!(first && frame is not null))
                    {
                        break;
                    }

                    // One level bigger than the staging memory, alone in its frame: the memory grows.
                    GrowStaging(batch, frame, batch.Cursor + aligned);
                }

                raw += t.LevelBytes[level];
                staged += aligned;
                count++;
            }

            if (count > 0)
            {
                Rebuild(batch, t, t.ResidentTop - count, count);
            }
        }
    }

    private static ulong Align(ulong value) => (value + StagingAlignment - 1) & ~(ulong)(StagingAlignment - 1);

    /// <summary>The staging memory of a frame slot: the patch area, then room for <paramref name="uploadCap"/> bytes of texels and the alignment of their levels.</summary>
    private GpuBuffer StagingFor(Frame frame, ulong uploadCap)
    {
        ulong size = PatchAreaBytes + Align(uploadCap) + (Align(uploadCap) / 4) + (16 * StagingAlignment);
        if (_frameStaging.TryGetValue(frame.SlotIndex, out GpuBuffer? existing))
        {
            if (existing.Size >= size)
            {
                return existing;
            }

            frame.Defer(existing);
        }

        GpuBuffer buffer = _device.CreateBuffer(size, BufferUsage.TransferSource, MemoryKind.Upload, $"Texture staging {frame.SlotIndex}");
        _frameStaging[frame.SlotIndex] = buffer;
        return buffer;
    }

    private void GrowStaging(Batch batch, Frame frame, ulong needed)
    {
        GpuBuffer bigger = _device.CreateBuffer(needed + (16 * StagingAlignment), BufferUsage.TransferSource, MemoryKind.Upload, $"Texture staging {frame.SlotIndex}");
        bigger.Write(new ReadOnlySpan<byte>(batch.Staging.Mapped, PatchAreaBytes)); // the slots patched so far
        frame.Defer(batch.Staging);
        _frameStaging[frame.SlotIndex] = bigger;
        batch.Staging = bigger;
    }

    /// <summary>
    /// Makes the texture's image again with the levels from <paramref name="newTop"/>: the levels it has that it still needs are copied on the GPU, <paramref name="uploaded"/> new levels (the ones above its top, from the
    /// staging memory) are filled in, and the new image takes a new slot, which goes into the materials' buffers. The old image and slot are retired.
    /// </summary>
    private void Rebuild(Batch batch, StreamedTexture t, int newTop, int uploaded)
    {
        GpuImage old = t.Image;
        uint oldSlot = t.Slot;
        int oldTop = t.ResidentTop;
        GpuImage image = _device.CreateImage(DescriptionOf(t, newTop), t.Name);
        CommandRecorder recorder = batch.Recorder;
        recorder.Barriers([ImageBarrier.For(old, ImageState.ShaderRead, ImageState.TransferSource), ImageBarrier.For(image, ImageState.Undefined, ImageState.TransferDestination)]);

        if (uploaded > 0)
        {
            var regions = new ImageRegion[uploaded];
            for (int i = 0; i < uploaded; i++)
            {
                int level = newTop + i;
                ReadOnlyMemory<byte> data = t.Loaded[level];
                batch.Staging.Write(data.Span, batch.Cursor);
                regions[i] = new ImageRegion(batch.Cursor, (uint)i, 0, (uint)Math.Max(1, t.Width >> level), (uint)Math.Max(1, t.Height >> level));
                batch.Cursor += Align(t.LevelBytes[level]);
                batch.UploadedBytes += t.LevelBytes[level];
                t.Loaded[level] = default;
                t.States[level] = StreamedTexture.LevelState.None;
            }

            recorder.CopyBufferToImage(batch.Staging, image, regions);
        }

        int keepFrom = Math.Max(newTop, oldTop);
        var copies = new ImageCopy[t.LevelCount - keepFrom];
        for (int level = keepFrom; level < t.LevelCount; level++)
        {
            copies[level - keepFrom] = new ImageCopy((uint)(level - oldTop), (uint)(level - newTop), (uint)Math.Max(1, t.Width >> level), (uint)Math.Max(1, t.Height >> level));
        }

        recorder.CopyImage(old, image, copies);
        recorder.Barrier(ImageBarrier.For(image, ImageState.TransferDestination, ImageState.ShaderRead));

        uint slot = _device.Bindless.AddSampledImage(image);
        foreach ((GpuBuffer buffer, uint offset) in t.References)
        {
            int source = batch.Patches++;
            batch.Staging.Write(BitConverter.GetBytes(slot), (ulong)source * 4);
            batch.PatchList.Add((source, buffer, offset));
        }

        _residentBytes = _residentBytes - t.Suffix[oldTop] + t.Suffix[newTop];
        t.Image = image;
        t.Slot = slot;
        t.ResidentTop = newTop;
        batch.Retire(new Retired(_device, old, oldSlot));

        // What was read for levels that are not wanted any more (above the new top, in a shrink) is forgotten.
        for (int level = 0; level < newTop; level++)
        {
            if (level < t.Planned && t.States[level] == StreamedTexture.LevelState.Ready)
            {
                t.States[level] = StreamedTexture.LevelState.None;
                t.Loaded[level] = default;
            }
        }

        _dirty = true;
    }

    /// <summary>Copies the new slots into the materials' buffers: after the frames in flight have read them, before this frame does.</summary>
    private static void FlushPatches(Batch batch)
    {
        if (batch.PatchList.Count == 0)
        {
            return;
        }

        var buffers = new List<GpuBuffer>();
        foreach ((_, GpuBuffer buffer, _) in batch.PatchList)
        {
            if (!buffers.Contains(buffer))
            {
                buffers.Add(buffer);
            }
        }

        var before = new BufferBarrier[buffers.Count];
        var after = new BufferBarrier[buffers.Count];
        for (int i = 0; i < buffers.Count; i++)
        {
            before[i] = new BufferBarrier(buffers[i], BufferState.ShaderRead, BufferState.TransferDestination);
            after[i] = new BufferBarrier(buffers[i], BufferState.TransferDestination, BufferState.ShaderRead);
        }

        batch.Recorder.Barriers([], before);
        foreach ((int source, GpuBuffer buffer, uint offset) in batch.PatchList)
        {
            batch.Recorder.CopyBuffer(batch.Staging, buffer, 4, (ulong)source * 4, offset);
        }

        batch.Recorder.Barriers([], after);
    }

    // ---- Blocking ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Makes every texture as detailed as the budget and its quality allow, now, and returns when the GPU has them: for what is drawn once (a thumbnail, a screenshot, a picking pass) and for tests, which see the same
    /// detail every time. Call it between frames: it waits for the device. The wanted detail it sets stays as the target.
    /// </summary>
    public void FlushAll()
    {
        FlushAll(TimeSpan.FromMinutes(5));
    }

    /// <summary>Like <see cref="FlushAll()"/>, giving up on the workers after <paramref name="timeout"/>.</summary>
    public void FlushAll(TimeSpan timeout)
    {
        if (_disposed)
        {
            return;
        }

        _device.WaitIdle();
        BeginTick();
        foreach (StreamedTexture t in _textures)
        {
            t.Target = t.Cap;
            t.LastNeeded = _tick;
            t.LastRequested = _tick;
            if (t.Instrumented)
            {
                // Needed for now: the next tick asks the demand policy, which lets go of the ones nobody asks for.
                t.FeedbackIdle = false;
                Activate(t);
            }
        }

        _dirty = true;
        while (true)
        {
            Replan(force: true);
            DrainCompleted();
            ScheduleLoads();
            bool shrinking = false;
            foreach (StreamedTexture t in _textures)
            {
                shrinking |= t.ResidentTop < t.Planned;
            }

            if (_wanting.Count == 0 && !shrinking)
            {
                break;
            }

            if (!WaitForWorkers(timeout))
            {
                Log.Warn("Textures", "Texture levels were not read in time; the textures keep the detail they have.");
                break;
            }

            DrainCompleted();
            ulong size = PatchAreaBytes + (16 * StagingAlignment);
            foreach (StreamedTexture t in _wanting)
            {
                for (int level = t.ResidentTop - 1; level >= t.Planned && t.States[level] == StreamedTexture.LevelState.Ready; level--)
                {
                    size += Align(t.LevelBytes[level]);
                }
            }

            size = Math.Min(size, 512UL * 1024 * 1024);
            var retired = new List<IDisposable>();
            using GpuBuffer staging = _device.CreateBuffer(size, BufferUsage.TransferSource, MemoryKind.Upload, "Texture flush staging");
            bool progress = false;
            _device.Immediate.Submit(recorder =>
            {
                var batch = new Batch(recorder, staging, retired.Add);
                int tops = 0;
                foreach (StreamedTexture t in _textures)
                {
                    tops += t.ResidentTop;
                }

                Apply(batch, ulong.MaxValue, frame: null);
                FlushPatches(batch);
                int after = 0;
                foreach (StreamedTexture t in _textures)
                {
                    after += t.ResidentTop;
                }

                progress = after != tops;
            });
            foreach (IDisposable item in retired)
            {
                item.Dispose();
            }

            if (!progress)
            {
                break;
            }
        }

        _uploadedLastFrame = 0;
    }

    // ---- Ending ------------------------------------------------------------------------------------------------------------

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_lock)
        {
            _stopping = true;
            _jobs.Clear();
            Monitor.PulseAll(_lock);
        }

        foreach (Thread worker in _workers)
        {
            worker.Join();
        }

        foreach (GpuBuffer staging in _frameStaging.Values)
        {
            staging.Dispose();
        }

        _frameStaging.Clear();
    }
}

/// <summary>
/// A renderer's hold on its device's <see cref="TextureStreamer"/>. The streamer is one per device, shared by all its renderers (a model made by one can be drawn by another, as the editor's viewports and
/// thumbnails do), made by the first and destroyed with the last lease.
/// </summary>
internal sealed class TextureStreamerLease : IDisposable
{
    private static readonly Dictionary<GraphicsDevice, (TextureStreamer Streamer, int Leases)> s_streamers = [];

    private readonly GraphicsDevice _device;
    private TextureStreamer? _streamer;

    private TextureStreamerLease(GraphicsDevice device, TextureStreamer streamer)
    {
        _device = device;
        _streamer = streamer;
    }

    /// <summary>The device's streamer.</summary>
    public TextureStreamer Streamer => _streamer ?? throw new ObjectDisposedException(nameof(TextureStreamerLease));

    /// <summary>Takes the device's streamer, making it when no renderer has yet.</summary>
    public static TextureStreamerLease Acquire(GraphicsDevice device)
    {
        lock (s_streamers)
        {
            (TextureStreamer streamer, int leases) = s_streamers.TryGetValue(device, out var existing) ? existing : (new TextureStreamer(device), 0);
            s_streamers[device] = (streamer, leases + 1);
            return new TextureStreamerLease(device, streamer);
        }
    }

    public void Dispose()
    {
        lock (s_streamers)
        {
            TextureStreamer? streamer = _streamer;
            if (streamer is null)
            {
                return;
            }

            _streamer = null;
            (_, int leases) = s_streamers[_device];
            if (leases > 1)
            {
                s_streamers[_device] = (streamer, leases - 1);
                return;
            }

            s_streamers.Remove(_device);
            streamer.Dispose();
        }
    }
}
