using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Native.OpenAL;
using Weft.Reflection;
using AL = Weft.Native.OpenAL.OpenAL;

namespace Weft.Audio;

/// <summary>The effects of the EFX extension a bus can chain.</summary>
public enum AudioEffectType
{
    /// <summary>Repeats that fade out.</summary>
    Echo,

    /// <summary>Delayed, wavering copies: thicker.</summary>
    Chorus,

    /// <summary>A sweeping jet-like comb.</summary>
    Flanger,

    /// <summary>Overdrive.</summary>
    Distortion,

    /// <summary>A four-band equalizer.</summary>
    Equalizer,

    /// <summary>An automatic gain control that evens out loud and quiet.</summary>
    Compressor,

    /// <summary>A reverb: a preset of <see cref="ReverbPreset"/>, or EAX parameters.</summary>
    Reverb,
}

/// <summary>
/// One effect of a bus's chain (see <see cref="AudioBus.SetEffects"/>): a type and the parameters that differ from the defaults, by their EFX names in snake case (<c>delay</c>, <c>decay_time</c>,
/// <c>gain_hf</c>). The names and ranges are checked when it is made.
/// </summary>
public sealed class AudioEffect
{
    private readonly record struct Parameter(string Name, int Id, float Min, float Max, bool Integer = false);

    private static readonly Parameter[] Echo =
    [
        new("delay", AL.AlEchoDelay, 0, 0.207f), new("lr_delay", AL.AlEchoLrdelay, 0, 0.404f), new("damping", AL.AlEchoDamping, 0, 0.99f),
        new("feedback", AL.AlEchoFeedback, 0, 1), new("spread", AL.AlEchoSpread, -1, 1),
    ];

    private static readonly Parameter[] Chorus =
    [
        new("waveform", AL.AlChorusWaveform, 0, 1, true), new("phase", AL.AlChorusPhase, -180, 180, true), new("rate", AL.AlChorusRate, 0, 10),
        new("depth", AL.AlChorusDepth, 0, 1), new("feedback", AL.AlChorusFeedback, -1, 1), new("delay", AL.AlChorusDelay, 0, 0.016f),
    ];

    private static readonly Parameter[] Flanger =
    [
        new("waveform", AL.AlFlangerWaveform, 0, 1, true), new("phase", AL.AlFlangerPhase, -180, 180, true), new("rate", AL.AlFlangerRate, 0, 10),
        new("depth", AL.AlFlangerDepth, 0, 1), new("feedback", AL.AlFlangerFeedback, -1, 1), new("delay", AL.AlFlangerDelay, 0, 0.004f),
    ];

    private static readonly Parameter[] Distortion =
    [
        new("edge", AL.AlDistortionEdge, 0, 1), new("gain", AL.AlDistortionGain, 0.01f, 1), new("lowpass_cutoff", AL.AlDistortionLowpassCutoff, 80, 24000),
        new("eq_center", AL.AlDistortionEqcenter, 80, 24000), new("eq_bandwidth", AL.AlDistortionEqbandwidth, 80, 24000),
    ];

    private static readonly Parameter[] Equalizer =
    [
        new("low_gain", AL.AlEqualizerLowGain, 0.126f, 7.943f), new("low_cutoff", AL.AlEqualizerLowCutoff, 50, 800),
        new("mid1_gain", AL.AlEqualizerMid1Gain, 0.126f, 7.943f), new("mid1_center", AL.AlEqualizerMid1Center, 200, 3000), new("mid1_width", AL.AlEqualizerMid1Width, 0.01f, 1),
        new("mid2_gain", AL.AlEqualizerMid2Gain, 0.126f, 7.943f), new("mid2_center", AL.AlEqualizerMid2Center, 1000, 8000), new("mid2_width", AL.AlEqualizerMid2Width, 0.01f, 1),
        new("high_gain", AL.AlEqualizerHighGain, 0.126f, 7.943f), new("high_cutoff", AL.AlEqualizerHighCutoff, 4000, 16000),
    ];

    private static readonly Parameter[] Compressor = [new("on_off", AL.AlCompressorOnoff, 0, 1, true)];

    private static readonly Parameter[] Reverb =
    [
        new("density", AL.AlEaxreverbDensity, 0, 1), new("diffusion", AL.AlEaxreverbDiffusion, 0, 1), new("gain", AL.AlEaxreverbGain, 0, 1),
        new("gain_hf", AL.AlEaxreverbGainhf, 0, 1), new("gain_lf", AL.AlEaxreverbGainlf, 0, 1), new("decay_time", AL.AlEaxreverbDecayTime, 0.1f, 20),
        new("decay_hf_ratio", AL.AlEaxreverbDecayHfratio, 0.1f, 2), new("decay_lf_ratio", AL.AlEaxreverbDecayLfratio, 0.1f, 2),
        new("reflections_gain", AL.AlEaxreverbReflectionsGain, 0, 3.16f), new("reflections_delay", AL.AlEaxreverbReflectionsDelay, 0, 0.3f),
        new("late_reverb_gain", AL.AlEaxreverbLateReverbGain, 0, 10), new("late_reverb_delay", AL.AlEaxreverbLateReverbDelay, 0, 0.1f),
        new("echo_time", AL.AlEaxreverbEchoTime, 0.075f, 0.25f), new("echo_depth", AL.AlEaxreverbEchoDepth, 0, 1),
        new("modulation_time", AL.AlEaxreverbModulationTime, 0.04f, 4), new("modulation_depth", AL.AlEaxreverbModulationDepth, 0, 1),
        new("air_absorption_gain_hf", AL.AlEaxreverbAirAbsorptionGainhf, 0.892f, 1), new("hf_reference", AL.AlEaxreverbHfreference, 1000, 20000),
        new("lf_reference", AL.AlEaxreverbLfreference, 20, 1000), new("room_rolloff_factor", AL.AlEaxreverbRoomRolloffFactor, 0, 10),
        new("decay_hf_limit", AL.AlEaxreverbDecayHflimit, 0, 1, true),
    ];

    private readonly List<(Parameter Parameter, float Value)> _values = [];

    /// <summary>Makes an effect. <paramref name="preset"/> is for a reverb only: it starts from that space, and the parameters change it.</summary>
    public AudioEffect(AudioEffectType type, IEnumerable<KeyValuePair<string, float>>? parameters = null, ReverbPreset? preset = null)
    {
        Type = type;
        Preset = preset;
        string name = NameOf(type);
        if (preset is not null && type != AudioEffectType.Reverb)
        {
            throw new ValueException($"only a reverb has a 'preset', not {name}");
        }

        if (preset is ReverbPreset.Off || (preset is { } p && !Enum.IsDefined(p)))
        {
            throw new ValueException("a reverb effect's 'preset' must be a space such as \"room\" or \"cave\", not \"off\"");
        }

        Parameter[] known = ParametersOf(type);
        foreach ((string key, float value) in parameters ?? [])
        {
            int at = Array.FindIndex(known, k => k.Name == key);
            if (at < 0)
            {
                string names = string.Join(", ", known.Select(k => k.Name));
                throw new ValueException($"{name} has no parameter '{key}'; it has: {names}{(type == AudioEffectType.Reverb ? ", preset" : "")}");
            }

            Parameter parameter = known[at];
            if (!(value >= parameter.Min && value <= parameter.Max) || (parameter.Integer && value != MathF.Floor(value)))
            {
                string what = parameter.Integer ? "a whole number " : "";
                throw new ValueException(string.Create(CultureInfo.InvariantCulture, $"{name} '{key}' must be {what}between {parameter.Min} and {parameter.Max}, got {value}"));
            }

            _values.Add((parameter, value));
        }
    }

    /// <summary>Which effect.</summary>
    public AudioEffectType Type { get; }

    /// <summary>The space a reverb starts from, or null.</summary>
    public ReverbPreset? Preset { get; }

    private static string NameOf(AudioEffectType type) => type switch
    {
        AudioEffectType.Echo => "echo",
        AudioEffectType.Chorus => "chorus",
        AudioEffectType.Flanger => "flanger",
        AudioEffectType.Distortion => "distortion",
        AudioEffectType.Equalizer => "equalizer",
        AudioEffectType.Compressor => "compressor",
        AudioEffectType.Reverb => "reverb",
        _ => throw new ValueException($"unknown effect type {(int)type}"),
    };

    /// <summary>The type a script names, or an error that lists them.</summary>
    internal static AudioEffectType TypeOf(string name)
    {
        foreach (AudioEffectType type in Enum.GetValues<AudioEffectType>())
        {
            if (NameOf(type) == name)
            {
                return type;
            }
        }

        throw new ValueException($"'{name}' is not an effect type; use one of: {string.Join(", ", Enum.GetValues<AudioEffectType>().Select(NameOf))}");
    }

    private static Parameter[] ParametersOf(AudioEffectType type) => type switch
    {
        AudioEffectType.Echo => Echo,
        AudioEffectType.Chorus => Chorus,
        AudioEffectType.Flanger => Flanger,
        AudioEffectType.Distortion => Distortion,
        AudioEffectType.Equalizer => Equalizer,
        AudioEffectType.Compressor => Compressor,
        _ => Reverb,
    };

    /// <summary>Sets up an OpenAL effect object as this effect and returns the gain its slot should have.</summary>
    internal float Configure(uint effect)
    {
        AL.AlEffecti(effect, AL.AlEffectType, Type switch
        {
            AudioEffectType.Echo => AL.AlEffectEcho,
            AudioEffectType.Chorus => AL.AlEffectChorus,
            AudioEffectType.Flanger => AL.AlEffectFlanger,
            AudioEffectType.Distortion => AL.AlEffectDistortion,
            AudioEffectType.Equalizer => AL.AlEffectEqualizer,
            AudioEffectType.Compressor => AL.AlEffectCompressor,
            _ => AL.AlEffectEaxreverb,
        });
        float slotGain = 1;
        if (Preset is { } preset)
        {
            EfxReverb reverb = ReverbPresets.Of(preset, 0);
            AudioSystem.ConfigureReverb(effect, reverb);
            slotGain = reverb.WetGain;
        }

        foreach ((Parameter parameter, float value) in _values)
        {
            if (parameter.Integer)
            {
                AL.AlEffecti(effect, parameter.Id, (int)value);
            }
            else
            {
                AL.AlEffectf(effect, parameter.Id, value);
            }
        }

        return slotGain;
    }
}

/// <summary>The effect slots of a bus: one for each effect, each feeding the next, the last feeding the output.</summary>
internal sealed unsafe class EffectChain
{
    private readonly uint[] _effects;

    private EffectChain(uint[] slots, uint[] effects)
    {
        Slots = slots;
        _effects = effects;
    }

    public uint[] Slots { get; }

    /// <summary>The slot the voices send to.</summary>
    public uint Input => Slots[0];

    public static EffectChain Create(IReadOnlyList<AudioEffect> effects)
    {
        var chain = new EffectChain(new uint[effects.Count], new uint[effects.Count]);
        _ = AL.AlGetError();
        for (int i = 0; i < effects.Count; i++)
        {
            uint effect;
            uint slot;
            AL.AlGenEffects(1, &effect);
            chain._effects[i] = effect;
            float gain = effects[i].Configure(effect);
            AL.AlGenAuxiliaryEffectSlots(1, &slot);
            chain.Slots[i] = slot;
            AL.AlAuxiliaryEffectSlotf(slot, AL.AlEffectslotGain, gain);
            AL.AlAuxiliaryEffectSloti(slot, AL.AlEffectslotAuxiliarySendAuto, 0); // the sends say the level: no automatic adjustments
            AL.AlAuxiliaryEffectSloti(slot, AL.AlEffectslotEffect, (int)effect);
            if (i > 0)
            {
                AL.AlAuxiliaryEffectSloti(chain.Slots[i - 1], AL.AlEffectslotTargetSoft, (int)slot);
            }

            if (!AudioSystem.Ok("make an effect of a bus"))
            {
                chain.Delete();
                throw new ValueException("OpenAL could not make the effects (too many effect slots in use?)");
            }
        }

        return chain;
    }

    /// <summary>Deletes the slots and effects. No source may still send to them.</summary>
    public void Delete()
    {
        // A slot holds on to its target: untarget first, then delete.
        foreach (uint slot in Slots)
        {
            if (slot != 0)
            {
                AL.AlAuxiliaryEffectSloti(slot, AL.AlEffectslotTargetSoft, 0);
            }
        }

        for (int i = 0; i < Slots.Length; i++)
        {
            uint slot = Slots[i];
            uint effect = _effects[i];
            if (slot != 0)
            {
                AL.AlDeleteAuxiliaryEffectSlots(1, &slot);
            }

            if (effect != 0)
            {
                AL.AlDeleteEffects(1, &effect);
            }
        }

        _ = AL.AlGetError();
    }
}
