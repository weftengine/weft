using System;
using System.Collections.Generic;
using System.Globalization;
using Weft.Reflection;

namespace Weft.Audio;

/// <summary>What a snapshot does to one bus.</summary>
/// <param name="Volume">What the bus's volume is multiplied by, 0 and above.</param>
/// <param name="Filter">A filter on the bus's dry sound, or null.</param>
public readonly record struct SnapshotBus(float Volume = 1, AudioFilter? Filter = null);

// The mix: the bus effects, the snapshots, the ducking and the one place a voice's gain is computed.
public sealed partial class AudioSystem
{
    private sealed class ActiveSnapshot(string name)
    {
        public string Name { get; } = name;

        public float Weight { get; set; }

        /// <summary>1 while pushed, 0 once popped and fading out.</summary>
        public float Target { get; set; }

        public float Fade { get; set; }
    }

    private readonly Dictionary<string, IReadOnlyDictionary<string, SnapshotBus>> _snapshots = new(StringComparer.Ordinal);
    private readonly List<ActiveSnapshot> _activeSnapshots = [];
    private int _duckCount;

    /// <summary>
    /// The gain of a voice's source: its volume times its bus's and the master's, each with what snapshots and ducks make of it. The master volume (<see cref="Volume"/>) is the listener's gain and is
    /// applied by OpenAL on top.
    /// </summary>
    internal static float MixGain(float voiceVolume, AudioBus bus, AudioBus master)
    {
        float gain = voiceVolume * bus.EffectiveGain * bus.ModGain;
        return bus == master ? gain : gain * master.EffectiveGain * master.ModGain;
    }

    /// <summary>The names of the snapshots that are pushed (not the ones fading out), in the order they were pushed.</summary>
    [Property]
    public string[] Snapshots
    {
        get
        {
            var names = new List<string>();
            foreach (ActiveSnapshot snapshot in _activeSnapshots)
            {
                if (snapshot.Target > 0)
                {
                    names.Add(snapshot.Name);
                }
            }

            return [.. names];
        }
    }

    /// <summary>Defines a snapshot: what each named bus is multiplied and filtered by while it is pushed. Defining it again replaces it, at once if it is active.</summary>
    public void DefineSnapshot(string name, IReadOnlyDictionary<string, SnapshotBus> buses)
    {
        ArgumentNullException.ThrowIfNull(buses);
        if (string.IsNullOrEmpty(name))
        {
            throw new ValueException("a snapshot needs a name");
        }

        var copy = new Dictionary<string, SnapshotBus>(StringComparer.Ordinal);
        foreach ((string bus, SnapshotBus values) in buses)
        {
            if (!(values.Volume >= 0) || float.IsInfinity(values.Volume))
            {
                throw new ValueException(string.Create(CultureInfo.InvariantCulture, $"a snapshot's 'volume' must be 0 or more, got {values.Volume}"));
            }

            copy[GetBus(bus).Name] = values;
        }

        _snapshots[name] = copy;
        Remix();
    }

    /// <summary>Fades a snapshot in over <paramref name="fade"/> seconds (0: at once). Pushing one that is active only turns it round: there is one of each.</summary>
    [Method]
    public void PushSnapshot(string name, float fade = 0)
    {
        RequireSnapshot(name);
        ActiveSnapshot? snapshot = _activeSnapshots.Find(s => s.Name == name);
        if (snapshot is null)
        {
            snapshot = new ActiveSnapshot(name);
            _activeSnapshots.Add(snapshot);
        }

        snapshot.Target = 1;
        snapshot.Fade = fade;
        if (!(fade > 0) || !IsActive)
        {
            snapshot.Weight = 1;
        }

        Remix();
    }

    /// <summary>Fades a pushed snapshot out over <paramref name="fade"/> seconds (0: at once). Popping one that is not pushed does nothing.</summary>
    [Method]
    public void PopSnapshot(string name, float fade = 0)
    {
        RequireSnapshot(name);
        ActiveSnapshot? snapshot = _activeSnapshots.Find(s => s.Name == name);
        if (snapshot is null)
        {
            return;
        }

        snapshot.Target = 0;
        snapshot.Fade = fade;
        if (!(fade > 0) || !IsActive)
        {
            _activeSnapshots.Remove(snapshot);
        }

        Remix();
    }

    /// <summary>
    /// Defines a snapshot such as <c>{ buses = { music = { volume = 0.3, filter = { type = "lowpass", gain_hf = 0.2 } } } }</c>: what each named bus is multiplied and filtered by while the snapshot is
    /// pushed. Defining it again replaces it.
    /// </summary>
    [Method(Name = "define_snapshot")]
    private void ScriptDefineSnapshot(string name, ScriptTable snapshot) => DefineSnapshot(name, ScriptAudio.Snapshot(snapshot));

    private void RequireSnapshot(string name)
    {
        if (!_snapshots.ContainsKey(name))
        {
            throw new ValueException($"'{name}' is not a snapshot: define it with define_snapshot first");
        }
    }

    internal void SetDuck(AudioBus bus, AudioBus other, float amount, float attack, float release)
    {
        if (bus == other || bus.IsMaster || other.IsMaster)
        {
            throw new ValueException("a bus cannot duck itself (the master bus holds every bus, so it neither ducks nor is ducked by one)");
        }

        if (!(amount >= 0 && amount <= 1) || !(attack >= 0) || !(release >= 0))
        {
            throw new ValueException("a duck's 'amount' must be between 0 and 1, and its 'attack' and 'release' 0 or more seconds");
        }

        Duck? duck = bus.Ducks.Find(d => d.Trigger == other.Name);
        if (duck is null)
        {
            duck = new Duck(other.Name);
            bus.Ducks.Add(duck);
            _duckCount++;
        }

        (duck.Amount, duck.Attack, duck.Release, duck.Removed) = (amount, attack, release, false);
        Remix();
    }

    internal void RemoveDuck(AudioBus bus, AudioBus other)
    {
        Duck? duck = bus.Ducks.Find(d => d.Trigger == other.Name);
        if (duck is null)
        {
            return;
        }

        duck.Removed = true;
        if (duck.Progress <= 0 || duck.Release <= 0 || !IsActive)
        {
            bus.Ducks.Remove(duck);
            _duckCount--;
        }

        Remix();
    }

    /// <summary>Moves the snapshot fades and the ducks by a frame.</summary>
    private void UpdateMix(float dt)
    {
        if (_activeSnapshots.Count == 0 && _duckCount == 0)
        {
            return;
        }

        for (int i = _activeSnapshots.Count - 1; i >= 0; i--)
        {
            ActiveSnapshot snapshot = _activeSnapshots[i];
            snapshot.Weight = Toward(snapshot.Weight, snapshot.Target, dt, snapshot.Fade);
            if (snapshot.Target == 0 && snapshot.Weight <= 0)
            {
                _activeSnapshots.RemoveAt(i);
            }
        }

        if (_duckCount > 0)
        {
            AudioBus master = GetBus("master");
            foreach (AudioBus bus in _buses.Values)
            {
                for (int i = bus.Ducks.Count - 1; i >= 0; i--)
                {
                    Duck duck = bus.Ducks[i];
                    bool down = !duck.Removed && IsAnyVoiceOn(duck.Trigger, master);
                    duck.Progress = Toward(duck.Progress, down ? 1 : 0, dt, down ? duck.Attack : duck.Release);
                    if (duck.Removed && duck.Progress <= 0)
                    {
                        bus.Ducks.RemoveAt(i);
                        _duckCount--;
                    }
                }
            }
        }

        Recompute();
    }

    private bool IsAnyVoiceOn(string bus, AudioBus master)
    {
        foreach (Playback playback in _playbacks)
        {
            if (playback.Bus.Name == bus && playback.IsSounding(master))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><paramref name="from"/> moved toward <paramref name="to"/> (both 0 to 1) at the speed that crosses the whole way in <paramref name="seconds"/>.</summary>
    private static float Toward(float from, float to, float dt, float seconds)
    {
        if (!(seconds > 0))
        {
            return to;
        }

        float step = Math.Max(0, dt) / seconds;
        return to > from ? Math.Min(to, from + step) : Math.Max(to, from - step);
    }

    private void Recompute()
    {
        foreach (AudioBus bus in _buses.Values)
        {
            float gain = 1;
            FilterGains filter = FilterGains.One;
            foreach (ActiveSnapshot snapshot in _activeSnapshots)
            {
                if (_snapshots[snapshot.Name].TryGetValue(bus.Name, out SnapshotBus values))
                {
                    gain *= FilterGains.Faded(values.Volume, snapshot.Weight);
                    if (values.Filter is { } f)
                    {
                        filter *= f.Gains.Faded(snapshot.Weight);
                    }
                }
            }

            foreach (Duck duck in bus.Ducks)
            {
                gain *= FilterGains.Faded(duck.Amount, duck.Progress);
            }

            bus.ModGain = gain;
            bus.ModFilter = filter;
        }
    }

    /// <summary>Computes the buses again and gives the voices the result, between frames.</summary>
    private void Remix()
    {
        Recompute();
        ApplyAll();
    }

    private void ApplyAll()
    {
        if (!IsActive)
        {
            return;
        }

        foreach (Playback playback in _playbacks)
        {
            playback.Apply();
        }
    }
}
