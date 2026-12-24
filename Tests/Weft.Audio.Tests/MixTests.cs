using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.OpenAL;
using Weft.Reflection;
using Xunit;
using AL = Weft.Native.OpenAL.OpenAL;
using Entity = Weft.Reflection.Entity;

namespace Weft.Audio.Tests;

/// <summary>A run of its own, for tests that compare two mixes.</summary>
internal sealed class Run_ : AudioFixture
{
    public static WavFile Of(Action<Run_> setUp, double seconds)
    {
        using var run = new Run_();
        setUp(run);
        run.Run(seconds);
        return run.Finish();
    }

    public AudioSystem System => Audio;

    public AudioSound Sound(string name, byte[] bytes, bool is3D = false, bool loop = false) => Audio.LoadSound(Write(name, bytes), is3D: is3D, loop: loop);

    public Entity Ear() => Listener();

    public Entity At(double x, double z = 0) => Emitter(new Double3(x, 0, z));
}

internal static class Effects
{
    public static AudioEffect Echo(float delay = 0.2f) =>
        new(AudioEffectType.Echo, new Dictionary<string, float> { ["delay"] = delay, ["lr_delay"] = 0, ["damping"] = 0, ["feedback"] = 0.5f, ["spread"] = 0 });

    public static AudioEffect DullEqualizer() =>
        new(AudioEffectType.Equalizer, new Dictionary<string, float> { ["high_gain"] = 0.126f, ["high_cutoff"] = 4000, ["mid2_gain"] = 0.126f, ["mid2_center"] = 6000 });
}

[Collection("Audio")]
public class BusEffectTests : AudioFixture
{
    private static WavFile Click(Action<AudioBus>? bus) => Run_.Of(
        r =>
        {
            r.Ear();
            AudioSound sound = r.Sound("click.wav", WavFile.Click());
            bus?.Invoke(r.System.GetBus("fx"));
            sound.Play("fx");
        },
        0.8);

    [Fact]
    public void AnEchoPutsEnergyAtItsDelayAfterAClick()
    {
        WavFile plain = Click(null);
        WavFile echoed = Click(b => b.SetEffects([Effects.Echo()]));

        Assert.True(plain.Rms(0, 0.195, 0.23) < 1e-4, $"plain {plain.Rms(0, 0.195, 0.23)}");
        Assert.True(echoed.Rms(0, 0.195, 0.23) > 0.01, $"echoed {echoed.Rms(0, 0.195, 0.23)}");
        Assert.True(echoed.Rms(0, 0, 0.01) > 0.1, "the dry click is still there");
        Assert.True(echoed.Rms(0, 0.08, 0.17) < 1e-3, "nothing between");
    }

    [Fact]
    public void AChainProcessesInOrderEachSlotFeedingTheNext()
    {
        Listener();
        AudioBus bus = Audio.GetBus("fx");
        bus.SetEffects([Effects.Echo(), Effects.DullEqualizer()]);
        uint[] slots = bus.Chain!.Slots;
        Assert.Equal(2, slots.Length);
        Assert.Equal((int)slots[1], Target(slots[0]));
        Assert.Equal(0, Target(slots[1]));
        Assert.Equal(2, Audio.ChainSlotCount);
        Assert.Equal(2, bus.EffectCount);

        WavFile echoOnly = Click(b =>
        {
            b.Dry = 0;
            b.SetEffects([Effects.Echo()]);
        });
        WavFile both = Click(b =>
        {
            b.Dry = 0;
            b.SetEffects([Effects.Echo(), Effects.DullEqualizer()]);
        });

        // The echo's output does not reach the speakers by itself (nothing before the delay), and what the equalizer is fed is the echo: the same repeat, without its highs.
        Assert.True(both.Rms(0, 0, 0.15) < 1e-3, "no dry and no unprocessed sound");
        Assert.True(both.Rms(0, 0.195, 0.23) > 0.003, $"{both.Rms(0, 0.195, 0.23)}");
        double kept = both.HighRms(0, 0.195, 0.23) / echoOnly.HighRms(0, 0.195, 0.23);
        Assert.True(kept < 0.5, $"highs kept {kept}");
    }

    private static unsafe int Target(uint slot)
    {
        int target;
        AL.AlGetAuxiliaryEffectSloti(slot, AL.AlEffectslotTargetSoft, &target);
        return target;
    }

    [Fact]
    public void WetZeroSendsNothingToTheChain()
    {
        WavFile plain = Click(null);
        WavFile dryOnly = Click(b =>
        {
            b.Wet = 0;
            b.SetEffects([Effects.Echo()]);
        });
        WavFile nothing = Click(b =>
        {
            b.Wet = 0;
            b.Dry = 0;
            b.SetEffects([Effects.Echo()]);
        });

        Assert.True(dryOnly.Rms(0, 0.195, 0.23) < 1e-4);
        Assert.Equal(plain.Rms(0, 0, 0.05), dryOnly.Rms(0, 0, 0.05), 1e-4);
        Assert.True(nothing.Rms(0, 0, 0.8) < 1e-4, $"{nothing.Rms(0, 0, 0.8)}");
    }

    [Fact]
    public void TheMasterBusesChainHearsEveryBus()
    {
        WavFile wav = Run_.Of(
            r =>
            {
                r.Ear();
                r.System.GetBus("master").SetEffects([Effects.Echo()]);
                r.Sound("click.wav", WavFile.Click()).Play("anything");
            },
            0.5);
        Assert.True(wav.Rms(0, 0.195, 0.23) > 0.01);
    }

    [Fact]
    public void AnEffectIsFedLessByAVoiceFarAway()
    {
        static double Echo(double distance) => Run_.Of(
            r =>
            {
                r.Ear();
                AudioBus bus = r.System.GetBus("fx");
                bus.SetEffects([Effects.Echo()]);
                r.Sound("click.wav", WavFile.Click(), is3D: true).Play("fx", entity: r.At(0, -distance));
            },
            0.5).Rms(0, 0.195, 0.23);

        double near = Echo(1);
        double far = Echo(10);
        Assert.Equal(0.1, far / near, 0.03);
    }

    [Fact]
    public void AChainCanBeReplacedAndClearedWhileItsVoicesPlay()
    {
        Listener();
        AudioBus bus = Audio.GetBus("fx");
        bus.Wet = 0.5f;
        bus.SetEffects([Effects.Echo()]);
        AudioVoice voice = Audio.LoadSound(Write("noise.wav", WavFile.Noise(2)), is3D: false, loop: true).Play("fx");
        Run(0.2);
        bus.SetEffects([new AudioEffect(AudioEffectType.Chorus), new AudioEffect(AudioEffectType.Flanger), new AudioEffect(AudioEffectType.Distortion)]);
        Run(0.2);
        bus.SetEffects([new AudioEffect(AudioEffectType.Compressor), new AudioEffect(AudioEffectType.Reverb, preset: ReverbPreset.Hangar)]);
        Run(0.2);
        Assert.Equal(2, Audio.ChainSlotCount);
        bus.ClearEffects();
        Run(0.2);
        Assert.Equal(0, Audio.ChainSlotCount);
        Assert.True(voice.IsPlaying);
        bus.SetEffects([Effects.Echo()]);
        bus.Destroy();
        Assert.Equal(0, AL.AlGetError());
        Assert.True(Finish().Rms(0, 0.65, 0.8) > 0.05);
    }

    [Fact]
    public void ABusWithNothingSetMakesNoEffectAndNoFilter()
    {
        Listener();
        AudioBus bus = Audio.GetBus("plain");
        Audio.LoadSound(Write("noise.wav", WavFile.Noise(1)), is3D: false).Play("plain");
        Run(0.2);
        Assert.Equal(0, Audio.ChainSlotCount);
        Assert.Equal(0, Audio.FilterCount);
        bus.SetFilter(new AudioFilter(AudioFilterType.Lowpass, gainHf: 0.1f));
        Run(0.1);
        Assert.Equal(1, Audio.FilterCount);
        Assert.Equal(0, Audio.ChainSlotCount);
    }

    [Fact]
    public void AFilterTakesOffItsBusesHighsAndNotAnothers()
    {
        static WavFile Two(Action<AudioSystem> set) => Run_.Of(
            r =>
            {
                r.Ear();
                AudioSound noise = r.Sound("noise.wav", WavFile.Noise(1), is3D: true);
                set(r.System);
                noise.Play("left", entity: r.At(-1));
                noise.Play("right", entity: r.At(1));
            },
            0.5);

        WavFile plain = Two(_ => { });
        WavFile low = Two(a => a.GetBus("left").SetFilter(new AudioFilter(AudioFilterType.Lowpass, gainHf: 0.05f)));

        Assert.True(low.HighRms(0, 0.1, 0.45) < plain.HighRms(0, 0.1, 0.45) * 0.4, "the filtered bus is duller");
        Assert.Equal(plain.HighRms(1, 0.1, 0.45), low.HighRms(1, 0.1, 0.45), plain.HighRms(1, 0.1, 0.45) * 0.01);

        // The high-pass and band-pass turn the low end down (below OpenAL's 250 Hz reference): a low tone shows it.
        static double Low(AudioFilter? filter) => Run_.Of(
            r =>
            {
                r.Ear();
                r.System.GetBus("fx").SetFilter(filter);
                r.Sound("low.wav", WavFile.Tone(60, 1)).Play("fx");
            },
            0.5).Rms(0, 0.1, 0.45);

        double open = Low(null);
        Assert.True(Low(new AudioFilter(AudioFilterType.Highpass, gainLf: 0.05f)) < open * 0.3);
        Assert.True(Low(new AudioFilter(AudioFilterType.Bandpass, gainLf: 0.05f, gainHf: 0.05f)) < open * 0.3);
        Assert.True(Low(new AudioFilter(AudioFilterType.Lowpass, gainHf: 0.05f)) > open * 0.9);

        WavFile removed = Two(a =>
        {
            a.GetBus("left").SetFilter(new AudioFilter(AudioFilterType.Lowpass, gainHf: 0.05f));
            a.GetBus("left").SetFilter(null);
        });
        Assert.Equal(plain.HighRms(0, 0.1, 0.45), removed.HighRms(0, 0.1, 0.45), plain.HighRms(0, 0.1, 0.45) * 0.01);
    }

    [Fact]
    public void WhatIsNotAnEffectOrAFilterIsAnErrorThatSaysWhy()
    {
        static string Error(Action act) => Assert.Throws<ValueException>(act).Message;

        Assert.Contains("no parameter 'speed'", Error(() => _ = new AudioEffect(AudioEffectType.Echo, new Dictionary<string, float> { ["speed"] = 1 })), StringComparison.Ordinal);
        Assert.Contains("between 0 and 0.207", Error(() => _ = new AudioEffect(AudioEffectType.Echo, new Dictionary<string, float> { ["delay"] = 1 })), StringComparison.Ordinal);
        Assert.Contains("whole number", Error(() => _ = new AudioEffect(AudioEffectType.Chorus, new Dictionary<string, float> { ["phase"] = 1.5f })), StringComparison.Ordinal);
        Assert.Contains("between", Error(() => _ = new AudioEffect(AudioEffectType.Echo, new Dictionary<string, float> { ["delay"] = float.NaN })), StringComparison.Ordinal);
        Assert.Contains("only a reverb", Error(() => _ = new AudioEffect(AudioEffectType.Echo, preset: ReverbPreset.Cave)), StringComparison.Ordinal);
        Assert.Contains("between 0 and 1", Error(() => _ = new AudioFilter(AudioFilterType.Lowpass, gainHf: 2)), StringComparison.Ordinal);
        Assert.Contains("no 'gain_lf'", Error(() => _ = new AudioFilter(AudioFilterType.Lowpass, gainLf: 0.5f)), StringComparison.Ordinal);

        AudioBus bus = Audio.GetBus("a");
        Assert.Contains("at most 8", Error(() => bus.SetEffects([.. Enumerable.Repeat(Effects.Echo(), 9)])), StringComparison.Ordinal);
        Assert.Contains("duck itself", Error(() => bus.DuckWhen(bus)), StringComparison.Ordinal);
        Assert.Contains("duck itself", Error(() => bus.DuckWhen(Audio.GetBus("master"))), StringComparison.Ordinal);
        Assert.Contains("between 0 and 1", Error(() => bus.DuckWhen(Audio.GetBus("b"), amount: 2)), StringComparison.Ordinal);
        Assert.Contains("not a snapshot", Error(() => Audio.PushSnapshot("nope")), StringComparison.Ordinal);
        Assert.Contains("not a snapshot", Error(() => Audio.PopSnapshot("nope")), StringComparison.Ordinal);
        Assert.Contains("0 or more", Error(() => Audio.DefineSnapshot("s", new Dictionary<string, SnapshotBus> { ["a"] = new(-1) })), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryParameterOfEveryEffectIsOneOpenAlTakes()
    {
        Listener();
        AudioBus bus = Audio.GetBus("fx");
        foreach (AudioEffectType type in Enum.GetValues<AudioEffectType>())
        {
            // At each end of every range: OpenAL must take what the engine lets through.
            foreach (bool top in new[] { false, true })
            {
                bus.SetEffects([AudioEffectExtremes.Of(type, top)]);
                Assert.Equal(0, AL.AlGetError());
                Assert.Equal(1, Audio.ChainSlotCount);
            }
        }
    }
}

internal static class AudioEffectExtremes
{
    private static readonly Dictionary<AudioEffectType, (string, float, float)[]> s_ranges = new()
    {
        [AudioEffectType.Echo] = [("delay", 0, 0.207f), ("lr_delay", 0, 0.404f), ("damping", 0, 0.99f), ("feedback", 0, 1), ("spread", -1, 1)],
        [AudioEffectType.Chorus] = [("waveform", 0, 1), ("phase", -180, 180), ("rate", 0, 10), ("depth", 0, 1), ("feedback", -1, 1), ("delay", 0, 0.016f)],
        [AudioEffectType.Flanger] = [("waveform", 0, 1), ("phase", -180, 180), ("rate", 0, 10), ("depth", 0, 1), ("feedback", -1, 1), ("delay", 0, 0.004f)],
        [AudioEffectType.Distortion] = [("edge", 0, 1), ("gain", 0.01f, 1), ("lowpass_cutoff", 80, 24000), ("eq_center", 80, 24000), ("eq_bandwidth", 80, 24000)],
        [AudioEffectType.Equalizer] =
        [
            ("low_gain", 0.126f, 7.943f), ("low_cutoff", 50, 800), ("mid1_gain", 0.126f, 7.943f), ("mid1_center", 200, 3000), ("mid1_width", 0.01f, 1),
            ("mid2_gain", 0.126f, 7.943f), ("mid2_center", 1000, 8000), ("mid2_width", 0.01f, 1), ("high_gain", 0.126f, 7.943f), ("high_cutoff", 4000, 16000),
        ],
        [AudioEffectType.Compressor] = [("on_off", 0, 1)],
        [AudioEffectType.Reverb] =
        [
            ("density", 0, 1), ("diffusion", 0, 1), ("gain", 0, 1), ("gain_hf", 0, 1), ("gain_lf", 0, 1), ("decay_time", 0.1f, 20), ("decay_hf_ratio", 0.1f, 2), ("decay_lf_ratio", 0.1f, 2),
            ("reflections_gain", 0, 3.16f), ("reflections_delay", 0, 0.3f), ("late_reverb_gain", 0, 10), ("late_reverb_delay", 0, 0.1f), ("echo_time", 0.075f, 0.25f), ("echo_depth", 0, 1),
            ("modulation_time", 0.04f, 4), ("modulation_depth", 0, 1), ("air_absorption_gain_hf", 0.892f, 1), ("hf_reference", 1000, 20000), ("lf_reference", 20, 1000),
            ("room_rolloff_factor", 0, 10), ("decay_hf_limit", 0, 1),
        ],
    };

    public static AudioEffect Of(AudioEffectType type, bool top) =>
        new(type, s_ranges[type].ToDictionary(r => r.Item1, r => top ? r.Item3 : r.Item2));
}

[Collection("Audio")]
public class ReverbFadeTests : AudioFixture
{
    private const float Frame = 1024f / 48000;

    private Entity Zone(double x, ReverbPreset preset, float fade)
    {
        Entity zone = Ecs.CreateEntity();
        Ecs.Set(zone, new Transform(new Double3(x, 0, 0), Quaternion.Identity, Vector3.One));
        Ecs.Set(zone, new ReverbZone { HalfExtents = new Vector3(5), Preset = (byte)preset, FadeTime = fade });
        return zone;
    }

    private void Move(Entity ear, double x) => Ecs.Set(ear, new Transform(new Double3(x, 0, 0), Quaternion.Identity, Vector3.One));

    /// <summary>Steps and checks that no slot's gain moves faster than the drain does.</summary>
    private void Smoothly(double seconds, ref float[] last)
    {
        for (double t = 0; t < seconds; t += Frame)
        {
            Run(Frame);
            float[] now = [.. Audio.ReverbSlotGains.Select(s => s.Gain)];
            for (int i = 0; i < now.Length; i++)
            {
                // The wet gain of a preset is below 0.75, and the fastest ramp crosses it in DrainTime (0.15 s), a frame at a time.
                Assert.True(Math.Abs(now[i] - last[i]) < 0.2f, $"a jump of slot {i}: {last[i]} to {now[i]}");
            }

            last = now;
        }
    }

    private float[] Gains() => [.. Audio.ReverbSlotGains.Select(s => s.Gain)];

    [Fact]
    public void GoingFromOneZoneToAnotherCrossfadesAndAThirdChangeDoesNotJump()
    {
        Entity ear = Listener();
        Zone(0, ReverbPreset.Cave, 1);
        Zone(20, ReverbPreset.Room, 1);
        Zone(40, ReverbPreset.Hangar, 1);
        Run(0.1);
        Assert.Equal(1, Audio.ReverbFade); // what is there at the start is there at once
        float cave = Gains().Max();
        Assert.True(cave > 0.2f);

        Move(ear, 20);
        Run(0.5);
        Assert.Equal(ReverbPreset.Room, Audio.CurrentReverb);
        Assert.InRange(Audio.ReverbFade, 0.4f, 0.6f);
        float[] half = Gains();
        Assert.All(half, g => Assert.True(g > 0.1f, $"both are heard: {g}"));
        Assert.True(half.Max() < cave + 0.01f);

        float[] last = half;
        Move(ear, 40); // a third while both sound
        Run(Frame);
        float[] after = Gains();
        for (int i = 0; i < 2; i++)
        {
            Assert.True(Math.Abs(after[i] - half[i]) < 0.2f, $"slot {i}: {half[i]} to {after[i]}");
        }

        last = after;
        Smoothly(2, ref last);
        Assert.Equal(1, Audio.ReverbFade);
        Assert.Single(Gains(), g => g > 0);

        Move(ear, 100); // out of every zone: it fades as the last one said
        Run(0.5);
        Assert.Equal(ReverbPreset.Off, Audio.CurrentReverb);
        Assert.InRange(Audio.ReverbFade, 0.4f, 0.6f);
        Run(0.6);
        Assert.All(Gains(), g => Assert.Equal(0, g));
        Assert.Equal(1, Audio.ReverbFade);
    }

    [Fact]
    public void TurningBackDuringAFadeReversesIt()
    {
        Entity ear = Listener();
        Zone(0, ReverbPreset.Cave, 1);
        Zone(20, ReverbPreset.Room, 1);
        Run(0.1);
        Move(ear, 20);
        Run(0.3);
        float[] at = Gains();
        Move(ear, 0);
        Run(Frame);
        float[] now = Gains();
        Assert.All(Enumerable.Range(0, 2), i => Assert.True(Math.Abs(at[i] - now[i]) < 0.05f));
        Assert.InRange(Audio.ReverbFade, 0.65f, 0.8f);
    }

    [Fact]
    public void ANegativeFadeTimeChangesAtOnceAndZeroIsOneSecond()
    {
        Entity ear = Listener();
        Zone(20, ReverbPreset.Cave, -1);
        Zone(40, ReverbPreset.Room, 0);
        Run(0.1);
        Move(ear, 20);
        Run(Frame);
        Assert.Equal(1, Audio.ReverbFade);
        Assert.Single(Gains(), g => g > 0.2f);

        Move(ear, 40);
        Run(0.5);
        Assert.InRange(Audio.ReverbFade, 0.4f, 0.6f);
    }

    [Fact]
    public void TheWetSoundOfAZoneRisesAndFallsOverItsFade()
    {
        Entity ear = Listener(new Double3(100, 0, 0));
        Zone(0, ReverbPreset.Cave, 1);
        AudioBus bus = Audio.GetBus("tone");
        bus.Dry = 0; // only the reverb is heard
        Audio.LoadSound(Write("noise.wav", WavFile.Noise(6)), is3D: false, loop: true).Play("tone");
        Run(0.5);
        Move(ear, 0);
        Run(2);
        Move(ear, 100);
        Run(2);
        WavFile wav = Finish();

        Assert.True(wav.Rms(0, 0.1, 0.45) < 1e-4, "outside");
        double early = wav.Rms(0, 0.55, 0.75);
        double full = wav.Rms(0, 2, 2.4);
        Assert.True(full > 0.01, $"full {full}");
        Assert.True(early < full * 0.5, $"early {early}, full {full}");
        double falling = wav.Rms(0, 2.9, 3.1);
        Assert.True(falling < full * 0.85 && falling > full * 0.15, $"falling {falling}, full {full}");
        Assert.True(wav.Rms(0, 3.8, 4.4) < 1e-4, $"gone {wav.Rms(0, 3.8, 4.4)}");
    }
}

[Collection("Audio")]
public class SnapshotAndDuckTests : AudioFixture
{
    private void Tone(string bus, Double3? at = null) =>
        Audio.LoadSound(Write("tone.wav", WavFile.Tone(440, 1)), is3D: at is not null, loop: true).Play(bus, entity: at is { } a ? Emitter(a) : default);

    private static Dictionary<string, SnapshotBus> Music(float volume, AudioFilter? filter = null) => new() { ["music"] = new SnapshotBus(volume, filter) };

    [Fact]
    public void ASnapshotFadesItsBusInDecibelsAndBackAndTwoMultiply()
    {
        Listener();
        Audio.DefineSnapshot("quiet", Music(0.25f));
        Audio.DefineSnapshot("half", Music(0.5f));
        Tone("music");
        Run(0.5);
        Audio.PushSnapshot("quiet", 1);
        Assert.Equal(["quiet"], Audio.Snapshots);
        Run(1.5); // 0.5 to 2.0
        Audio.PushSnapshot("half");
        Assert.Equal(["quiet", "half"], Audio.Snapshots);
        Run(0.5); // 2.0 to 2.5
        Audio.PopSnapshot("half");
        Audio.PopSnapshot("quiet", 1);
        Assert.Empty(Audio.Snapshots);
        Run(1.5);
        WavFile wav = Finish();

        double full = wav.Rms(0, 0.1, 0.45);
        Assert.Equal(0.5, wav.Rms(0, 0.95, 1.05) / full, 0.05); // half way in decibels: the square root of 0.25
        Assert.Equal(0.25, wav.Rms(0, 1.6, 1.95) / full, 0.01);
        Assert.Equal(0.125, wav.Rms(0, 2.1, 2.45) / full, 0.01);
        Assert.Equal(0.5, wav.Rms(0, 2.95, 3.05) / full, 0.05);
        Assert.Equal(1.0, wav.Rms(0, 3.6, 3.95) / full, 0.01);
    }

    [Fact]
    public void ASnapshotCanSilenceABusAndFilterItsDrySound()
    {
        Listener();
        Audio.DefineSnapshot("pause", new Dictionary<string, SnapshotBus>
        {
            ["left"] = new(1, new AudioFilter(AudioFilterType.Lowpass, gainHf: 0.05f)),
            ["right"] = new(0),
        });
        AudioSound noise = Audio.LoadSound(Write("noise.wav", WavFile.Noise(1)), loop: true);
        noise.Play("left", entity: Emitter(new Double3(-1, 0, 0)));
        noise.Play("right", entity: Emitter(new Double3(1, 0, 0)));
        Run(0.5);
        Audio.PushSnapshot("pause", 0.2f);
        Run(0.6);
        Audio.PopSnapshot("pause", 0.2f);
        Run(0.6);
        WavFile wav = Finish();

        Assert.True(wav.HighRms(0, 0.8, 1.05) < wav.HighRms(0, 0.1, 0.45) * 0.4);
        Assert.True(wav.Rms(1, 0.8, 1.05) < 1e-5);
        Assert.Equal(wav.HighRms(0, 0.1, 0.45), wav.HighRms(0, 1.4, 1.65), wav.HighRms(0, 0.1, 0.45) * 0.05);
        Assert.Equal(wav.Rms(1, 0.1, 0.45), wav.Rms(1, 1.4, 1.65), wav.Rms(1, 0.1, 0.45) * 0.05);
    }

    [Fact]
    public void MusicDucksWhileADialogueVoicePlaysAndComesBack()
    {
        Listener();
        Tone("music", new Double3(-1, 0, 0));
        Audio.GetBus("music").DuckWhen(Audio.GetBus("dialogue"), amount: 0.25f, attack: 0.2f, release: 0.4f);
        AudioSound line = Audio.LoadSound(Write("line.wav", WavFile.Tone(300, 3)));
        Run(0.5);
        AudioVoice voice = line.Play("dialogue", entity: Emitter(new Double3(1, 0, 0)));
        Run(0.6); // to 1.1
        voice.Paused = true;
        Run(0.6); // to 1.7: a paused line does not duck
        voice.Paused = false;
        Run(0.4); // to 2.1
        voice.Stop();
        Run(0.9);
        WavFile wav = Finish();

        double full = wav.Rms(0, 0.1, 0.45);
        Assert.InRange(wav.Rms(0, 0.57, 0.62) / full, 0.3, 0.9); // on the way down
        Assert.Equal(0.25, wav.Rms(0, 0.8, 1.05) / full, 0.01);
        Assert.Equal(1.0, wav.Rms(0, 1.55, 1.68) / full, 0.01);
        Assert.Equal(0.25, wav.Rms(0, 1.95, 2.08) / full, 0.01);
        Assert.Equal(0.5, wav.Rms(0, 2.28, 2.34) / full, 0.08); // half way back, in decibels
        Assert.Equal(1.0, wav.Rms(0, 2.65, 2.95) / full, 0.01);
    }

    [Fact]
    public void ADuckThatIsRemovedLetsGoAndDucksAndSnapshotsMultiply()
    {
        Listener();
        Tone("music", new Double3(-1, 0, 0));
        AudioBus music = Audio.GetBus("music");
        music.DuckWhen(Audio.GetBus("dialogue"), amount: 0.5f, attack: 0, release: 0.2f);
        Audio.DefineSnapshot("half", Music(0.5f));
        Audio.PushSnapshot("half");
        music.Volume = 0.8f;
        Audio.LoadSound(Write("line.wav", WavFile.Tone(300, 3))).Play("dialogue", entity: Emitter(new Double3(1, 0, 0)));
        Run(0.3);
        Assert.Equal(0.25f, music.ModGain, 1e-4f);
        Assert.Equal(0.5f * 0.8f * 0.25f, AudioSystem.MixGain(0.5f, music, Audio.GetBus("master")), 1e-4f);
        music.StopDuckingWhen(Audio.GetBus("dialogue"));
        Run(0.4);
        Assert.Equal(0.5f, music.ModGain, 1e-4f);
        Assert.Empty(music.Ducks);
    }
}

[Collection("Audio")]
public class HrtfTests : AudioFixture
{
    private static WavFile Side(AudioHrtf hrtf)
    {
        return Run_.Of(
            r =>
            {
                r.Ear();
                r.System.Hrtf = hrtf;
                r.Sound("noise.wav", WavFile.Noise(1), is3D: true).Play(entity: r.At(3));
            },
            0.5);
    }

    [Fact]
    public void TheStatusSaysWhatWasAskedAndTheNameWhichDataSet()
    {
        Listener();
        Assert.Equal(AudioHrtf.Auto, Audio.Hrtf);
        Assert.Equal("disabled", Audio.HrtfStatus); // nothing asks for it on a loopback device
        Assert.Equal("", Audio.HrtfName);
        Audio.Hrtf = AudioHrtf.On;
        Assert.Equal("enabled", Audio.HrtfStatus);
        Assert.NotEqual("", Audio.HrtfName);
        Audio.Hrtf = AudioHrtf.Off;
        Assert.Equal("disabled", Audio.HrtfStatus);
        Audio.Hrtf = AudioHrtf.Auto;
        Assert.Equal("disabled", Audio.HrtfStatus);
    }

    [Fact]
    public void WithHrtfASourceToTheSideReachesTheFarEarToo()
    {
        WavFile off = Side(AudioHrtf.Off);
        WavFile on = Side(AudioHrtf.On);

        // Panned, the right-hand source is silent in the left ear; through the head it is there, quieter and duller than in the right.
        Assert.True(off.Rms(0, 0.1, 0.45) < off.Rms(1, 0.1, 0.45) * 0.01);
        Assert.True(on.Rms(0, 0.1, 0.45) > on.Rms(1, 0.1, 0.45) * 0.05, $"{on.Rms(0, 0.1, 0.45)} {on.Rms(1, 0.1, 0.45)}");
        Assert.True(on.Rms(0, 0.1, 0.45) < on.Rms(1, 0.1, 0.45) * 0.6);
    }

    [Fact]
    public void ChangingHrtfKeepsWhatIsPlayingAndItsEffects()
    {
        Listener();
        AudioBus bus = Audio.GetBus("fx");
        bus.Dry = 0;
        bus.SetEffects([Effects.Echo()]);
        Audio.LoadSound(Write("noise.wav", WavFile.Noise(3)), is3D: false, loop: true).Play("fx");
        Run(0.5);
        Audio.Hrtf = AudioHrtf.On;
        Run(0.5);
        Audio.Hrtf = AudioHrtf.Off;
        Run(0.5);
        WavFile wav = Finish();
        Assert.True(wav.Rms(0, 0.7, 0.95) > 0.02);
        Assert.True(wav.Rms(0, 1.2, 1.45) > 0.02);
    }

    [Fact]
    public void AnInactiveSystemKeepsWhatIsAskedOfIt()
    {
        AudioSystem audio = Audio;
        audio.Dispose();
        audio.Hrtf = AudioHrtf.On;
        Assert.Equal("unavailable", audio.HrtfStatus);
        Assert.Equal("", audio.HrtfName);
    }
}
