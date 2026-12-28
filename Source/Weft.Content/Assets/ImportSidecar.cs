using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Content.Xml;
using Weft.Core.Assets;

namespace Weft.Content.Assets;

/// <summary>
/// The UID in a <c>&lt;asset&gt;.wimp</c>: the <c>uid</c> attribute of its <c>&lt;Import&gt;</c> root (<c>&lt;Import uid="uid://4k2m9x7q1w3ze" srgb="false"/&gt;</c>). Anything that rewrites a
/// sidecar (a settings panel) has to keep it: <c>ImportSidecar.SetUid(newText, ImportSidecar.ReadUid(oldText))</c>. The import settings and the import key ignore it
/// (<see cref="Import.ImportSettings.KeyText"/>), so a UID never makes an asset import again.
/// </summary>
public static class ImportSidecar
{
    /// <summary>The name of the root element.</summary>
    public const string RootName = "Import";

    /// <summary>The version of the sidecar this engine writes (the <c>version</c> attribute of the root). A sidecar without one is version 1.</summary>
    public const int CurrentVersion = 2;

    /// <summary>The name of the element that lists a sub-asset.</summary>
    public const string SubAssetName = "SubAsset";

    /// <summary>
    /// The number of <c>&lt;SubAsset&gt;</c> elements above which an import takes out the ones it did not ask for (half of what a sidecar may list): a name that is no longer used keeps its UID in the file for
    /// the time it takes to pass this, so that it is the same if the name comes back, and no longer, so that a model that is exported again and again with new names cannot fill the sidecar until it is refused.
    /// </summary>
    public const int PruneAbove = 2048;

    /// <summary>The suffix that makes the sidecar's name from the asset's.</summary>
    public static readonly string Suffix = AssetFormats.Sidecar.Extension;

    /// <summary>The UID in the sidecar's text, or <see cref="AssetUid.None"/> when there is none, the text is empty, is not an <c>&lt;Import&gt;</c> or the attribute is not a valid UID. It never throws.</summary>
    public static AssetUid ReadUid(string sidecarText) => RootTag.ReadUid(sidecarText, RootName);

    /// <summary>
    /// The sidecar's text with <paramref name="uid"/> as its UID: replaced in place when there is one, added to the root tag otherwise, and nothing else changed (comments, other attributes,
    /// quotes and line endings stay). From the empty text it makes <c>&lt;Import uid="…"/&gt;</c> and a new line.
    /// </summary>
    /// <exception cref="ContentException">The text is not an <c>&lt;Import&gt;</c> document the edit can be made in.</exception>
    public static string SetUid(string sidecarText, AssetUid uid)
    {
        if (uid.IsNone)
        {
            throw new ArgumentException("A sidecar cannot be given no UID.", nameof(uid));
        }

        if (sidecarText.Length == 0)
        {
            return $"<{RootName} uid=\"{uid}\"/>\n";
        }

        if (!RootTag.TryFind(sidecarText, out RootTag.Tag? tag) || tag.Name != RootName)
        {
            throw new ContentException($"The import settings are not an <{RootName}> element: cannot add a uid.");
        }

        return RootTag.SetUid(sidecarText, uid, "the import settings");
    }

    /// <summary>
    /// The sidecar's text with some attributes of its root set or taken out, as <em>text</em>: each is replaced in place (its quotes stay), added after the last attribute, or removed with the white space before
    /// it, and every other character stays as it was: comments, layout, line endings, the <c>uid</c>, the <c>&lt;SubAsset&gt;</c> list and the elements this engine does not use yet. This is how a settings panel
    /// writes what a person chose, so that a file people also edit by hand keeps what they wrote. From the empty text (no sidecar yet) it makes <c>&lt;Import …/&gt;</c> and a new line; the importer adds the UID
    /// when it imports the asset.
    /// </summary>
    /// <param name="sidecarText">The text; empty when the asset has no sidecar.</param>
    /// <param name="edits">The attributes to change: a name and its value, or a name and <c>null</c> to take the attribute out. A value may not hold a character XML escapes (<c>&amp; &lt; &gt; "</c>): settings are words and numbers.</param>
    /// <exception cref="ArgumentException">A name is not a name, or a value has a character that XML escapes.</exception>
    /// <exception cref="ContentException">The text is not an <c>&lt;Import&gt;</c> document the edit can be made in, or the edited text did not read back as it should.</exception>
    public static string SetAttributes(string sidecarText, IReadOnlyList<KeyValuePair<string, string?>> edits)
    {
        ArgumentNullException.ThrowIfNull(sidecarText);
        ArgumentNullException.ThrowIfNull(edits);
        foreach ((string name, string? value) in edits)
        {
            if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                throw new ArgumentException($"'{name}' is not the name of an attribute.", nameof(edits));
            }

            if (value is not null && (value.Length > 256 || value.Any(c => c is '&' or '<' or '>' or '"' or '\'' || char.IsControl(c))))
            {
                throw new ArgumentException($"The value of '{name}' has a character that cannot be written in an attribute as it is.", nameof(edits));
            }
        }

        string text = sidecarText;
        if (text.Length == 0)
        {
            text = $"<{RootName}/>\n";
        }

        if (!RootTag.TryFind(text, out RootTag.Tag? first) || first.Name != RootName)
        {
            throw new ContentException($"The import settings are not an <{RootName}> element: cannot change {string.Join(", ", edits.Select(e => e.Key))}.");
        }

        if (first.DuplicateAttribute() is { } twice)
        {
            throw new ContentException($"The import settings have the attribute '{twice}' twice in <{RootName}>: remove one of them by hand before changing the settings.");
        }

        foreach ((string name, string? value) in edits)
        {
            // The tag is looked at again for each edit: the one before moved the offsets.
            if (!RootTag.TryFind(text, out RootTag.Tag? tag))
            {
                throw new ContentException($"The import settings cannot be read as text to change {name}.");
            }

            text = value is null ? RootTag.Remove(text, tag, name) : RootTag.Set(text, tag, name, value);
        }

        try
        {
            XmlNode root = XmlNode.Parse(text.TrimStart('\uFEFF'), "the import settings");
            foreach ((string name, string? value) in edits)
            {
                if (root.Attribute(name) != value)
                {
                    throw new ContentException($"Changing {name} in the import settings did not work.");
                }
            }
        }
        catch (XmlParseException e)
        {
            throw new ContentException($"Cannot change the import settings: {e.Message}", e);
        }

        return sidecarText.Length == 0 && edits.All(e => e.Value is null) ? "" : text;
    }

    /// <summary>The name of the element that holds a model's collision shape.</summary>
    public const string CollisionName = "Collision";

    /// <summary>The text of the <c>&lt;Collision/&gt;</c> element of the sidecar (as it is written, up to its end), or null when there is none or the text cannot be read as text. It never throws.</summary>
    public static string? ReadCollision(string sidecarText) => ReadElement(sidecarText, CollisionName);

    /// <summary>
    /// The sidecar's text with its <c>&lt;Collision/&gt;</c> element replaced by <paramref name="element"/> (an element as text, <c>&lt;Collision kind="decomposed" maxHulls="32"/&gt;</c>) in place, added as the last element
    /// when there is none, or taken out when <paramref name="element"/> is null; every other character stays as it was, like <see cref="SetAttributes"/>. A second <c>&lt;Collision/&gt;</c> (the schema allows one) is taken out.
    /// From the empty text it makes <c>&lt;Import&gt;</c> with the element in it.
    /// </summary>
    /// <exception cref="ContentException">The text is not an <c>&lt;Import&gt;</c> document the edit can be made in, or the edited text did not read back as it should.</exception>
    /// <exception cref="ArgumentException"><paramref name="element"/> is not one <c>&lt;Collision/&gt;</c> element.</exception>
    public static string SetCollision(string sidecarText, string? element) => SetElement(sidecarText, CollisionName, element, 512, "the collision shape");

    /// <summary>The name of the element that holds a model's ragdoll.</summary>
    public const string RagdollName = "Ragdoll";

    /// <summary>The text of the <c>&lt;Ragdoll&gt;</c> element of the sidecar (as it is written, up to its end), or null when there is none or the text cannot be read as text. It never throws.</summary>
    public static string? ReadRagdoll(string sidecarText) => ReadElement(sidecarText, RagdollName);

    /// <summary>
    /// The sidecar's text with its <c>&lt;Ragdoll&gt;</c> element (with its <c>&lt;Bone/&gt;</c> children, on one line) replaced by <paramref name="element"/> in place, added as the last element when there is none, or taken
    /// out when <paramref name="element"/> is null; every other character stays as it was, like <see cref="SetCollision"/>.
    /// </summary>
    /// <exception cref="ContentException">The text is not an <c>&lt;Import&gt;</c> document the edit can be made in, or the edited text did not read back as it should.</exception>
    /// <exception cref="ArgumentException"><paramref name="element"/> is not one <c>&lt;Ragdoll&gt;</c> element on one line.</exception>
    public static string SetRagdoll(string sidecarText, string? element) => SetElement(sidecarText, RagdollName, element, 16384, "the ragdoll");

    /// <summary>The name of the element that says how a clip of a model is imported.</summary>
    public const string ClipName = "Clip";

    /// <summary>
    /// The sidecar's text with what the clip called <paramref name="clip"/> moves of a character that has root motion: the <c>travel</c>, <c>height</c> and <c>turn</c> of its <c>&lt;Clip/&gt;</c> element, which is added when there is none and
    /// taken out when nothing but its name is left of it. Its other attributes and every other character of the text stay as they were, like <see cref="SetCollision"/>.
    /// </summary>
    /// <exception cref="ContentException">The text is not an <c>&lt;Import&gt;</c> document the edit can be made in, or the edited text did not read back as it should.</exception>
    public static string SetClipRootMotion(string sidecarText, string clip, RootMotionParts parts)
    {
        ArgumentNullException.ThrowIfNull(sidecarText);
        ArgumentException.ThrowIfNullOrEmpty(clip);
        string text = sidecarText.Length == 0 ? $"<{RootName}/>\n" : sidecarText;
        if (!RootChildren.TryScan(text, out RootChildren.Layout? layout) || layout.Tag.Name != RootName)
        {
            throw new ContentException($"The import settings are not an <{RootName}> document that can be edited as text: cannot change the clip '{clip}'.");
        }

        RootChildren.Child? found = layout.Children.FirstOrDefault(c => c.Name == ClipName && XmlNode.Parse(text[c.Start..c.End], "the import settings").Attribute("name") == clip);
        string element = $"<{ClipName} name=\"{EscapeAttribute(clip)}\"";
        bool says = parts != RootMotionParts.All;
        if (found is not null)
        {
            foreach (XmlProperty kept in XmlNode.Parse(text[found.Start..found.End], "the import settings").Attributes.Where(static a => a.Name is not ("name" or "travel" or "height" or "turn")))
            {
                element += $" {kept.Name}=\"{EscapeAttribute(kept.Value)}\"";
                says = true;
            }
        }

        foreach ((string name, RootMotionParts part) in new[] { ("travel", RootMotionParts.Travel), ("height", RootMotionParts.Height), ("turn", RootMotionParts.Turn) })
        {
            element += (parts & part) == 0 ? $" {name}=\"false\"" : "";
        }

        element += "/>";
        if (found is null)
        {
            text = says ? RootChildren.Append(text, layout, element) : text;
        }
        else
        {
            text = says ? string.Concat(text.AsSpan(0, found.Start), element, text.AsSpan(found.End)) : RootChildren.Remove(text, found);
        }

        if (sidecarText.Length == 0 && !says)
        {
            return "";
        }

        RootMotionParts now = ImportSettings.Parse(text.TrimStart('\uFEFF'), "the import settings").Clips.FirstOrDefault(c => c.Name == clip)?.RootMotion ?? RootMotionParts.All;
        return now == parts ? text : throw new ContentException($"Changing the clip '{clip}' in the import settings did not work.");
    }

    /// <summary>The sidecar's text without its <c>&lt;Socket/&gt;</c> elements that have one of <paramref name="names"/>, for sockets that went to the skeleton of the model; every other character stays as it was.</summary>
    /// <exception cref="ContentException">The text is not an <c>&lt;Import&gt;</c> document the edit can be made in.</exception>
    public static string RemoveSockets(string sidecarText, IReadOnlyCollection<string> names)
    {
        ArgumentNullException.ThrowIfNull(sidecarText);
        ArgumentNullException.ThrowIfNull(names);
        if (sidecarText.Length == 0)
        {
            return sidecarText;
        }

        if (!RootChildren.TryScan(sidecarText, out RootChildren.Layout? layout) || layout.Tag.Name != RootName)
        {
            throw new ContentException($"The import settings are not an <{RootName}> document that can be edited as text: cannot take sockets out of them.");
        }

        string text = sidecarText;
        foreach (RootChildren.Child child in layout.Children.Where(c => c.Name == "Socket").Reverse()) // the last first: where the others are does not change
        {
            if (XmlNode.Parse(sidecarText[child.Start..child.End], "the import settings").Attribute("name") is { } name && names.Contains(name))
            {
                text = RootChildren.Remove(text, child);
            }
        }

        return text;
    }

    private static string? ReadElement(string sidecarText, string name)
    {
        ArgumentNullException.ThrowIfNull(sidecarText);
        if (!RootChildren.TryScan(sidecarText, out RootChildren.Layout? layout))
        {
            return null;
        }

        RootChildren.Child? found = layout.Children.FirstOrDefault(c => c.Name == name);
        return found is null ? null : sidecarText[found.Start..found.End];
    }

    private static string SetElement(string sidecarText, string name, string? element, int maxLength, string what)
    {
        ArgumentNullException.ThrowIfNull(sidecarText);
        if (element is not null && (!element.StartsWith($"<{name}", StringComparison.Ordinal) || element.Contains('\n', StringComparison.Ordinal) || element.Length > maxLength))
        {
            throw new ArgumentException($"'{element}' is not a <{name}/> element on one line.", nameof(element));
        }

        string text = sidecarText.Length == 0 ? $"<{RootName}/>\n" : sidecarText;
        if (!RootChildren.TryScan(text, out RootChildren.Layout? layout) || layout.Tag.Name != RootName)
        {
            throw new ContentException($"The import settings are not an <{RootName}> document that can be edited as text: cannot change {name}.");
        }

        List<RootChildren.Child> existing = [.. layout.Children.Where(c => c.Name == name)];
        if (existing.Count == 0)
        {
            if (element is not null)
            {
                text = RootChildren.Append(text, layout, element);
            }
        }
        else
        {
            for (int i = existing.Count - 1; i >= 1; i--)
            {
                text = RootChildren.Remove(text, existing[i]);
            }

            text = element is null ? RootChildren.Remove(text, existing[0]) : string.Concat(text.AsSpan(0, existing[0].Start), element, text.AsSpan(existing[0].End));
        }

        try
        {
            XmlNode root = XmlNode.Parse(text.TrimStart('\uFEFF'), "the import settings");
            XmlNode? now = root.Children.FirstOrDefault(c => c.Name == name);
            if (element is null ? now is not null : now is null)
            {
                throw new ContentException($"Changing {what} in the import settings did not work.");
            }
        }
        catch (XmlParseException e)
        {
            throw new ContentException($"Cannot change the import settings: {e.Message}", e);
        }

        return sidecarText.Length == 0 && element is null ? "" : text;
    }

    /// <summary>
    /// The sidecar's text after an import, as version 2: <c>version</c> and <c>sourceHash</c> set on the root (replaced in place or added after the last attribute) and a <c>&lt;SubAsset&gt;</c> element added for each of
    /// <paramref name="newSubAssets"/> (the ones this import minted; the ones already there stay as they are). Nothing else changes: comments, layout, other attributes, and the elements this engine does not use yet
    /// (<c>Clip</c>, <c>Lod</c>, <c>Collision</c>) stay byte for byte. The UID is <see cref="SetUid"/>'s.
    /// </summary>
    /// <exception cref="ContentException">The text is not an <c>&lt;Import&gt;</c> document the edit can be made in.</exception>
    /// <param name="sidecarText">The text.</param>
    /// <param name="sourceHash">The SHA-256 of the source, in lower-case hexadecimal.</param>
    /// <param name="newSubAssets">The sub-assets to add.</param>
    /// <param name="requested">The names the import asked for, or null to keep every element. When there are more than <see cref="PruneAbove"/> elements (or the text is more than half of <see cref="ImportSettings.MaxLength"/>), the ones with other names are taken out.</param>
    public static string Refresh(string sidecarText, string sourceHash, IReadOnlyList<ImportSubAsset> newSubAssets, IReadOnlySet<string>? requested = null)
    {
        string text = SetRootAttribute(sidecarText, "version", CurrentVersion.ToString(CultureInfo.InvariantCulture));
        text = SetRootAttribute(text, "sourceHash", sourceHash);
        foreach (ImportSubAsset sub in newSubAssets)
        {
            if (!RootChildren.TryScan(text, out RootChildren.Layout? layout))
            {
                throw new ContentException("The import settings cannot be read as text to add a sub-asset to them.");
            }

            text = RootChildren.Append(text, layout, $"<{SubAssetName} name=\"{EscapeAttribute(sub.Name)}\" uid=\"{sub.Uid}\"/>");
        }

        if (requested is not null)
        {
            text = Prune(text, requested);
            if (text.Length > ImportSettings.MaxLength)
            {
                throw new ContentException($"The import settings would be {text.Length} characters long, more than the {ImportSettings.MaxLength} allowed: the asset has too many sub-assets with long names.");
            }
        }

        Check(text, sourceHash, requested is null ? newSubAssets : [.. newSubAssets.Where(n => requested.Contains(n.Name))]);
        return text;
    }

    /// <summary>The text without the <c>&lt;SubAsset&gt;</c> elements that <paramref name="requested"/> does not name, when there are too many; as it is otherwise.</summary>
    private static string Prune(string text, IReadOnlySet<string> requested)
    {
        if (!RootChildren.TryScan(text, out RootChildren.Layout? layout))
        {
            return text;
        }

        List<string> names;
        try
        {
            names = [.. XmlNode.Parse(text.TrimStart('\uFEFF'), "the import settings").Children.Where(c => c.Name == SubAssetName).Select(c => c.Attribute("name") ?? "")];
        }
        catch (XmlParseException)
        {
            return text;
        }

        if (names.Count <= PruneAbove && text.Length <= ImportSettings.MaxLength / 2)
        {
            return text;
        }

        List<RootChildren.Child> elements = [.. layout.Children.Where(c => c.Name == SubAssetName)];
        if (elements.Count != names.Count)
        {
            return text;
        }

        for (int i = elements.Count - 1; i >= 0; i--)
        {
            if (!requested.Contains(names[i]))
            {
                text = RootChildren.Remove(text, elements[i]);
            }
        }

        return text;
    }

    /// <summary>The text with a new UID for every <c>&lt;SubAsset&gt;</c>: a copy of an asset and its sidecar that is given a UID of its own must not share its sub-assets' UIDs with the original.</summary>
    /// <exception cref="ContentException">The text cannot be read as text to edit.</exception>
    public static string RenewSubAssetUids(string sidecarText)
    {
        if (!RootChildren.TryScan(sidecarText, out RootChildren.Layout? layout))
        {
            throw new ContentException("The import settings cannot be read as text to give their sub-assets new UIDs.");
        }

        string text = sidecarText;
        for (int i = layout.Children.Count - 1; i >= 0; i--)
        {
            RootChildren.Child child = layout.Children[i];
            if (child.Name == SubAssetName && child.Find("uid") is { } uid)
            {
                text = RootChildren.SetValue(text, uid, AssetUid.New().ToString());
            }
        }

        return text;
    }

    /// <summary>The text without its <c>&lt;SubAsset&gt;</c> elements (and the white space before each); unchanged when it has none or cannot be read as text.</summary>
    internal static string RemoveSubAssets(string sidecarText)
    {
        if (!RootChildren.TryScan(sidecarText, out RootChildren.Layout? layout))
        {
            return sidecarText;
        }

        string text = sidecarText;
        for (int i = layout.Children.Count - 1; i >= 0; i--)
        {
            if (layout.Children[i].Name == SubAssetName)
            {
                text = RootChildren.Remove(text, layout.Children[i]);
            }
        }

        return text;
    }

    private static string SetRootAttribute(string text, string name, string value)
    {
        if (!RootTag.TryFind(text, out RootTag.Tag? tag) || tag.Name != RootName)
        {
            throw new ContentException($"The import settings are not an <{RootName}> element: cannot add {name}.");
        }

        return RootTag.Set(text, tag, name, value);
    }

    private static string EscapeAttribute(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>Reads the edited text back: a surprise in the text is an error, not a damaged file.</summary>
    private static void Check(string text, string sourceHash, IReadOnlyList<ImportSubAsset> added)
    {
        try
        {
            XmlNode root = XmlNode.Parse(text.TrimStart('\uFEFF'), "the import settings");
            int found = 0;
            foreach (XmlNode child in root.Children)
            {
                foreach (ImportSubAsset sub in added)
                {
                    if (child.Name == SubAssetName && child.Attribute("name") == sub.Name && child.Attribute("uid") == sub.Uid.ToString())
                    {
                        found++;
                    }
                }
            }

            if (root.Attribute("version") != CurrentVersion.ToString(CultureInfo.InvariantCulture) || root.Attribute("sourceHash") != sourceHash || found != added.Count)
            {
                throw new ContentException("Updating the import settings did not work.");
            }
        }
        catch (XmlParseException e)
        {
            throw new ContentException($"Cannot update the import settings: {e.Message}", e);
        }
    }
}
