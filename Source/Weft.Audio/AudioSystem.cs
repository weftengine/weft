using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Content.Audio;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Interop;
using Weft.Native.OpenAL;
using Weft.Physics;
using Weft.Reflection;
using AL = Weft.Native.OpenAL.OpenAL;

namespace Weft.Audio;

/// <summary>
/// The game's audio, on OpenAL Soft: sounds (WAV, FLAC, MP3, Ogg Vorbis) played in 3D around the entity that has an <see cref="AudioListener"/>, on buses, with reverb zones and occlusion. OpenAL Soft is a
/// separate shared library that ships beside the program (see Legal/THIRD_PARTY_NOTICES.md): without it <see cref="IsActive"/> is false, every call does nothing and returns something inert, and the game runs in silence.
/// </summary>
/// <remarks>
/// Call <see cref="Update"/> once a frame, after the world has progressed (it reads the entities' world transforms). Files are read through <see cref="Files"/>, so sounds live in <c>res://</c>, mods and packs.
/// OpenAL has one current context in the process: a system makes its own current before it calls OpenAL, so several (each on the thread that runs them all) do not get into each other. The OpenAL listener stays at the origin; every voice is placed relative to the nearest <see cref="AudioListener"/>, in double
/// precision, so sound stays exact far from the world's origin. To use another audio middleware, replace this library (the engine has no backend layer).
/// </remarks>
[WeftClass]
public sealed unsafe partial class AudioSystem : EngineObject, IDisposable
{
    private static int s_warned;

    private readonly World _ecs;
    private readonly AudioOptions _options;
    private readonly Dictionary<string, AudioBus> _buses = new(StringComparer.Ordinal);
    private readonly List<Playback> _playbacks = [];
    private readonly Query<AudioListener, WorldTransform> _listenersQuery;
    private readonly Query<ReverbZone, WorldTransform> _zones;
    private readonly Dictionary<byte, Double3> _lastListenerPositions = [];
    private readonly List<ListenerState> _listeners = [];
    private bool _disposed;
    private PhysicsWorld? _physics;
    private float _masterVolume = 1;
    private double _elapsedTime;
    private readonly Dictionary<string, SoundEventAsset> _eventCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AudioSound> _eventSoundCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EventRuntimeState> _eventStates = new(StringComparer.Ordinal);
    private readonly Random _rng = new();

    private sealed class EventRuntimeState
    {
        public int LastClipIndex = -1;
        public double LastPlayedTime = double.NegativeInfinity;
        public List<AudioVoice> ActiveVoices = [];
    }

    /// <summary>Makes the audio of an ECS world. If OpenAL Soft is not installed (or will not start) the system is inactive and says so once in the log.</summary>
    public AudioSystem(World ecs, AudioOptions? options = null, VirtualFileSystem? files = null)
    {
        _ecs = ecs;
        _options = options ?? new AudioOptions();
        _hrtf = _options.Hrtf;
        Files = files;
        _ecs.Component<AudioListener>();
        _ecs.Component<ReverbZone>();
        _listenersQuery = _ecs.Query<AudioListener, WorldTransform>();
        _zones = _ecs.Query<ReverbZone, WorldTransform>();

        if (!IsInstalled())
        {
            Warn("OpenAL Soft is not installed (the 'openal' library did not load): audio stays silent.");
            return;
        }

        OpenDevice();
    }

    /// <summary>Makes an audio system for an ECS world from a script, mixing into nowhere (no sound device is opened): for tests. A game's own is the global <c>audio</c>.</summary>
    [Method]
    public static AudioSystem Create(World ecs) => new(ecs, new AudioOptions { Output = AudioOutput.None });

    /// <summary>Whether OpenAL Soft and the decoders can be loaded: false on a machine without the libraries.</summary>
    [Method]
    public static bool IsInstalled() =>
        NativeLibraries.TryLoad(typeof(AL).Assembly, "openal", out _) && NativeLibraries.TryLoad(typeof(Weft.Native.AudioDecode.AudioDecode).Assembly, "audio_decode", out _);

    /// <summary>True when OpenAL started: sounds will play. False means every call is a no-op.</summary>
    [Property]
    public bool IsActive => _context != null && !_disposed;

    /// <summary>The file system the sounds are read from (<c>res://…</c>).</summary>
    public VirtualFileSystem? Files { get; set; }

    /// <summary>The physics world that casts the rays for <see cref="AudioVoice.Occlusion"/>.</summary>
    [Property]
    public PhysicsWorld? Physics
    {
        get => _physics;
        set => _physics = value;
    }

    /// <summary>The master volume, 0 to 1 and above.</summary>
    [Property]
    public float Volume
    {
        get => _masterVolume;
        set
        {
            _masterVolume = GainOf(value);
            if (IsActive)
            {
                MakeCurrent();
                AL.AlListenerf(AL.AlGain, _masterVolume);
            }
        }
    }

    /// <summary>Makes this system's context the one that OpenAL calls go to; another system may have run since. Everything that calls OpenAL for this system starts with it.</summary>
    internal void MakeCurrent()
    {
        if (AL.AlcGetCurrentContext() != _context)
        {
            _ = AL.AlcMakeContextCurrent(_context);
        }
    }

    internal World Ecs => _ecs;

    internal AudioOptions Options => _options;

    internal PhysicsWorld? PhysicsWorld => _physics;

    internal static void Warn(string message)
    {
        if (System.Threading.Interlocked.Exchange(ref s_warned, 1) == 0)
        {
            Log.Warn("Audio", message);
        }
    }

    /// <summary>A volume that OpenAL takes: 0 for one that is negative or not a number.</summary>
    internal static float GainOf(float value) => value > 0 ? Math.Min(value, 1000) : 0;

    /// <summary>A pitch that OpenAL takes: 1 for one that is not a number.</summary>
    internal static float PitchOf(float value) => float.IsNaN(value) ? 1 : Math.Clamp(value, 0.01f, 100);

    /// <summary>Logs an OpenAL error left by the calls since the last check; true when there was none.</summary>
    internal static bool Ok(string what)
    {
        int error = AL.AlGetError();
        if (error == AL.AlNoError)
        {
            return true;
        }

        Log.Warn("Audio", $"OpenAL could not {what}: error 0x{error:X}");
        return false;
    }

    // ---- The frame --------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Once a frame, after the world has progressed: finds the listeners, puts the voices where their entities are (relative to the nearest listener, in double precision, with the velocities the Doppler
    /// effect needs), raycasts the occlusion, picks the reverb zone, and mixes the time that has passed when the output is not a device. <paramref name="deltaSeconds"/> is the game's frame time.
    /// </summary>
    [Method]
    public void Update(float deltaSeconds)
    {
        if (!IsActive)
        {
            return;
        }

        if (float.IsFinite(deltaSeconds) && deltaSeconds > 0f)
        {
            _elapsedTime += deltaSeconds;
        }

        MakeCurrent();
        WatchDevice(deltaSeconds);
        UpdateListeners(deltaSeconds);
        UpdateReverb(deltaSeconds);
        UpdateMix(deltaSeconds);
        if (_offline)
        {
            // The sources are placed once, then the time is mixed in blocks, with the streams topped up between them.
            RefreshPlaybacks(deltaSeconds);
            Render(deltaSeconds);
        }
        else
        {
            AL.AlcSuspendContext(_context);
            RefreshPlaybacks(deltaSeconds);
            AL.AlcProcessContext(_context);
        }

        Ok("update");
    }

    private void RefreshPlaybacks(float dt)
    {
        for (int i = _playbacks.Count - 1; i >= 0; i--)
        {
            if (!_playbacks[i].Refresh(dt))
            {
                _playbacks.RemoveAt(i);
            }
        }
    }

    internal void PumpStreams()
    {
        foreach (Playback playback in _playbacks)
        {
            playback.Pump();
        }
    }

    internal readonly record struct ListenerState(byte Index, Double3 Position, Quaternion Rotation, Vector3 Velocity);

    internal bool HasListener => _listeners.Count > 0;

    /// <summary>The listener a position is heard by: the nearest one (the origin, looking along -Z, when the world has none).</summary>
    internal ListenerState NearestListener(Double3 position)
    {
        if (_listeners.Count == 0)
        {
            return new ListenerState(0, Double3.Zero, Quaternion.Identity, Vector3.Zero);
        }

        ListenerState best = _listeners[0];
        double bestDistance = double.MaxValue;
        foreach (ListenerState listener in _listeners)
        {
            Double3 d = position - listener.Position;
            double distance = (d.X * d.X) + (d.Y * d.Y) + (d.Z * d.Z);
            if (distance < bestDistance)
            {
                (best, bestDistance) = (listener, distance);
            }
        }

        return best;
    }

    private void UpdateListeners(float dt)
    {
        var found = new List<(byte Index, WorldTransform Transform)>();
        _listenersQuery.Each((Entity _, ref AudioListener listener, ref WorldTransform transform) => found.Add((listener.Index, transform)));
        found.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        _listeners.Clear();
        for (int i = 0; i < Math.Min(found.Count, 8); i++)
        {
            (byte index, WorldTransform t) = found[i];
            Vector3 velocity = Vector3.Zero;
            if (_lastListenerPositions.TryGetValue(index, out Double3 last) && dt > 1e-6f)
            {
                velocity = (Vector3)(t.Position - last) / dt;
            }

            _lastListenerPositions[index] = t.Position;
            _listeners.Add(new ListenerState(index, t.Position, t.Rotation, velocity));
        }
    }

    /// <summary>The sounds that have a source now, paused ones too.</summary>
    internal int PlayingCount => _playbacks.Count;

    internal void Track(Playback playback) => _playbacks.Add(playback);

    // ---- Buses ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A bus by name, made when first asked for: the groups of sounds a game mixes (<c>music</c>, <c>vehicles</c>, <c>ui</c>), each with a volume, a mute and a pause of its own. The empty name and
    /// <c>master</c> are the whole mix (its volume is <see cref="Volume"/>). Buses are cached: asking twice gives the same object.
    /// </summary>
    [Method]
    public AudioBus GetBus(string name)
    {
        string key = name.Length == 0 ? "master" : name;
        if (_buses.TryGetValue(key, out AudioBus? bus) && !bus.IsDestroyed)
        {
            return bus;
        }

        bus = new AudioBus(this, key);
        bus.Adopt();
        _buses[key] = bus;
        return bus;
    }

    /// <summary>Called when a bus's volume, mute or pause changed: its voices follow.</summary>
    internal void BusChanged(AudioBus bus)
    {
        if (!IsActive)
        {
            return;
        }

        foreach (Playback playback in _playbacks)
        {
            if (bus.IsMaster || playback.Bus == bus)
            {
                playback.Apply();
            }
        }
    }

    /// <summary>Replaces a bus's effect chain: the new one is made, the voices move to it, then the old one is deleted.</summary>
    internal void SetEffects(AudioBus bus, IReadOnlyList<AudioEffect> effects)
    {
        EffectChain? next = null;
        if (IsActive)
        {
            MakeCurrent();
        }

        if (effects.Count > 0 && IsActive)
        {
            if (CanChain(bus))
            {
                next = EffectChain.Create(effects);
            }
            else
            {
                Log.Warn("Audio", "This OpenAL cannot give the buses effects (no EFX, or too few auxiliary sends).");
            }
        }

        EffectChain? old = bus.Chain;
        bus.Effects = effects;
        bus.Chain = next;
        if (old is not null)
        {
            BusChanged(bus);
            old.Delete();
        }
        else if (next is not null)
        {
            BusChanged(bus);
        }
    }

    /// <summary>A destroyed bus gives its OpenAL objects back.</summary>
    internal void ForgetBus(AudioBus bus)
    {
        if (!_disposed)
        {
            SetEffects(bus, []);
            _duckCount -= bus.Ducks.Count;
            bus.Ducks.Clear();
        }
    }

    internal void StopBus(AudioBus bus)
    {
        foreach (Playback playback in _playbacks.ToArray())
        {
            if (bus.IsMaster || playback.Bus == bus)
            {
                playback.Stop();
            }
        }
    }

    /// <summary>The sound is going away: whatever is playing it is cut.</summary>
    internal void StopSound(AudioSound sound)
    {
        foreach (Playback playback in _playbacks.ToArray())
        {
            if (playback.Sound == sound)
            {
                playback.Stop();
            }
        }
    }

    /// <summary>Plays a <c>.wsfx</c> sound event with randomized clip, volume, pitch, cooldown, and voice-limit rules.</summary>
    [Method]
    public AudioVoice PlayEvent(string path, Entity entity = default)
    {
        if (!IsActive || Files is null || string.IsNullOrEmpty(path))
        {
            return new AudioVoice(this);
        }

        string canonical = VfsPath.Normalize(path);
        if (!_eventCache.TryGetValue(canonical, out SoundEventAsset? evt))
        {
            if (!Files.FileExists(canonical))
            {
                return new AudioVoice(this);
            }

            evt = SoundEventAsset.Load(Files, canonical);
            _eventCache[canonical] = evt;
        }

        if (evt.Clips.Count == 0)
        {
            return new AudioVoice(this);
        }

        if (!_eventStates.TryGetValue(canonical, out EventRuntimeState? state))
        {
            state = new EventRuntimeState();
            _eventStates[canonical] = state;
        }

        if (evt.Cooldown > 0f && (_elapsedTime - state.LastPlayedTime) < evt.Cooldown)
        {
            return new AudioVoice(this);
        }

        for (int i = state.ActiveVoices.Count - 1; i >= 0; i--)
        {
            AudioVoice v = state.ActiveVoices[i];
            if (v.IsDestroyed || !v.IsPlaying)
            {
                state.ActiveVoices.RemoveAt(i);
            }
        }

        if (evt.MaxVoices > 0 && state.ActiveVoices.Count >= evt.MaxVoices)
        {
            return new AudioVoice(this);
        }

        int clipIdx = evt.PickClipIndex(_rng, state.LastClipIndex);
        if (clipIdx < 0)
        {
            return new AudioVoice(this);
        }

        state.LastClipIndex = clipIdx;
        state.LastPlayedTime = _elapsedTime;

        SoundClipEntry clip = evt.Clips[clipIdx];
        string soundKey = $"{clip.Path}|{evt.Is3D}|{evt.Loop}";
        if (!_eventSoundCache.TryGetValue(soundKey, out AudioSound? sound))
        {
            sound = LoadSound(clip.Path, stream: false, is3D: evt.Is3D, loop: evt.Loop);
            _eventSoundCache[soundKey] = sound;
        }

        float volume = evt.VolumeMin + ((float)_rng.NextDouble() * (evt.VolumeMax - evt.VolumeMin));
        float pitch = evt.PitchMin + ((float)_rng.NextDouble() * (evt.PitchMax - evt.PitchMin));
        AudioVoice voice = sound.Play(evt.Bus, volume, pitch, evt.Loop, entity);
        voice.MinDistance = evt.MinDistance;
        if (evt.MaxDistance > 0f)
        {
            voice.MaxDistance = evt.MaxDistance;
        }

        voice.Occlusion = evt.Occlusion;
        state.ActiveVoices.Add(voice);
        return voice;
    }

    /// <summary>Clears cached <c>.wsfx</c> sound event definitions so edits are picked up on the next <see cref="PlayEvent"/>.</summary>
    [Method]
    public void ReloadEvents() => _eventCache.Clear();

    // ---- Sounds -----------------------------------------------------------------------------------------------------------------

    /// <summary>The game's content loader, which finds the imported sound (<see cref="WsndFile"/>) that replaces a source file. A system with only <see cref="Files"/> makes one of its own for each load.</summary>
    public ContentLoader? Content { get; set; }

    /// <summary>
    /// Loads a sound file (WAV, FLAC, MP3 or Ogg Vorbis) from the file system. <paramref name="stream"/> decodes it as it plays instead of whole (music, long ambience);
    /// <paramref name="is3D"/> makes it positional; <paramref name="loop"/> loops it by default.
    /// </summary>
    /// <remarks>
    /// A sound that was imported (<c>imported/&lt;path&gt;.wsnd</c>, see <see cref="WsndFile"/>) is loaded from that: the artifact's sound file or samples take the place of the source, which a shipped game does
    /// not have, and what the import measured is on <see cref="AudioSound.Imported"/>. One that was imported with <c>stream="true"</c> streams unless the caller says <paramref name="stream"/> too. A sound that was
    /// not imported is read from the file as it is. A path that ends with <c>.wsnd</c> loads that artifact.
    /// </remarks>
    [Method]
    public AudioSound LoadSound(string path, bool stream = false, bool is3D = true, bool loop = false)
    {
        if (!IsActive)
        {
            return new AudioSound(this, path, is3D, stream, 0, null, 0, 0, 0);
        }

        WsndFile? imported = LoadImported(path);
        WsndInfo? info = imported?.Info;
        stream |= info?.Streams == true;
        if (imported is not null && info!.Payload == WsndPayload.Pcm16 && !stream)
        {
            return LoadSamples(path, imported, is3D, loop);
        }

        byte[] bytes;
        if (imported is null)
        {
            bytes = AudioFiles.Read(Files, path);
        }
        else
        {
            ReadOnlyMemory<byte> payload = ReadPayload(path, imported);
            bytes = info!.Payload == WsndPayload.Source ? payload.ToArray() : AudioFiles.WavOf(info, payload.Span); // a sound of samples that is to stream is a WAV file in memory
        }

        var pinned = new PinnedBytes(bytes);
        SoundDecoder? decoder = SoundDecoder.Open(pinned);
        if (decoder is null)
        {
            pinned.Dispose();
            throw new ValueException($"could not load the sound {path}: it is not a WAV, FLAC, MP3 or Ogg Vorbis file we can read");
        }

        using (decoder)
        {
            if (stream)
            {
                return new AudioSound(this, path, is3D, true, 0, pinned, decoder.Channels, decoder.SampleRate, info?.Frames ?? decoder.Frames, info) { LoopsByDefault = loop };
            }

            // Decoded whole into one buffer.
            using (pinned)
            {
                long limit = info?.Frames ?? WsndInfo.MaxFrames;
                float[] samples = new float[(int)Math.Clamp(decoder.Frames, 4096, MaxFirstAllocationFrames) * decoder.Channels];
                int frames = 0;
                while (true)
                {
                    if ((frames + 4096) * decoder.Channels > samples.Length)
                    {
                        Array.Resize(ref samples, samples.Length * 2);
                    }

                    int got = decoder.Read(samples.AsSpan(frames * decoder.Channels), 4096);
                    if (got <= 0)
                    {
                        break;
                    }

                    frames += got;
                    if (frames > limit)
                    {
                        throw new ValueException($"could not load the sound {path}: it is longer than the {limit} frames {(info is null ? "a sound may have" : "its import says")}");
                    }
                }

                uint buffer = MakeBuffer(samples.AsSpan(0, frames * decoder.Channels), decoder.Channels, decoder.SampleRate);
                if (buffer == 0)
                {
                    throw new ValueException($"could not load the sound {path}: OpenAL refused its samples");
                }

                return new AudioSound(this, path, is3D, false, buffer, null, decoder.Channels, decoder.SampleRate, frames, info) { LoopsByDefault = loop };
            }
        }
    }

    /// <summary>The most frames the buffer a sound is decoded into starts with (it grows as the sound decodes: a file's own claim of its length is not trusted with memory).</summary>
    private const int MaxFirstAllocationFrames = 1 << 22;

    /// <summary>The imported sound that stands for <paramref name="path"/>, or null when there is none (it was not imported, or there is no file system).</summary>
    private WsndFile? LoadImported(string path)
    {
        ContentLoader? content = Content ?? (Files is null ? null : new ContentLoader(Files));
        if (content is null || !path.Contains("://", StringComparison.Ordinal))
        {
            return null; // AudioFiles.Read says what is wrong with the path
        }

        try
        {
            return content.LoadSound(path);
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or VfsException)
        {
            throw new ValueException($"could not load the sound {path}: {e.Message}");
        }
    }

    private static ReadOnlyMemory<byte> ReadPayload(string path, WsndFile imported)
    {
        try
        {
            return imported.ReadPayload();
        }
        catch (ContentException e)
        {
            throw new ValueException($"could not load the sound {path}: {e.Message}");
        }
    }

    /// <summary>A sound that is samples (16-bit PCM) goes to one buffer as it is: no decoder.</summary>
    private AudioSound LoadSamples(string path, WsndFile imported, bool is3D, bool loop)
    {
        WsndInfo info = imported.Info;
        ReadOnlySpan<byte> pcm = ReadPayload(path, imported).Span;
        float[] samples = new float[pcm.Length / sizeof(short)];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * sizeof(short))..]) / 32768f;
        }

        uint buffer = MakeBuffer(samples, info.Channels, info.SampleRate);
        if (buffer == 0)
        {
            throw new ValueException($"could not load the sound {path}: OpenAL refused its samples");
        }

        return new AudioSound(this, path, is3D, false, buffer, null, info.Channels, info.SampleRate, info.Frames, info) { LoopsByDefault = loop };
    }

    internal static int FormatOf(int channels) => channels == 1 ? AL.AlFormatMonoFloat32 : AL.AlFormatStereoFloat32;

    private uint MakeBuffer(ReadOnlySpan<float> samples, int channels, int rate)
    {
        MakeCurrent();
        _ = AL.AlGetError(); // what others left is not this one's
        uint buffer;
        AL.AlGenBuffers(1, &buffer);
        fixed (float* data = samples)
        {
            AL.AlBufferData(buffer, FormatOf(channels), data, samples.Length * sizeof(float), rate);
        }

        if (!Ok("fill a buffer"))
        {
            AL.AlDeleteBuffers(1, &buffer);
            return 0;
        }

        return buffer;
    }

    /// <summary>Deletes the buffer of a sound; one that outlives the system has lost it with the device.</summary>
    internal void DeleteBuffer(uint buffer)
    {
        if (IsActive)
        {
            MakeCurrent();
            AL.AlDeleteBuffers(1, &buffer);
        }
    }

    // ---- Lifetime ---------------------------------------------------------------------------------------------------------------

    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        if (_disposed)
        {
            return;
        }

        if (_context == null)
        {
            _disposed = true;
            return;
        }

        MakeCurrent();
        foreach (Playback playback in _playbacks.ToArray())
        {
            playback.Release();
        }

        _playbacks.Clear();
        foreach (AudioBus bus in _buses.Values)
        {
            bus.Chain?.Delete();
            bus.Chain = null;
        }

        _disposed = true;
        CloseDevice();
    }
}
