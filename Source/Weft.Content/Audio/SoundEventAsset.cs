using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;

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

    private static readonly Lazy<SchemaSet> s_schema = new(LoadSchema);

    private static SchemaSet LoadSchema()
    {
        using Stream stream = typeof(SoundEventAsset).Assembly.GetManifestResourceStream(AssetFormats.SoundEvent.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of sound events is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "sfx.xsd");
        return set;
    }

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
    /// <exception cref="ContentException">The text is too long, not XML, of a newer version, or not a valid sound event.</exception>
    public static SoundEventAsset Parse(string xml, string origin)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return Parse(Encoding.UTF8.GetBytes(xml), origin);
    }

    /// <summary>
    /// Parses and validates a <see cref="SoundEventAsset"/> from the bytes of a file: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it. What the schema of the format does not know (an
    /// attribute that is misspelt) is a warning in the log and is left out.
    /// </summary>
    /// <exception cref="ContentException">The bytes are too many, damaged, of a newer version, or not a valid sound event.</exception>
    public static SoundEventAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw new ContentException($"'{origin}': sound event exceeds {MaxBytes} bytes.");
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.SoundEvent, origin);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        XmlNode root = document.Root;
        var clips = new List<SoundClipEntry>();
        foreach (XmlNode child in root.Children.Where(c => c.Name == "Clip"))
        {
            if (clips.Count >= MaxClips)
            {
                throw new ContentException($"'{origin}': exceeds {MaxClips} clips.");
            }

            string? path = child.Attribute("path");
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ContentException($"'{origin}': <Clip> is missing a non-empty 'path' attribute.");
            }

            float weight = ParseFloat(child, "weight", 1f, origin);
            if (weight <= 0f)
            {
                throw new ContentException($"'{origin}': <Clip> weight must be > 0.");
            }

            clips.Add(new SoundClipEntry(path.Trim(), weight));
        }

        var asset = new SoundEventAsset
        {
            Uid = document.Uid,
            Bus = root.Attribute("bus") ?? "sfx",
            Is3D = ParseBool(root, "is3d", true, origin),
            Loop = ParseBool(root, "loop", false, origin),
            VolumeMin = ParseFloat(root, "volumeMin", 1f, origin),
            VolumeMax = ParseFloat(root, "volumeMax", 1f, origin),
            PitchMin = ParseFloat(root, "pitchMin", 1f, origin),
            PitchMax = ParseFloat(root, "pitchMax", 1f, origin),
            Cooldown = ParseFloat(root, "cooldown", 0f, origin),
            MaxVoices = ParseInt(root, "maxVoices", 0, origin),
            MinDistance = ParseFloat(root, "minDistance", 1f, origin),
            MaxDistance = ParseFloat(root, "maxDistance", 0f, origin),
            Occlusion = ParseBool(root, "occlusion", false, origin),
            Clips = clips,
        };
        if (asset.VolumeMin < 0f || asset.VolumeMin > asset.VolumeMax)
        {
            throw new ContentException($"'{origin}': invalid volume range [{asset.VolumeMin}, {asset.VolumeMax}].");
        }

        if (asset.PitchMin <= 0f || asset.PitchMin > asset.PitchMax)
        {
            throw new ContentException($"'{origin}': invalid pitch range [{asset.PitchMin}, {asset.PitchMax}].");
        }

        if (asset.Cooldown < 0f || asset.MaxVoices < 0 || asset.MinDistance < 0f || asset.MaxDistance < 0f)
        {
            throw new ContentException($"'{origin}': negative cooldown, maxVoices, or distance.");
        }

        // Not errors, as for the other formats: events with such mistakes have always played.
        foreach (SchemaProblem problem in s_schema.Value.Decode(root, origin).Problems.Where(p => p.Severity == ProblemSeverity.Error))
        {
            Log.Warn("Content", problem.ToString());
        }

        return asset;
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
        var root = new XmlNode(AssetFormats.SoundEvent.RootElement!);
        root.SetAttribute("version", AssetFormats.SoundEvent.Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        root.SetAttribute("bus", Bus);
        root.SetAttribute("is3d", Is3D ? "true" : "false");
        root.SetAttribute("loop", Loop ? "true" : "false");
        root.SetAttribute("volumeMin", VolumeMin.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("volumeMax", VolumeMax.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("pitchMin", PitchMin.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("pitchMax", PitchMax.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("cooldown", Cooldown.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("maxVoices", MaxVoices.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("minDistance", MinDistance.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("maxDistance", MaxDistance.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("occlusion", Occlusion ? "true" : "false");
        foreach (SoundClipEntry clip in Clips)
        {
            var node = new XmlNode("Clip");
            node.SetAttribute("path", clip.Path);
            node.SetAttribute("weight", clip.Weight.ToString(CultureInfo.InvariantCulture));
            root.Children.Add(node);
        }

        return root.ToXml();
    }

    private static bool ParseBool(XmlNode node, string name, bool fallback, string origin) => node.Attribute(name) is not { } text
        ? fallback
        : bool.TryParse(text, out bool v) ? v : throw new ContentException($"'{origin}': invalid boolean '{text}' for '{name}'.");

    private static float ParseFloat(XmlNode node, string name, float fallback, string origin) => node.Attribute(name) is not { } text
        ? fallback
        : float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v) ? v : throw new ContentException($"'{origin}': invalid float '{text}' for '{name}'.");

    private static int ParseInt(XmlNode node, string name, int fallback, string origin) => node.Attribute(name) is not { } text
        ? fallback
        : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : throw new ContentException($"'{origin}': invalid integer '{text}' for '{name}'.");
}
