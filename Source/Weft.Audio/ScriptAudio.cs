using System;
using System.Collections.Generic;
using Weft.Reflection;

namespace Weft.Audio;

/// <summary>Reads the tables scripts describe effects, filters, snapshots and ducks with. Every unknown name or wrong type is an error that says which.</summary>
internal static class ScriptAudio
{
    public static List<AudioEffect> Effects(ScriptTable table)
    {
        using (table)
        {
            if (table.KindAt([]) != ScriptDataKind.Array)
            {
                throw new ValueException("set_effects takes a list of effects: { { type = \"echo\" }, ... }");
            }

            int count = table.LengthAt([]);
            if (count > AudioBus.MaxEffects)
            {
                throw new ValueException($"a bus may have at most {AudioBus.MaxEffects} effects, got {count}");
            }

            var effects = new List<AudioEffect>(count);
            for (int i = 0; i < count; i++)
            {
                effects.Add(Effect(table, DataPathSegment.Element(i)));
            }

            return effects;
        }
    }

    private static AudioEffect Effect(ScriptTable table, DataPathSegment at)
    {
        Require(table, [at], "an effect is a table with a 'type'");
        string? type = null;
        ReverbPreset? preset = null;
        var parameters = new List<KeyValuePair<string, float>>();
        foreach (string key in table.KeysAt([at]))
        {
            Value value = table.GetValueAt([at, DataPathSegment.Field(key)]);
            switch (key)
            {
                case "type":
                    type = Text(value, "an effect's 'type'");
                    break;
                case "preset":
                    preset = Preset(Text(value, "a reverb's 'preset'"));
                    break;
                default:
                    bool flag = key is "on_off" or "decay_hf_limit" && value.Kind == ValueKind.Bool;
                    parameters.Add(new(key, flag ? value.ToBool() ? 1 : 0 : Number(value, $"the effect parameter '{key}'")));
                    break;
            }
        }

        return new AudioEffect(AudioEffect.TypeOf(type ?? throw new ValueException("an effect needs a 'type'")), parameters, preset);
    }

    public static AudioFilter Filter(ScriptTable table)
    {
        using (table)
        {
            return Filter(table, []);
        }
    }

    private static AudioFilter Filter(ScriptTable table, DataPathSegment[] path)
    {
        Require(table, path, "a filter is a table such as { type = \"lowpass\", gain_hf = 0.2 }");
        string? type = null;
        float gain = 1, gainLf = 1, gainHf = 1;
        bool hasLf = false, hasHf = false;
        foreach (string key in table.KeysAt(path))
        {
            Value value = table.GetValueAt([.. path, DataPathSegment.Field(key)]);
            switch (key)
            {
                case "type":
                    type = Text(value, "a filter's 'type'");
                    break;
                case "gain":
                    gain = Number(value, "a filter's 'gain'");
                    break;
                case "gain_lf":
                    (gainLf, hasLf) = (Number(value, "a filter's 'gain_lf'"), true);
                    break;
                case "gain_hf":
                    (gainHf, hasHf) = (Number(value, "a filter's 'gain_hf'"), true);
                    break;
                default:
                    throw new ValueException($"a filter has no field '{key}'; it has: type, gain, gain_lf, gain_hf");
            }
        }

        AudioFilterType kind = type switch
        {
            "lowpass" => AudioFilterType.Lowpass,
            "highpass" => AudioFilterType.Highpass,
            "bandpass" => AudioFilterType.Bandpass,
            _ => throw new ValueException(type is null ? "a filter needs a 'type'" : $"'{type}' is not a filter type; use \"lowpass\", \"highpass\" or \"bandpass\""),
        };
        if (kind == AudioFilterType.Lowpass && hasLf)
        {
            throw new ValueException("a lowpass filter has no 'gain_lf'");
        }

        if (kind == AudioFilterType.Highpass && hasHf)
        {
            throw new ValueException("a highpass filter has no 'gain_hf'");
        }

        return new AudioFilter(kind, gain, gainLf, gainHf);
    }

    public static Dictionary<string, SnapshotBus> Snapshot(ScriptTable table)
    {
        using (table)
        {
            Require(table, [], "a snapshot is a table { buses = { music = { volume = 0.3 } } }");
            foreach (string key in table.KeysAt([]))
            {
                if (key != "buses")
                {
                    throw new ValueException($"a snapshot has no field '{key}'; it has: buses");
                }
            }

            DataPathSegment buses = DataPathSegment.Field("buses");
            Require(table, [buses], "a snapshot needs 'buses', a table by bus name");
            var result = new Dictionary<string, SnapshotBus>(StringComparer.Ordinal);
            foreach (string name in table.KeysAt([buses]))
            {
                DataPathSegment[] path = [buses, DataPathSegment.Field(name)];
                Require(table, path, $"the snapshot's bus '{name}' is a table such as {{ volume = 0.3 }}");
                float volume = 1;
                AudioFilter? filter = null;
                foreach (string key in table.KeysAt(path))
                {
                    DataPathSegment[] field = [.. path, DataPathSegment.Field(key)];
                    switch (key)
                    {
                        case "volume":
                            volume = Number(table.GetValueAt(field), "a snapshot's 'volume'");
                            break;
                        case "filter":
                            filter = Filter(table, field);
                            break;
                        default:
                            throw new ValueException($"a snapshot's bus has no field '{key}'; it has: volume, filter");
                    }
                }

                result[name] = new SnapshotBus(volume, filter);
            }

            return result;
        }
    }

    public static void Duck(AudioBus bus, AudioBus other, ScriptTable options)
    {
        using (options)
        {
            Require(options, [], "duck_when takes a table such as { amount = 0.3 }, or nil");
            float amount = 0.3f, attack = 0.1f, release = 0.6f;
            foreach (string key in options.KeysAt([]))
            {
                Value value = options.GetValueAt([DataPathSegment.Field(key)]);
                switch (key)
                {
                    case "amount":
                        amount = Number(value, "a duck's 'amount'");
                        break;
                    case "attack":
                        attack = Number(value, "a duck's 'attack'");
                        break;
                    case "release":
                        release = Number(value, "a duck's 'release'");
                        break;
                    default:
                        throw new ValueException($"a duck has no field '{key}'; it has: amount, attack, release");
                }
            }

            bus.DuckWhen(other, amount, attack, release);
        }
    }

    // An empty table counts as a list, and as a table with no fields.
    private static void Require(ScriptTable table, ReadOnlySpan<DataPathSegment> path, string message)
    {
        ScriptDataKind kind = table.KindAt(path);
        if (kind != ScriptDataKind.Struct && !(kind == ScriptDataKind.Array && table.LengthAt(path) == 0))
        {
            throw new ValueException(message);
        }
    }

    private static string Text(Value value, string what) => value.Kind == ValueKind.String ? value.ToStringValue() : throw new ValueException($"{what} must be a string");

    private static float Number(Value value, string what) => value.Kind is ValueKind.Int or ValueKind.Float ? value.ToSingle() : throw new ValueException($"{what} must be a number");

    private static ReverbPreset Preset(string name)
    {
        foreach (ReverbPreset preset in Enum.GetValues<ReverbPreset>())
        {
            if (preset != ReverbPreset.Off && string.Equals(preset.ToString(), name, StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }

        throw new ValueException($"'{name}' is not a reverb preset; use one of: generic, room, hallway, garage, barn, hangar, cave, forest, plain");
    }
}
