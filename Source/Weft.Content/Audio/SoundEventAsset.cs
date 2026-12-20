using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;

namespace Weft.Content.Audio;

/// <summary>One weighted audio clip entry inside a <see cref="SoundEventAsset"/>.</summary>
/// <param name="Path">Virtual path to the audio file (<c>res://...</c>).</param>
/// <param name="Weight">Relative selection weight (&gt; 0).</param>
public sealed record SoundClipEntry(string Path, float Weight = 1f);

/// <summary>
/// Authored sound event (<c>.wsfx</c> XML) describing randomized clip selection, volume/pitch variation,
/// cooldown, voice limit, 3D attenuation, and occlusion. Its format is the row <see cref="AssetFormats.SoundEvent"/>; the <c>uid</c> in its root is its identity, and a cooked pack holds it as cooked XML,
/// which <see cref="Load"/> and <see cref="Parse(ReadOnlySpan{byte}, string)"/> read as they read text.
/// </summary>
public sealed class SoundEventAsset
{
    /// <summary>File extension for sound event assets.</summary>
    public const string Extension = ".wsfx";

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>Maximum document size in bytes.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>Maximum number of clip entries per sound event.</summary>
    public const int MaxClips = 64;

    /// <summary>Target audio bus name.</summary>
    public string Bus { get; init; } = "sfx";

    /// <summary>Whether voices are spatialized in 3D.</summary>
    public bool Is3D { get; init; } = true;

    /// <summary>Whether playback loops.</summary>
    public bool Loop { get; init; }

    /// <summary>Minimum randomized volume multiplier.</summary>
    public float VolumeMin { get; init; } = 1f;

    /// <summary>Maximum randomized volume multiplier.</summary>
    public float VolumeMax { get; init; } = 1f;

    /// <summary>Minimum randomized pitch multiplier.</summary>
    public float PitchMin { get; init; } = 1f;

    /// <summary>Maximum randomized pitch multiplier.</summary>
    public float PitchMax { get; init; } = 1f;

    /// <summary>Minimum seconds between consecutive triggers of this event.</summary>
    public float Cooldown { get; init; }

    /// <summary>Maximum concurrent active voices for this event (0 = unlimited).</summary>
    public int MaxVoices { get; init; }

    /// <summary>3D reference distance in metres.</summary>
    public float MinDistance { get; init; } = 1f;

    /// <summary>3D maximum attenuation distance in metres (0 = default).</summary>
    public float MaxDistance { get; init; }

    /// <summary>Whether physics raycast occlusion is enabled on spawned voices.</summary>
    public bool Occlusion { get; init; }

    /// <summary>Weighted clip entries.</summary>
    public IReadOnlyList<SoundClipEntry> Clips { get; init; } = [];

    /// <summary>Selects a clip index using weighted random sampling, avoiding <paramref name="lastIndex"/> when possible.</summary>
    public int PickClipIndex(Random rng, int lastIndex)
    {
        ArgumentNullException.ThrowIfNull(rng);
        if (Clips.Count == 0)
        {
            return -1;
        }

        if (Clips.Count == 1)
        {
            return 0;
        }

        double total = 0.0;
        for (int i = 0; i < Clips.Count; i++)
        {
            if (i != lastIndex && Clips[i].Weight > 0f)
            {
                total += Clips[i].Weight;
            }
        }

        bool skipLast = total > 0.0;
        if (!skipLast)
        {
            for (int i = 0; i < Clips.Count; i++)
            {
                if (Clips[i].Weight > 0f)
                {
                    total += Clips[i].Weight;
                }
            }
        }

        if (total <= 0.0)
        {
            return 0;
        }

        double roll = rng.NextDouble() * total;
        double acc = 0.0;
        int fallback = 0;
        for (int i = 0; i < Clips.Count; i++)
        {
            if (skipLast && i == lastIndex)
            {
                continue;
            }

            float w = Clips[i].Weight;
            if (w <= 0f)
            {
                continue;
            }

            fallback = i;
            acc += w;
            if (roll <= acc)
            {
                return i;
            }
        }

        return fallback;
    }

    /// <summary>Parses and validates a <see cref="SoundEventAsset"/> from XML text.</summary>
    public static SoundEventAsset Parse(string xml, string origin)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (Encoding.UTF8.GetByteCount(xml) > MaxBytes)
        {
            throw new ContentException($"'{origin}': sound event exceeds {MaxBytes} bytes.");
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.None);
        }
        catch (XmlException e)
        {
            throw new ContentException($"'{origin}': invalid XML: {e.Message}");
        }

        XElement? root = doc.Root;
        if (root is null || root.Name.LocalName != "SoundEvent")
        {
            throw new ContentException($"'{origin}': expected <SoundEvent> root element.");
        }

        string bus = (string?)root.Attribute("bus") ?? "sfx";
        bool is3d = ParseBool(root.Attribute("is3d"), true, origin);
        bool loop = ParseBool(root.Attribute("loop"), false, origin);
        float volMin = ParseFloat(root.Attribute("volumeMin"), 1f, origin);
        float volMax = ParseFloat(root.Attribute("volumeMax"), 1f, origin);
        float pitchMin = ParseFloat(root.Attribute("pitchMin"), 1f, origin);
        float pitchMax = ParseFloat(root.Attribute("pitchMax"), 1f, origin);
        float cooldown = ParseFloat(root.Attribute("cooldown"), 0f, origin);
        int maxVoices = ParseInt(root.Attribute("maxVoices"), 0, origin);
        float minDist = ParseFloat(root.Attribute("minDistance"), 1f, origin);
        float maxDist = ParseFloat(root.Attribute("maxDistance"), 0f, origin);
        bool occlusion = ParseBool(root.Attribute("occlusion"), false, origin);
        AssetUid uid = AssetUid.TryParse((string?)root.Attribute("uid") ?? "", out AssetUid parsedUid) ? parsedUid : AssetUid.None;

        if (volMin < 0f || volMin > volMax)
        {
            throw new ContentException($"'{origin}': invalid volume range [{volMin}, {volMax}].");
        }

        if (pitchMin <= 0f || pitchMin > pitchMax)
        {
            throw new ContentException($"'{origin}': invalid pitch range [{pitchMin}, {pitchMax}].");
        }

        if (cooldown < 0f || maxVoices < 0 || minDist < 0f || maxDist < 0f)
        {
            throw new ContentException($"'{origin}': negative cooldown, maxVoices, or distance.");
        }

        var clips = new List<SoundClipEntry>();
        foreach (XElement child in root.Elements("Clip"))
        {
            if (clips.Count >= MaxClips)
            {
                throw new ContentException($"'{origin}': exceeds {MaxClips} clips.");
            }

            string? path = (string?)child.Attribute("path");
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ContentException($"'{origin}': <Clip> is missing a non-empty 'path' attribute.");
            }

            float weight = ParseFloat(child.Attribute("weight"), 1f, origin);
            if (!float.IsFinite(weight) || weight <= 0f)
            {
                throw new ContentException($"'{origin}': <Clip> weight must be > 0.");
            }

            clips.Add(new SoundClipEntry(path.Trim(), weight));
        }

        return new SoundEventAsset
        {
            Uid = uid,
            Bus = bus,
            Is3D = is3d,
            Loop = loop,
            VolumeMin = volMin,
            VolumeMax = volMax,
            PitchMin = pitchMin,
            PitchMax = pitchMax,
            Cooldown = cooldown,
            MaxVoices = maxVoices,
            MinDistance = minDist,
            MaxDistance = maxDist,
            Occlusion = occlusion,
            Clips = clips,
        };
    }

    /// <summary>Parses and validates a <see cref="SoundEventAsset"/> from the bytes of a file: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <exception cref="ContentException">The bytes are too many, damaged, or not a valid sound event.</exception>
    public static SoundEventAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw new ContentException($"'{origin}': sound event exceeds {MaxBytes} bytes.");
        }

        return Parse(XmlFile.Read(bytes, origin).ToXml(), origin);
    }

    /// <summary>Loads a <see cref="SoundEventAsset"/> from <paramref name="files"/> at <paramref name="path"/>, text or cooked.</summary>
    public static SoundEventAsset Load(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        return Parse(files.ReadAllBytes(path), path);
    }

    /// <summary>Serializes this sound event to deterministic XML.</summary>
    public string ToXml()
    {
        var root = new XElement(
            "SoundEvent",
            new XAttribute("version", AssetFormats.SoundEvent.Version.ToString(CultureInfo.InvariantCulture)));
        if (!Uid.IsNone)
        {
            root.Add(new XAttribute("uid", Uid.ToString()));
        }

        root.Add(
            new XAttribute("bus", Bus),
            new XAttribute("is3d", Is3D ? "true" : "false"),
            new XAttribute("loop", Loop ? "true" : "false"),
            new XAttribute("volumeMin", VolumeMin.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("volumeMax", VolumeMax.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("pitchMin", PitchMin.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("pitchMax", PitchMax.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("cooldown", Cooldown.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("maxVoices", MaxVoices.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("minDistance", MinDistance.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("maxDistance", MaxDistance.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("occlusion", Occlusion ? "true" : "false"));

        foreach (SoundClipEntry clip in Clips)
        {
            root.Add(new XElement(
                "Clip",
                new XAttribute("path", clip.Path),
                new XAttribute("weight", clip.Weight.ToString(CultureInfo.InvariantCulture))));
        }

        return new XDocument(root).ToString();
    }

    private static bool ParseBool(XAttribute? attr, bool fallback, string origin)
    {
        if (attr is null)
        {
            return fallback;
        }

        if (bool.TryParse(attr.Value, out bool v))
        {
            return v;
        }

        throw new ContentException($"'{origin}': invalid boolean '{attr.Value}' for '{attr.Name}'.");
    }

    private static float ParseFloat(XAttribute? attr, float fallback, string origin)
    {
        if (attr is null)
        {
            return fallback;
        }

        if (float.TryParse(attr.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v))
        {
            return v;
        }

        throw new ContentException($"'{origin}': invalid float '{attr.Value}' for '{attr.Name}'.");
    }

    private static int ParseInt(XAttribute? attr, int fallback, string origin)
    {
        if (attr is null)
        {
            return fallback;
        }

        if (int.TryParse(attr.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
        {
            return v;
        }

        throw new ContentException($"'{origin}': invalid integer '{attr.Value}' for '{attr.Name}'.");
    }
}
