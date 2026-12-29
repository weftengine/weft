using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;
using static Weft.Content.ColladaDocument;

namespace Weft.Content;

/// <summary>What a <c>&lt;channel&gt;</c> writes over time into a transform of a node: all of it, or one of its numbers.</summary>
internal sealed record ColladaChannel(string Node, string[] Below, string Address, float[] Times, ColladaSource Values, bool[] Steps)
{
    private const int MaxBelow = 32;

    /// <summary>The sid of the transform, where <see cref="Address"/> is not one as it stands (a sid may have a dot).</summary>
    public string Transform { get; } = Address.IndexOfAny(['.', '(']) is var at and >= 0 ? Address[..at] : Address;

    /// <summary>The number of the value that <see cref="Address"/> names after <see cref="Transform"/>; -1 for all of them, -2 for none.</summary>
    public int Component { get; } = IndexOf(Address.IndexOfAny(['.', '(']) is var at and >= 0 ? Address[at..].TrimStart('.') : "");

    private static int IndexOf(string Member)
    {
        switch (Member)
        {
            case "":
                return -1;
            case "X":
                return 0;
            case "Y":
                return 1;
            case "Z":
                return 2;
            case "ANGLE":
                return 3;
        }

        // (column)(row) of a matrix, or (i) of a vector.
        string[] parts = Member.Trim('(', ')').Split(")(");
        return parts.Length is 1 or 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first)
            ? parts.Length == 1 ? first : int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int row) && first < 4 && row < 4 ? (row * 4) + first : -2
            : -2;
    }

    /// <summary>Writes the value at <paramref name="time"/> into <paramref name="values"/>, the numbers of the transform.</summary>
    public void Apply(float time, float[] values, int index)
    {
        int at = Array.BinarySearch(Times, time);
        int from = at >= 0 ? at : Math.Max(~at - 1, 0);
        int to = at >= 0 || ~at == 0 || ~at >= Times.Length ? from : ~at;
        float t = to == from || Steps[from] ? 0f : (time - Times[from]) / (Times[to] - Times[from]);
        ReadOnlySpan<float> a = Values.All(from), b = Values.All(to);
        if (index >= 0)
        {
            if (index < values.Length)
            {
                values[index] = a[0] + ((b[0] - a[0]) * t);
            }
        }
        else if (index == -1)
        {
            for (int i = 0; i < Math.Min(values.Length, a.Length); i++)
            {
                values[i] = a[i] + ((b[i] - a[i]) * t);
            }
        }
    }

    /// <summary>The channels of the file's clips; without clips, one with every channel there is.</summary>
    public static List<(string Name, List<ColladaChannel> Channels)> ReadClips(ColladaDocument file)
    {
        const int MaxClips = 4096;
        const int MaxChannels = 200_000; // every clip copies the channels it names, as often as it names them
        XElement[] top = [.. file.Library("library_animations", "animation")];
        var read = new Dictionary<XElement, ColladaChannel?>();
        var clips = new List<(string, List<ColladaChannel>)>();
        int total = 0;

        List<ColladaChannel> Under(IEnumerable<XElement> animations)
        {
            var channels = new List<ColladaChannel>();
            var seen = new HashSet<XElement>();
            foreach (XElement element in animations.SelectMany(a => a.DescendantsAndSelf()))
            {
                // A clip may name one animation any number of times.
                file.Spend(1);
                if (element.Name.LocalName != "channel" || !seen.Add(element))
                {
                    continue;
                }

                if (!read.TryGetValue(element, out ColladaChannel? channel))
                {
                    read[element] = channel = Read(file, element);
                }

                if (channel is not null)
                {
                    channels.Add(channel);
                    if (++total > MaxChannels)
                    {
                        throw file.Damaged($"its animations hold more than {MaxChannels} channels.");
                    }
                }
            }

            return channels;
        }

        foreach (XElement clip in file.Library("library_animation_clips", "animation_clip"))
        {
            if (clips.Count == MaxClips)
            {
                throw file.Damaged($"it has more than {MaxClips} animation clips.");
            }

            List<ColladaChannel> channels = Under(Children(clip, "instance_animation").Select(i => file.Require(i, "url")));
            if (channels.Count > 0)
            {
                clips.Add((Short(clip.Attribute("name")?.Value ?? clip.Attribute("id")?.Value ?? ""), channels));
            }
        }

        if (clips.Count == 0 && Under(top) is { Count: > 0 } all)
        {
            clips.Add((Short(top[0].Attribute("name")?.Value ?? top[0].Attribute("id")?.Value ?? "animation"), all));
        }

        return clips;
    }

    // Null for a channel that moves no node: one of a morph's weight, a light's colour.
    private static ColladaChannel? Read(ColladaDocument file, XElement channel)
    {
        // The id of a node, the sids of the nodes below it that lead to the one moved, and what of that one.
        string[] target = (channel.Attribute("target")?.Value ?? "").Split('/');
        if (target.Length < 2 || target.Length > MaxBelow + 2)
        {
            return null;
        }

        XElement sampler = file.Require(channel, "source");
        ColladaSource times = file.Source(Input(sampler, "INPUT") ?? throw file.Damaged("an animation <sampler> has no times."));
        ColladaSource values = file.Source(Input(sampler, "OUTPUT") ?? throw file.Damaged("an animation <sampler> has no values."));
        ColladaSource? interpolation = Input(sampler, "INTERPOLATION") is { } how ? file.Source(how) : null;
        if (times.Count == 0 || values.Count != times.Count || values.Floats.Length == 0 || times.Floats.Length == 0)
        {
            return null;
        }

        // Any number of channels may share a sampler, and each has its own keys.
        file.Spend(times.Count);
        var keys = new float[times.Count];
        var steps = new bool[times.Count];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = times.All(i)[0];
            if (i > 0 && keys[i] < keys[i - 1])
            {
                throw file.Damaged("the times of an animation go backwards.");
            }

            steps[i] = interpolation is not null && i < interpolation.Count && interpolation.Names.Length > 0 && interpolation.Name(i) == "STEP";
        }

        return new ColladaChannel(target[0], target[1..^1], target[^1], keys, values, steps);
    }
}
