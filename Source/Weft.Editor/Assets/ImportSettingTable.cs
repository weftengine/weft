using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Import;
using Weft.Core.Assets;

namespace Weft.Editor.Assets;

/// <summary>What kind of value an import setting takes.</summary>
public enum ImportSettingKind
{
    /// <summary><c>true</c> or <c>false</c>.</summary>
    Bool,

    /// <summary>One of a fixed list of words (<see cref="ImportSettingDef.Choices"/>).</summary>
    Choice,

    /// <summary>A whole number, from <see cref="ImportSettingDef.Min"/> to <see cref="ImportSettingDef.Max"/>.</summary>
    Whole,

    /// <summary>A number with a fraction, from <see cref="ImportSettingDef.Min"/> to <see cref="ImportSettingDef.Max"/>.</summary>
    Number,

    /// <summary>A whole number that is not negative (a frame count). A setting of this kind has no default: it is there or it is not.</summary>
    Count,

    /// <summary>A reference to another asset (<see cref="ImportSettingDef.AssetType"/>). It has no default either.</summary>
    Asset,
}

/// <summary>
/// One attribute of the root of a <c>.wimp</c> that a person sets, as the import settings panel knows it: which importer reads it, what kind of value it takes and the limits, its default and what it means. The
/// table of these (<see cref="ImportSettingTable"/>) is the only description the panel draws and validates from; a test checks it against <c>import.xsd</c>, so that it cannot drift from the schema.
/// </summary>
/// <param name="Importer">The importer that reads it: <c>image</c>, <c>model</c>, <c>sound</c> (the importers' names).</param>
/// <param name="Name">The attribute's name in the file.</param>
/// <param name="Kind">The kind of value.</param>
/// <param name="Default">What the importer uses when the attribute is not there, in the text the schema gives (<c>true</c>, <c>uastc</c>, <c>0.5</c>); null for a setting that is simply there or not.</param>
/// <param name="Label">The name the panel shows.</param>
/// <param name="Help">What it does, in a sentence or two: the tooltip.</param>
public sealed record ImportSettingDef(string Importer, string Name, ImportSettingKind Kind, string? Default, string Label, string Help)
{
    /// <summary>For <see cref="ImportSettingKind.Choice"/>: the words it takes, in the order the panel lists them (the default first).</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>For <see cref="ImportSettingKind.Asset"/>: the type of the asset, as the pickers know it.</summary>
    public string AssetType { get; init; } = "";

    /// <summary>Other importers that read the setting as well (a model's textures take the same <c>maxSize</c> as an image); the panel of each of them lists it.</summary>
    public IReadOnlyList<string> AlsoFor { get; init; } = [];

    /// <summary>The lowest value (<see cref="ImportSettingKind.Whole"/>, <see cref="ImportSettingKind.Number"/>), inclusive; null for no limit.</summary>
    public double? Min { get; init; }

    /// <summary>The highest value, inclusive; null for no limit.</summary>
    public double? Max { get; init; }

    /// <summary>The setting has no default: it is there or it is not (a loop point).</summary>
    public bool IsOptional => Default is null;

    /// <summary>
    /// Whether <paramref name="text"/> is a value this setting takes, and the text the file should have for it. An optional setting takes the empty text for "not set". The check is the table's own, written to say the
    /// same as the importer's schema (a test holds the two together).
    /// </summary>
    /// <param name="text">What the person typed or picked.</param>
    /// <param name="canonical">The value as it is written in the file (<c>true</c>, <c>-3</c>, <c>0.5</c>); empty for "not set". Empty when the text is not valid.</param>
    /// <returns>Null when the text is a valid value; otherwise what is wrong with it, in a sentence that names the setting.</returns>
    public string? Check(string text, out string canonical)
    {
        ArgumentNullException.ThrowIfNull(text);
        canonical = "";
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            if (IsOptional)
            {
                return null;
            }

            return $"{Name} needs a value ({Describe()}).";
        }

        switch (Kind)
        {
            case ImportSettingKind.Bool:
                switch (trimmed)
                {
                    case "true" or "1":
                        canonical = "true";
                        return null;
                    case "false" or "0":
                        canonical = "false";
                        return null;
                    default:
                        return $"{Name} is '{trimmed}': it has to be {Describe()}.";
                }

            case ImportSettingKind.Choice:
                if (Choices.Contains(trimmed, StringComparer.Ordinal))
                {
                    canonical = trimmed;
                    return null;
                }

                return $"{Name} is '{trimmed}': it has to be {Describe()}.";

            case ImportSettingKind.Whole or ImportSettingKind.Count:
                if (!long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long whole))
                {
                    return $"{Name} is '{trimmed}': it has to be {Describe()}.";
                }

                if (OutOfRange(whole))
                {
                    return $"{Name} is {whole}: it has to be {Describe()}.";
                }

                canonical = whole.ToString(CultureInfo.InvariantCulture);
                return null;

            case ImportSettingKind.Asset:
                if (ImportSettings.SkeletonProblem(trimmed, out AssetRef asset) is not null)
                {
                    return $"{Name} is '{trimmed}': it has to be {Describe()}.";
                }

                canonical = asset.ToString();
                return null;

            default:
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
                {
                    return $"{Name} is '{trimmed}': it has to be {Describe()}.";
                }

                if (OutOfRange(number))
                {
                    return $"{Name} is {trimmed}: it has to be {Describe()}.";
                }

                canonical = ((float)number).ToString("R", CultureInfo.InvariantCulture);
                return null;
        }
    }

    /// <summary>Whether <paramref name="text"/> is the default (an optional setting has none: it is the default when it is empty).</summary>
    public bool IsDefault(string text)
    {
        string? problem = Check(text, out string canonical);
        return problem is null && (IsOptional ? canonical.Length == 0 : string.Equals(canonical, CanonicalDefault, StringComparison.Ordinal));
    }

    /// <summary>The default as <see cref="Check"/> writes it (<c>0.5</c>, <c>true</c>); empty for an optional setting.</summary>
    public string CanonicalDefault
    {
        get
        {
            if (Default is null)
            {
                return "";
            }

            _ = Check(Default, out string canonical);
            return canonical;
        }
    }

    /// <summary>What a value may be, in words: <c>true or false</c>, <c>one of uastc, none</c>, <c>a whole number from -8 to 8</c>.</summary>
    public string Describe() => Kind switch
    {
        ImportSettingKind.Bool => "true or false",
        ImportSettingKind.Choice => "one of " + string.Join(", ", Choices),
        ImportSettingKind.Whole => "a whole number" + Range(),
        ImportSettingKind.Count => "a whole number of frames, 0 or more",
        ImportSettingKind.Asset => $"the path or the uid:// of a {AssetType}",
        _ => "a number" + Range(),
    };

    private string Range() => (Min, Max) switch
    {
        (double min, double max) => $" from {Format(min)} to {Format(max)}",
        (double min, null) => $" of {Format(min)} or more",
        (null, double max) => $" of {Format(max)} or less",
        _ => "",
    };

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private bool OutOfRange(double value) => Kind == ImportSettingKind.Count ? value < 0 || value > int.MaxValue : (Min is { } min && value < min) || (Max is { } max && value > max);
}

/// <summary>An element of a <c>.wimp</c> that the panel lists and does not edit: it is changed in the file's text (the panel says so and keeps it as it is).</summary>
/// <param name="Importer">The importer that reads it, or the one it is for.</param>
/// <param name="Name">The element's name.</param>
/// <param name="Help">What it is for.</param>
/// <param name="WrittenByImporter">The importer writes it (a model's <c>SubAsset</c> list): it is shown in the information, not as a setting.</param>
public sealed record ImportElementDef(string Importer, string Name, string Help, bool WrittenByImporter = false);

/// <summary>
/// The description of every import setting, in one place: what <see cref="ImportSettingsModel"/> draws, validates and writes from. The tests read <c>import.xsd</c> and check that every attribute and element of the
/// schema is here with the same default, limits and words, and that the importers it names are the ones the schema's own descriptions name, so a setting added to the schema and not to this table fails a test and does
/// not silently go missing from the panel.
/// </summary>
public static class ImportSettingTable
{
    /// <summary>The attributes of the root that the importer writes (and the person never sets): the UID, the version of the file, and the hash of the source the last import read.</summary>
    public static readonly IReadOnlyList<string> WrittenByImporter = ["uid", "version", "sourceHash"];

    /// <summary>
    /// The importers that read settings, by name, with the word that starts the description of their settings in <c>import.xsd</c> (<c>Textures:</c>): the schema says which importer an attribute is for only in
    /// its text, and the tests hold this table to it.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ImporterPrefixes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["image"] = "Textures:",
        ["model"] = "Models:",
        ["sound"] = "Sounds:",
        ["shader"] = "Shaders:",
    };

    /// <summary>Every setting a person sets, of every importer.</summary>
    public static readonly IReadOnlyList<ImportSettingDef> All =
    [
        new("image", "srgb", ImportSettingKind.Bool, "true", "sRGB colour", "The colours are sRGB (colour maps). Turn it off for data that is linear: roughness, masks, and normal maps (a normal map is linear whatever this says)."),
        new("image", "normalMap", ImportSettingKind.Bool, "false", "Normal map", "The image is a normal map: it is linear whatever sRGB colour says, and is compressed with the slower, more accurate encoder level and never with RDO, so that normals stay accurate."),
        new("image", "compression", ImportSettingKind.Choice, "uastc", "Compression", "uastc stores GPU-compressed blocks (transcoded to BC7 or ASTC when loaded, RGBA8 where the GPU has neither); none stores RGBA8: bigger, exact. A .ktx2 source keeps the payload it has.")
        {
            Choices = ["uastc", "none"],
        },
        new("image", "maxSize", ImportSettingKind.Choice, "none", "Max size", "The longest side, in pixels, that the image keeps: a bigger one is made smaller (its aspect ratio kept) before its mips are built and it is compressed. For a model it is the limit of each of its textures. none keeps every size, and also keeps the size against the game's default (Project > Settings, Import defaults).")
        {
            Choices = ["none", "32", "64", "128", "256", "512", "1024", "2048", "4096", "8192", "16384"],
            AlsoFor = ["model"],
        },
        new("image", "rdo", ImportSettingKind.Bool, "false", "RDO", "Optimize the compressed blocks for the rate (RDO): the file is a few percent smaller after zstd and the import takes more than twice as long. Off by default. A value written here, on or off, wins over the game's default (Project > Settings, Import defaults). For a model it applies to each of its textures. A normal map never uses it.")
        {
            AlsoFor = ["model"],
        },
        new("image", "mips", ImportSettingKind.Bool, "true", "Mip chain", "Build the smaller copies of the image that distant surfaces sample. Turn it off for images that are always seen at their size (the user interface)."),
        new("image", "group", ImportSettingKind.Choice, "world", "Group", "The group the texture belongs to: the quality setting applies per group. Kept in the texture file.")
        {
            Choices = ["world", "character", "ui", "effects", "lightmap"],
        },
        new("image", "lodBias", ImportSettingKind.Whole, "0", "Mip bias", "How many mip levels the quality setting drops more (positive) or fewer (negative) for this texture. Kept in the texture file.")
        {
            Min = -8,
            Max = 8,
        },
        new("image", "channels", ImportSettingKind.Choice, "rgba", "Channels", "rgba keeps colour and alpha. r says the texture is a mask read from its red channel only (linear whatever sRGB colour says), so that a cooked game may keep one channel. Kept in the texture file.")
        {
            Choices = ["rgba", "r"],
        },
        new("image", "alphaCoverage", ImportSettingKind.Bool, "false", "Keep alpha coverage", "The alpha is a coverage (for alpha-tested materials) that the mip levels keep against the cutoff. Kept in the texture file."),
        new("image", "alphaCutoff", ImportSettingKind.Number, "0.5", "Alpha cutoff", "The coverage reference of Keep alpha coverage, 0 to 1. Kept in the texture file.")
        {
            Min = 0,
            Max = 1,
        },
        new("model", "optimize", ImportSettingKind.Bool, "true", "Optimize meshes", "Merge duplicate vertices and reorder for the GPU's vertex cache."),
        new("model", "skeleton", ImportSettingKind.Asset, null, "Skeleton", "The skeleton (.wskl) that this model shares with others: the model gets its sockets. Clear it for none. New skeleton from this model, in the menu of the model, makes one.")
        {
            AssetType = "skeleton",
        },
        new("sound", "preload", ImportSettingKind.Choice, "source", "Imported as", "source keeps the sound file as it is (WAV, FLAC, MP3 or Ogg Vorbis; decoded when the game loads it). pcm decodes it when it is imported and keeps the samples as 16-bit PCM, so that loading needs no decoder: for short effects, a long sound is many times bigger. Not with stream.")
        {
            Choices = ["source", "pcm"],
        },
        new("sound", "stream", ImportSettingKind.Bool, "false", "Stream", "The game decodes the sound as it plays instead of whole (music, long ambience), unless the script that loads it says otherwise. Not with pcm."),
        new("sound", "loopStart", ImportSettingKind.Count, null, "Loop start (frame)", "The frame (sample) a loop of the sound goes back to. Replaces the loop the sound file declares itself; without a loop end the loop ends at the end of the sound. Empty: not set."),
        new("sound", "loopEnd", ImportSettingKind.Count, null, "Loop end (frame)", "The frame (sample) after the last one of the loop: after the loop start (0 when it is left out) and not after the length of the sound. Replaces the loop the sound file declares itself. Empty: not set."),
    ];

    /// <summary>The elements of a <c>.wimp</c>, which are listed and not edited here.</summary>
    public static readonly IReadOnlyList<ImportElementDef> Elements =
    [
        new("shader", "Variant", "One more version of the shader to compile, with these preprocessor defines (the version without defines is always compiled)."),
        new("model", "SubAsset", "A file the import makes from the model (a material or a texture), with the UID it was given the first time. The importer writes these.", WrittenByImporter: true),
        new("model", "MaterialRemap", "Use the material asset at ref in place of what the model has in that material slot."),
        new("model", "Socket", "A named attachment point (a hand, a muzzle) on a node of the model, at a position and rotation relative to it."),
        new("model", "Clip", "What a clip of the model moves of a character that has root motion: travel, height and turn, each false to keep it in the pose. The Clips section of the form edits these. Its loop, start and end are kept and not read yet."),
        new("model", "Lod", "A level of detail (kept for model levels of detail, which are not made yet)."),
        new("model", "Collision", "The collision shape made from the model when it is imported (none, box, convex_hull, decomposed, mesh), with the number of hulls, the resolution and the points of a hull for the ones that have them. The Collision section of the form edits it."),
        new("model", "Ragdoll", "The ragdoll made from the skeleton and the skin of a skinned model when it is imported: its mass, the scale of its radii, the joints that get a part, and Bone elements that override one joint's shape, mass and limits. The Ragdoll section of the form edits the first three."),
    ];

    /// <summary>The settings of the importer called <paramref name="importer"/>, in the order the panel draws them; none for an importer with no settings (a shader) or an unknown one.</summary>
    public static IReadOnlyList<ImportSettingDef> For(string importer) => [.. All.Where(d => string.Equals(d.Importer, importer, StringComparison.Ordinal) || d.AlsoFor.Contains(importer, StringComparer.Ordinal))];

    /// <summary>The elements the importer called <paramref name="importer"/> reads.</summary>
    public static IReadOnlyList<ImportElementDef> ElementsFor(string importer) => [.. Elements.Where(e => string.Equals(e.Importer, importer, StringComparison.Ordinal))];

    /// <summary>The setting called <paramref name="name"/> of <paramref name="importer"/>, or null.</summary>
    public static ImportSettingDef? Find(string importer, string name) => For(importer).FirstOrDefault(d => d.Name == name);
}
