using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.OpenAL;
using Weft.Reflection;
using AL = Weft.Native.OpenAL.OpenAL;

namespace Weft.Audio;

// The reverb zones: two effect slots that crossfade.
public sealed unsafe partial class AudioSystem
{
    /// <summary>The fade of a zone that does not say: 1 second.</summary>
    private const float DefaultFadeTime = 1;

    /// <summary>How fast the quieter of two reverbs is let go of when a third needs its slot, in seconds.</summary>
    private const float DrainTime = 0.15f;

    private sealed class ReverbSlot
    {
        public uint Slot;
        public uint Effect;

        /// <summary>The reverb loaded in the slot, or null when it has none.</summary>
        public (ReverbPreset Preset, float Level)? Loaded;

        /// <summary>How far in the reverb is, 0 to 1.</summary>
        public float Weight;

        public float WetGain;

        /// <summary>The slot's gain: an equal-power curve, so that two that cross keep their loudness.</summary>
        public float Gain => WetGain * MathF.Sin(Weight * MathF.PI / 2);
    }

    private ReverbSlot[] _reverbs = [];
    private (ReverbPreset Preset, float Level)? _wantedReverb;
    private float _fadeTime = DefaultFadeTime;
    private bool _reverbStarted;

    /// <summary>The reverb the listener is in: the preset of the zone that wins, or <see cref="ReverbPreset.Off"/>. During a crossfade it is already the new one.</summary>
    [Property]
    public ReverbPreset CurrentReverb { get; private set; }

    /// <summary>How far the crossfade to <see cref="CurrentReverb"/> is, 0 to 1 (1 when there is none in progress).</summary>
    [Property]
    public float ReverbFade
    {
        get
        {
            if (_wantedReverb is null)
            {
                float loudest = 0;
                foreach (ReverbSlot slot in _reverbs)
                {
                    loudest = Math.Max(loudest, slot.Weight);
                }

                return 1 - loudest;
            }

            return Array.Find(_reverbs, s => s.Loaded == _wantedReverb)?.Weight ?? (_reverbs.Length == 0 ? 1 : 0);
        }
    }

    /// <summary>The OpenAL slots and their gains, for tests.</summary>
    internal (uint Slot, float Gain)[] ReverbSlotGains => Array.ConvertAll(_reverbs, s => (s.Slot, s.Gain));

    private void CreateReverbs(int count)
    {
        var slots = new ReverbSlot[count];
        for (int i = 0; i < count; i++)
        {
            uint effect;
            uint slot;
            AL.AlGenEffects(1, &effect);
            AL.AlEffecti(effect, AL.AlEffectType, AL.AlEffectEaxreverb);
            AL.AlGenAuxiliaryEffectSlots(1, &slot);
            slots[i] = new ReverbSlot { Slot = slot, Effect = effect };
            if (!Ok("make the reverb"))
            {
                for (int k = 0; k <= i; k++)
                {
                    DeleteReverb(slots[k]);
                }

                return;
            }

            AL.AlAuxiliaryEffectSlotf(slot, AL.AlEffectslotGain, 0);
        }

        _reverbs = slots;
    }

    private static void DeleteReverb(ReverbSlot reverb)
    {
        uint slot = reverb.Slot;
        uint effect = reverb.Effect;
        AL.AlAuxiliaryEffectSloti(slot, AL.AlEffectslotEffect, AL.AlEffectNull);
        AL.AlDeleteAuxiliaryEffectSlots(1, &slot);
        AL.AlDeleteEffects(1, &effect);
    }

    /// <summary>Picks the zone the first listener is in: highest priority, then smallest.</summary>
    private void PickReverb()
    {
        if (_listeners.Count == 0)
        {
            return;
        }

        int bestPriority = int.MinValue;
        float bestVolume = float.MaxValue;
        ReverbPreset bestPreset = ReverbPreset.Off;
        float bestLevel = 0;
        float bestFade = 0;
        Double3 at = _listeners[0].Position;
        _zones.Each((Entity _, ref ReverbZone zone, ref WorldTransform transform) =>
        {
            Vector3 local = Vector3.Transform((Vector3)(at - transform.Position), Quaternion.Inverse(transform.Rotation)) / transform.Scale;
            Vector3 half = zone.HalfExtents;
            if (MathF.Abs(local.X) > half.X || MathF.Abs(local.Y) > half.Y || MathF.Abs(local.Z) > half.Z)
            {
                return;
            }

            float volume = half.X * half.Y * half.Z * transform.Scale.X * transform.Scale.Y * transform.Scale.Z;
            if (zone.Priority > bestPriority || (zone.Priority == bestPriority && volume < bestVolume))
            {
                (bestPriority, bestVolume, bestPreset, bestLevel, bestFade) = (zone.Priority, volume, (ReverbPreset)zone.Preset, zone.Level, zone.FadeTime);
            }
        });

        CurrentReverb = bestPreset;
        (ReverbPreset, float)? wanted = bestPreset == ReverbPreset.Off ? null : (bestPreset, bestLevel);
        if (wanted != _wantedReverb)
        {
            // Entering a zone fades as it says; leaving every zone keeps the fade of the one that was left.
            if (wanted is not null)
            {
                _fadeTime = bestFade < 0 ? 0 : bestFade > 0 ? bestFade : DefaultFadeTime;
            }

            _wantedReverb = wanted;
        }
    }

    private void UpdateReverb(float dt)
    {
        PickReverb();
        if (_reverbs.Length == 0 || _listeners.Count == 0)
        {
            return;
        }

        // The first time there is a listener nothing is changing: what is around it is there.
        float fade = _reverbStarted && _reverbs.Length > 1 ? _fadeTime : 0;
        _reverbStarted = true;

        ReverbSlot? target = _wantedReverb is null ? null : Array.Find(_reverbs, s => s.Loaded == _wantedReverb);
        ReverbSlot? drain = null;
        if (_wantedReverb is { } wanted && target is null)
        {
            ReverbSlot free = _reverbs[0];
            foreach (ReverbSlot slot in _reverbs)
            {
                if (slot.Weight < free.Weight || (slot.Weight == free.Weight && slot.Loaded is null))
                {
                    free = slot;
                }
            }

            if (free.Weight <= 0 || !(fade > 0))
            {
                Load(free, wanted);
                target = free;
            }
            else
            {
                drain = free; // both are heard: the quieter one goes first, then its slot takes the new reverb
            }
        }

        foreach (ReverbSlot slot in _reverbs)
        {
            slot.Weight = Toward(slot.Weight, slot == target ? 1 : 0, dt, slot == drain ? Math.Min(fade, DrainTime) : fade);
            if (slot.Loaded is null)
            {
                continue;
            }

            AL.AlAuxiliaryEffectSlotf(slot.Slot, AL.AlEffectslotGain, slot.Gain);
            if (slot.Weight <= 0 && slot != target)
            {
                slot.Loaded = null;
                AL.AlAuxiliaryEffectSloti(slot.Slot, AL.AlEffectslotEffect, AL.AlEffectNull); // nothing is mixed for it
            }
        }
    }

    private static void Load(ReverbSlot slot, (ReverbPreset Preset, float Level) reverb)
    {
        EfxReverb values = ReverbPresets.Of(reverb.Preset, reverb.Level);
        AL.AlAuxiliaryEffectSloti(slot.Slot, AL.AlEffectslotEffect, AL.AlEffectNull); // forget what was sounding
        ConfigureReverb(slot.Effect, values);
        AL.AlAuxiliaryEffectSlotf(slot.Slot, AL.AlEffectslotGain, 0);
        AL.AlAuxiliaryEffectSloti(slot.Slot, AL.AlEffectslotEffect, (int)slot.Effect);
        slot.Loaded = reverb;
        slot.Weight = 0;
        slot.WetGain = values.WetGain;
        Ok("set the reverb");
    }

    internal static void ConfigureReverb(uint effect, in EfxReverb r)
    {
        AL.AlEffectf(effect, AL.AlEaxreverbDensity, r.Density);
        AL.AlEffectf(effect, AL.AlEaxreverbDiffusion, r.Diffusion);
        AL.AlEffectf(effect, AL.AlEaxreverbGain, r.Gain);
        AL.AlEffectf(effect, AL.AlEaxreverbGainhf, r.GainHf);
        AL.AlEffectf(effect, AL.AlEaxreverbDecayTime, r.DecayTime);
        AL.AlEffectf(effect, AL.AlEaxreverbDecayHfratio, r.DecayHfRatio);
        AL.AlEffectf(effect, AL.AlEaxreverbReflectionsGain, r.ReflectionsGain);
        AL.AlEffectf(effect, AL.AlEaxreverbReflectionsDelay, r.ReflectionsDelay);
        AL.AlEffectf(effect, AL.AlEaxreverbLateReverbGain, r.LateReverbGain);
        AL.AlEffectf(effect, AL.AlEaxreverbLateReverbDelay, r.LateReverbDelay);
        AL.AlEffectf(effect, AL.AlEaxreverbAirAbsorptionGainhf, r.AirAbsorptionGainHf);
        AL.AlEffectf(effect, AL.AlEaxreverbRoomRolloffFactor, r.RoomRolloffFactor);
    }
}
