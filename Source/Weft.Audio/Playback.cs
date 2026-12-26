using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Audio;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.OpenAL;
using Weft.Physics;
using Weft.Reflection;
using AL = Weft.Native.OpenAL.OpenAL;

namespace Weft.Audio;

/// <summary>A sound being decoded in pieces while it plays: a queue of OpenAL buffers that is topped up as the source finishes them.</summary>
internal sealed unsafe class AudioStream : IDisposable
{
    private const int BufferCount = 4;

    private readonly SoundDecoder _decoder;
    private readonly uint[] _buffers = new uint[BufferCount];
    private readonly Dictionary<uint, int> _frames = [];
    private readonly float[] _chunk;
    private readonly int _channels;
    private readonly int _rate;
    private readonly bool _loop;
    private int _freeBuffers;

    private AudioStream(SoundDecoder decoder, bool loop)
    {
        _decoder = decoder;
        _loop = loop;
        _channels = decoder.Channels;
        _rate = decoder.SampleRate;
        _chunk = new float[_rate / 4 * _channels]; // a quarter of a second a buffer
        fixed (uint* buffers = _buffers)
        {
            AL.AlGenBuffers(BufferCount, buffers);
        }
    }

    /// <summary>The frames of the buffers the source has finished, to add to its offset in the queue.</summary>
    public long FramesDone { get; private set; }

    /// <summary>The decoder has nothing more (and the stream does not loop).</summary>
    public bool Ended { get; private set; }

    public static AudioStream? Open(AudioSound sound, bool loop)
    {
        SoundDecoder? decoder = sound.Pinned is null ? null : SoundDecoder.Open(sound.Pinned);
        return decoder is null ? null : new AudioStream(decoder, loop);
    }

    /// <summary>Fills the first buffers and queues them on the source.</summary>
    public void Prime(uint source)
    {
        foreach (uint buffer in _buffers)
        {
            if (!Refill(buffer, source))
            {
                break;
            }
        }
    }

    /// <summary>Takes back the buffers the source has played and fills them again.</summary>
    public void Service(uint source)
    {
        int processed;
        AL.AlGetSourcei(source, AL.AlBuffersProcessed, &processed);
        while (processed-- > 0)
        {
            uint buffer;
            AL.AlSourceUnqueueBuffers(source, 1, &buffer);
            FramesDone += _frames.GetValueOrDefault(buffer);
            _frames[buffer] = 0;
            _freeBuffers++;
            if (!Ended)
            {
                Refill(buffer, source);
            }
        }
    }

    private bool Refill(uint buffer, uint source)
    {
        int frames = _decoder.Read(_chunk, _rate / 4);
        if (frames < _rate / 4)
        {
            if (_loop && _decoder.Rewind())
            {
                int more = _decoder.Read(_chunk.AsSpan(frames * _channels), (_rate / 4) - frames);
                frames += Math.Max(0, more);
                if (more <= 0 && frames == 0)
                {
                    Ended = true;
                }
            }
            else
            {
                Ended = true;
            }
        }

        if (frames <= 0)
        {
            return false;
        }

        fixed (float* data = _chunk)
        {
            AL.AlBufferData(buffer, AudioSystem.FormatOf(_channels), data, frames * _channels * sizeof(float), _rate);
        }

        _frames[buffer] = frames;
        AL.AlSourceQueueBuffers(source, 1, &buffer);
        _freeBuffers--;
        return true;
    }

    public void Dispose()
    {
        _decoder.Dispose();
        fixed (uint* buffers = _buffers)
        {
            AL.AlDeleteBuffers(BufferCount, buffers);
        }
    }
}

/// <summary>
/// One sound playing on an OpenAL source, for as long as it lasts. The system tracks it from the <see cref="AudioSound.Play"/> that made it until it is over, whether or not the script still holds its
/// <see cref="AudioVoice"/>: a sound that does not loop plays on to its end, and the source is given back then.
/// </summary>
internal sealed unsafe class Playback
{
    private const float MaxRelativeSpeed = 300; // under the speed of sound: a teleport must not shift the pitch to nonsense

    private readonly AudioSystem _system;
    private readonly AudioSound _sound;
    private uint _source;
    private float _distance;
    private FilterGains _direct = FilterGains.One;
    private FilterGains _reverb = FilterGains.One;
    private (uint Slot, FilterGains Gains) _busSend = (0, FilterGains.One);
    private (uint Slot, FilterGains Gains) _masterSend = (0, FilterGains.One);
    private AudioStream? _stream;
    private bool _finished;
    private bool _haveLast;
    private Double3 _lastPosition;
    private float _volume = 1;
    private float _pitch = 1;
    private float _minDistance;
    private float _maxDistance;
    private bool _paused;

    private Playback(AudioSystem system, AudioSound sound, AudioBus bus, bool looping)
    {
        _system = system;
        _sound = sound;
        Bus = bus;
        Looping = looping;
        _minDistance = Distance(sound.MinDistance, 1);
        _maxDistance = Distance(sound.MaxDistance, 10000);
    }

    public AudioBus Bus { get; }

    public AudioSound Sound => _sound;

    public bool Looping { get; }

    public Entity Entity { get; set; }

    public bool Occlusion { get; set; }

    /// <summary>How much the sound is muffled by what is between it and the listener, 0 (nothing) to 1.</summary>
    public float Muffling { get; private set; }

    public static Playback? Start(AudioSystem system, AudioSound sound, AudioBus bus, float volume, float pitch, bool loop, Entity entity)
    {
        var playback = new Playback(system, sound, bus, loop) { Entity = entity, _volume = AudioSystem.GainOf(volume), _pitch = AudioSystem.PitchOf(pitch) };
        system.MakeCurrent();
        _ = AL.AlGetError(); // what others left is not this one's
        uint source;
        AL.AlGenSources(1, &source);
        if (!AudioSystem.Ok("make a source"))
        {
            return null;
        }

        playback._source = source;
        AL.AlSourcef(source, AL.AlMaxGain, 16);
        AL.AlSourcei(source, AL.AlSourceRelative, sound.Is3D ? 0 : 1);
        AL.AlSourcef(source, AL.AlRolloffFactor, sound.Is3D ? system.Options.RolloffScale : 0);
        playback.ApplyDistances();
        for (int send = 0; send < AudioSystem.ReverbSends; send++)
        {
            if (system.ReverbSlotAt(send) is uint slot and not 0)
            {
                AL.AlSource3i(source, AL.AlAuxiliarySendFilter, (int)slot, send, AL.AlFilterNull);
            }
        }

        if (sound.IsStream)
        {
            playback._stream = AudioStream.Open(sound, loop);
            if (playback._stream is null)
            {
                playback.Release();
                return null;
            }

            playback._stream.Prime(source);
        }
        else
        {
            AL.AlSourcei(source, AL.AlBuffer, (int)sound.Buffer);
            AL.AlSourcei(source, AL.AlLooping, loop ? 1 : 0);
        }

        AL.AlSourcef(source, AL.AlPitch, playback._pitch);
        playback.Place(0); // positioned before it is heard
        playback.Apply();
        if (!AudioSystem.Ok("start a sound"))
        {
            playback.Release();
            return null;
        }

        system.Track(playback);
        return playback;
    }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = AudioSystem.GainOf(value);
            Apply();
        }
    }

    public float Pitch
    {
        get => _pitch;
        set
        {
            _pitch = AudioSystem.PitchOf(value);
            if (_source != 0)
            {
                _system.MakeCurrent();
                AL.AlSourcef(_source, AL.AlPitch, _pitch);
            }
        }
    }

    public float MinDistance
    {
        get => _minDistance;
        set
        {
            _minDistance = Distance(value, 1);
            ApplyDistances();
        }
    }

    public float MaxDistance
    {
        get => _maxDistance;
        set
        {
            _maxDistance = Distance(value, 10000);
            ApplyDistances();
        }
    }

    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            Apply();
        }
    }

    /// <summary>Whether it is still sounding (a paused sound is).</summary>
    public bool IsPlaying => !Poll();

    /// <summary>The playback position in seconds.</summary>
    public float Position
    {
        get
        {
            if (_source == 0)
            {
                return 0;
            }

            _system.MakeCurrent();
            if (_stream is null)
            {
                float seconds;
                AL.AlGetSourcef(_source, AL.AlSecOffset, &seconds);
                return seconds;
            }

            int offset;
            AL.AlGetSourcei(_source, AL.AlSampleOffset, &offset);
            long frames = _stream.FramesDone + offset;
            if (Looping && _sound.Frames > 0)
            {
                frames %= _sound.Frames;
            }

            return frames / (float)_sound.SampleRate;
        }
    }

    private static float Distance(float value, float fallback) => value >= 0 ? Math.Min(value, float.MaxValue) : fallback;

    private void ApplyDistances()
    {
        if (_source == 0)
        {
            return;
        }

        _system.MakeCurrent();
        AL.AlSourcef(_source, AL.AlReferenceDistance, Math.Max(_minDistance, 1e-3f));
        AL.AlSourcef(_source, AL.AlMaxDistance, Math.Max(_maxDistance, _minDistance));
    }

    private int State()
    {
        _system.MakeCurrent();
        int state;
        AL.AlGetSourcei(_source, AL.AlSourceState, &state);
        return state;
    }

    /// <summary>The gain from the voice and its bus, its filters and sends, and playing or pausing as the voice and the bus say.</summary>
    public void Apply()
    {
        if (_source == 0 || _finished)
        {
            return;
        }

        _system.MakeCurrent();
        AudioBus master = _system.GetBus("master");
        AL.AlSourcef(_source, AL.AlGain, AudioSystem.MixGain(_volume, Bus, master));
        Route(master);
        bool shouldPlay = !_paused && !Bus.Paused && !master.Paused;
        int state = State();
        if (shouldPlay && (state == AL.AlPaused || state == AL.AlInitial))
        {
            AL.AlSourcePlay(_source);
        }
        else if (!shouldPlay && state == AL.AlPlaying)
        {
            AL.AlSourcePause(_source);
        }
    }

    /// <summary>
    /// What the voice's paths go through: the dry path its bus's (and the master's) dry level and filters, the sends to the reverbs and to the chains the levels of the buses. Occlusion muffles them all.
    /// Only what differs from what the source has is set, so a voice on a plain bus costs nothing.
    /// </summary>
    private void Route(AudioBus master)
    {
        if (!_system.HasEfx)
        {
            return;
        }

        // A low-pass and an attenuation, quieter and duller the more it is muffled.
        FilterGains muffled = Muffling < 0.002f ? FilterGains.One : new FilterGains(1 - (0.5f * Muffling), 1, 1 - (0.95f * Muffling));

        FilterGains direct = muffled * new FilterGains(Bus.Dry, 1, 1) * (Bus.Filter?.Gains ?? FilterGains.One) * Bus.ModFilter;
        if (Bus != master)
        {
            direct *= new FilterGains(master.Dry, 1, 1) * (master.Filter?.Gains ?? FilterGains.One) * master.ModFilter;
        }

        if (direct != _direct)
        {
            _direct = direct;
            AL.AlSourcei(_source, AL.AlDirectFilter, _system.Filter(direct));
        }

        if (muffled != _reverb)
        {
            _reverb = muffled;
            for (int send = 0; send < AudioSystem.ReverbSends; send++)
            {
                if (_system.ReverbSlotAt(send) is uint slot and not 0)
                {
                    AL.AlSource3i(_source, AL.AlAuxiliarySendFilter, (int)slot, send, _system.Filter(muffled));
                }
            }
        }

        if (Bus != master)
        {
            Send(AudioSystem.BusSend, Bus, muffled, ref _busSend);
        }

        Send(AudioSystem.MasterSend, master, muffled, ref _masterSend);
    }

    /// <summary>The send to a bus's chain, at its wet level and, like the dry sound, quieter with distance (OpenAL does not do that for an effect's send).</summary>
    private void Send(int send, AudioBus bus, FilterGains muffled, ref (uint Slot, FilterGains Gains) applied)
    {
        uint slot = bus.Chain?.Input ?? 0;
        FilterGains gains = slot == 0 ? FilterGains.One : muffled * new FilterGains(bus.Wet * Attenuation(), 1, 1);
        if ((slot, gains) != applied)
        {
            applied = (slot, gains);
            AL.AlSource3i(_source, AL.AlAuxiliarySendFilter, (int)slot, send, _system.Filter(gains));
        }
    }

    /// <summary>OpenAL's clamped inverse-distance rolloff, as the dry path of a positional mono sound has it.</summary>
    private float Attenuation()
    {
        if (!_sound.Is3D || _sound.Channels != 1)
        {
            return 1;
        }

        float reference = Math.Max(_minDistance, 1e-3f);
        float distance = Math.Clamp(_distance, reference, Math.Max(_maxDistance, reference));
        return reference / (reference + (_system.Options.RolloffScale * (distance - reference)));
    }

    /// <summary>Whether it is making sound: what ducking follows.</summary>
    public bool IsSounding(AudioBus master) =>
        _source != 0 && !_finished && !_paused && !Bus.Paused && !master.Paused && !(State() == AL.AlStopped && (_stream is null || _stream.Ended));

    /// <summary>Tops up a stream's buffers, and starts it again if it ran dry before the next block.</summary>
    public void Pump()
    {
        if (_source == 0 || _stream is null || _finished || _paused || Bus.Paused || _system.GetBus("master").Paused)
        {
            return; // a source that ran dry has the buffers it is given now only once it is started again
        }

        _stream.Service(_source);
        if (State() == AL.AlStopped)
        {
            int queued;
            AL.AlGetSourcei(_source, AL.AlBuffersQueued, &queued);
            if (queued > 0)
            {
                AL.AlSourcePlay(_source);
            }
        }
    }

    /// <summary>Whether it is over; ends it (gives the source back) when it is.</summary>
    private bool Poll()
    {
        if (_finished)
        {
            return true;
        }

        if (_source == 0)
        {
            _finished = true;
            return true;
        }

        if (State() == AL.AlStopped && (_stream is null || _stream.Ended))
        {
            Release();
            return true;
        }

        return false;
    }

    /// <summary>Each frame: places the sound, applies the gain and state, and gives the source back when it is over. False when it no longer needs updates.</summary>
    public bool Refresh(float dt)
    {
        if (_finished)
        {
            return false;
        }

        Place(dt);
        Apply();
        Pump();
        return !Poll();
    }

    private void Place(float dt)
    {
        if (!_sound.Is3D)
        {
            return;
        }

        // Where its entity is. A sound whose entity is gone stays at the place in the world where it was.
        Entity entity = Entity;
        Double3 place;
        if (entity.Id != 0 && _system.Ecs.IsAlive(entity) && _system.Ecs.TryGet(entity, out WorldTransform transform))
        {
            place = transform.Position;
        }
        else if (_haveLast)
        {
            place = _lastPosition;
        }
        else
        {
            return;
        }

        // Relative to the nearest listener and in its frame (the OpenAL listener is at the origin, looking along -Z), with the velocity the Doppler effect needs.
        AudioSystem.ListenerState listener = _system.NearestListener(place);
        Quaternion inverse = Quaternion.Inverse(listener.Rotation);
        Vector3 offset = (Vector3)(place - listener.Position);
        Vector3 position = Vector3.Transform(offset, inverse);
        if (!float.IsFinite(position.X + position.Y + position.Z))
        {
            return; // its transform, or the listener's, is not a place: it stays where it is
        }

        Vector3 velocity = _haveLast && dt > 1e-6f ? (Vector3)(place - _lastPosition) / dt : Vector3.Zero;
        _lastPosition = place;
        _haveLast = true;
        Vector3 relative = Vector3.Transform(velocity - listener.Velocity, inverse);
        float speed = relative.Length();
        if (speed > MaxRelativeSpeed)
        {
            relative = float.IsFinite(speed) ? relative / speed * MaxRelativeSpeed : Vector3.Zero;
        }

        _distance = position.Length();
        AL.AlSource3f(_source, AL.AlPosition, position.X, position.Y, position.Z);
        AL.AlSource3f(_source, AL.AlVelocity, relative.X, relative.Y, relative.Z);

        if (Occlusion && _system.PhysicsWorld is { } physics && _system.HasListener)
        {
            float distance = offset.Length();
            float target = 0;
            if (distance > 0.5f)
            {
                // The way from the listener to the sound: a hit that is not at the sound itself blocks it.
                (bool hit, Entity _, Double3 _, Vector3 _, float hitDistance) = physics.Raycast(listener.Position, offset, distance, PhysicsLayers.All, Entity);
                target = hit && hitDistance < distance - 0.1f ? 1 : 0;
            }

            Muffling += (target - Muffling) * Math.Min(1, dt * 8);
        }
        else
        {
            Muffling = 0;
        }
    }

    public void Stop()
    {
        if (!_finished)
        {
            Release();
        }
    }

    /// <summary>The voice is gone: a loop and a sound that is paused are stopped (nobody could stop or resume them), anything else plays out as it would have.</summary>
    public void Detach()
    {
        if (Looping || _paused)
        {
            Stop();
        }
    }

    /// <summary>Stops the source and gives everything back.</summary>
    public void Release()
    {
        _finished = true;
        if (_source != 0)
        {
            uint source = _source;
            _source = 0;
            _system.MakeCurrent();
            AL.AlSourceStop(source);
            AL.AlSourcei(source, AL.AlBuffer, 0); // detaches the buffer, or the queue of a stream
            AL.AlDeleteSources(1, &source);
        }

        _stream?.Dispose();
        _stream = null;
    }
}
