using System;
using System.Collections.Generic;
using Weft.Reflection;

namespace Weft.Audio;

/// <summary>
/// A bus of the mix: a group of sounds with a volume, a mute and a pause of its own (Music, Vehicles, Environment, UI), and optionally a chain of effects, a filter and ducking. See
/// <see cref="AudioSystem.GetBus"/>. The <c>master</c> bus holds every voice.
/// </summary>
[WeftClass]
public sealed partial class AudioBus : EngineObject
{
    /// <summary>The most effects a bus's chain may have.</summary>
    public const int MaxEffects = 8;

    private readonly AudioSystem _system;
    private float _volume = 1;
    private float _wet = 1;
    private float _dry = 1;
    private bool _muted;

    internal AudioBus(AudioSystem system, string name)
    {
        _system = system;
        Name = name;
    }

    /// <summary>The name it was asked for by.</summary>
    [Property]
    public string Name { get; }

    /// <summary>The gain the bus gives its sounds: its volume, or nothing when it is muted. The master bus's volume is the listener's gain (<see cref="AudioSystem.Volume"/>), so here it only mutes.</summary>
    internal float EffectiveGain => _muted ? 0 : IsMaster ? 1 : _volume;

    internal bool IsMaster => Name == "master";

    internal bool Paused { get; private set; }

    /// <summary>What the snapshots and ducks multiply the volume by now.</summary>
    internal float ModGain { get; set; } = 1;

    /// <summary>What the snapshots filter the dry path by now.</summary>
    internal FilterGains ModFilter { get; set; } = FilterGains.One;

    internal IReadOnlyList<AudioEffect> Effects { get; set; } = [];

    internal EffectChain? Chain { get; set; }

    internal List<Duck> Ducks { get; } = [];

    internal AudioFilter? Filter { get; private set; }

    /// <summary>The volume, 0 to 1 and above. The volume of the <c>master</c> bus is <see cref="AudioSystem.Volume"/>.</summary>
    [Property]
    public float Volume
    {
        get => IsMaster ? _system.Volume : _volume;
        set
        {
            if (IsMaster)
            {
                _system.Volume = value;
                return;
            }

            _volume = AudioSystem.GainOf(value);
            _system.BusChanged(this);
        }
    }

    /// <summary>Whether the bus is silenced.</summary>
    [Property]
    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            _system.BusChanged(this);
        }
    }

    /// <summary>The level the voices send to the effect chain at, 0 to 1 (1 by default). It does nothing without a chain.</summary>
    [Property]
    public float Wet
    {
        get => _wet;
        set
        {
            _wet = Level(value, "wet");
            _system.BusChanged(this);
        }
    }

    /// <summary>The level of the unprocessed (dry) sound, 0 to 1 (1 by default). The effects do not depend on it.</summary>
    [Property]
    public float Dry
    {
        get => _dry;
        set
        {
            _dry = Level(value, "dry");
            _system.BusChanged(this);
        }
    }

    /// <summary>The number of effects in the chain.</summary>
    [Property]
    public int EffectCount => Effects.Count;

    /// <summary>Pauses everything on the bus, and resumes it.</summary>
    [Method]
    public void SetPaused(bool paused)
    {
        Paused = paused;
        _system.BusChanged(this);
    }

    /// <summary>Stops everything on the bus.</summary>
    [Method]
    public void StopAll() => _system.StopBus(this);

    /// <summary>
    /// Replaces the bus's effect chain: the voices send to the first effect, each effect feeds the next, and the last one is heard beside the dry sound. An empty list removes the chain. At most
    /// <see cref="MaxEffects"/>. Whatever the old chain was still sounding is cut.
    /// </summary>
    public void SetEffects(IReadOnlyList<AudioEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);
        if (effects.Count > MaxEffects)
        {
            throw new ValueException($"a bus may have at most {MaxEffects} effects, got {effects.Count}");
        }

        _system.SetEffects(this, [.. effects]);
    }

    /// <summary>Removes the effect chain.</summary>
    [Method]
    public void ClearEffects() => SetEffects([]);

    /// <summary>Puts a filter on the dry sound of the bus, or takes it away with null.</summary>
    public void SetFilter(AudioFilter? filter)
    {
        Filter = filter;
        _system.BusChanged(this);
    }

    /// <summary>
    /// Multiplies this bus's volume by <paramref name="amount"/> while any voice plays on <paramref name="other"/> (and is not paused), reaching it over <paramref name="attack"/> seconds and letting go
    /// over <paramref name="release"/> seconds. Asked again for the same bus it takes the new values. It follows the voices, not how loud they are.
    /// </summary>
    public void DuckWhen(AudioBus other, float amount = 0.3f, float attack = 0.1f, float release = 0.6f)
    {
        ArgumentNullException.ThrowIfNull(other);
        _system.SetDuck(this, other, amount, attack, release);
    }

    /// <summary>Removes the ducking <paramref name="other"/> causes; a duck in progress lets go over its release time.</summary>
    public void StopDuckingWhen(AudioBus other)
    {
        ArgumentNullException.ThrowIfNull(other);
        _system.RemoveDuck(this, other);
    }

    /// <summary>
    /// Replaces the bus's effect chain with a list such as <c>{ { type = "echo", delay = 0.1 }, { type = "reverb", preset = "cave" } }</c> (at most 8): the voices send to the first effect, each
    /// effect feeds the next, and the last is heard beside the dry sound. Types: echo, chorus, flanger, distortion, equalizer, compressor, reverb. An unknown name or a value out of range is an error.
    /// </summary>
    [Method(Name = "set_effects")]
    private void ScriptSetEffects(ScriptTable effects) => SetEffects(ScriptAudio.Effects(effects));

    /// <summary>Puts a filter on the dry sound of the bus, such as <c>{ type = "lowpass", gain = 1, gain_hf = 0.3 }</c> (lowpass, highpass or bandpass; gains 0 to 1), or takes it away with nil.</summary>
    [Method(Name = "set_filter")]
    private void ScriptSetFilter(ScriptTable? filter) => SetFilter(filter is null ? null : ScriptAudio.Filter(filter));

    /// <summary>
    /// Multiplies this bus's volume by <c>amount</c> (0.3) while any voice plays on <paramref name="other"/>, reached over <c>attack</c> (0.1) seconds and let go over <c>release</c> (0.6) seconds:
    /// <c>music:duck_when(dialogue, { amount = 0.3 })</c>. With nil for the options the ducking is removed.
    /// </summary>
    [Method(Name = "duck_when")]
    private void ScriptDuckWhen(AudioBus other, ScriptTable? options = null)
    {
        if (options is null)
        {
            StopDuckingWhen(other);
        }
        else
        {
            ScriptAudio.Duck(this, other, options);
        }
    }

    /// <inheritdoc/>
    protected override void OnDestroyed() => _system.ForgetBus(this);

    private static float Level(float value, string name) =>
        float.IsFinite(value) ? Math.Clamp(value, 0, 1) : throw new ValueException($"a bus's {name} level must be a number");
}

/// <summary>One <see cref="AudioBus.DuckWhen"/>.</summary>
internal sealed class Duck(string trigger)
{
    public string Trigger { get; } = trigger;

    public float Amount { get; set; }

    public float Attack { get; set; }

    public float Release { get; set; }

    /// <summary>How far the duck has gone, 0 to 1.</summary>
    public float Progress { get; set; }

    public bool Removed { get; set; }
}
