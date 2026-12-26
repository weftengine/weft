using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Content.Fonts;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.UI;

public sealed unsafe partial class UiSystem
{
    // The faces this system registered, by family (lower case, as RmlUi matches it), weight and style: a face cannot be taken back or replaced, so a family that is loaded again adds only what it did not have.
    private readonly Dictionary<(string Family, bool Bold, bool Italic), (string Path, bool Fallback)> _faces = [];
    private readonly HashSet<(string Path, bool Bold, bool Italic)> _fallbackFiles = [];

    /// <summary>
    /// Loads a font family (<c>.wfnt</c>) so that documents can say <c>font-family: Name</c>: each face is loaded as <see cref="LoadFont(string, string, bool, bool, bool)"/> loads one (a regular, bold or italic face of
    /// the family), then the family's fallbacks (other families and font files, in the order the document lists them), which RmlUi tries, in the order they were loaded, for a character that the font in use does not have.
    /// RmlUi has one list of fallback fonts for the whole UI, not one for each family: a fallback of this family is also tried for text in any other. A face cannot be taken back, so calling this again (after the file
    /// changed, say) adds the faces that are new and leaves the ones that are loaded as they are. Returns the family's name. Raises an error when the file does not exist, is not a <c>.wfnt</c>, breaks a rule of the
    /// format or refers to a font file that does not exist, when the fallbacks go round in a circle or are too deep, or when a font is not one RmlUi can load (the faces loaded before it stay loaded); wrap the call in <c>pcall</c> to handle it.
    /// </summary>
    /// <param name="reference">A path, a <c>uid://</c> or a reference (<c>path|uid://…</c>) to a <c>.wfnt</c> file.</param>
    [Method]
    public string LoadFontFamily(string reference)
    {
        if (!AssetRef.TryParse(reference, out AssetRef parsed) || parsed.IsEmpty)
        {
            throw new ValueException($"'{reference}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        string path = _content.Assets.Resolve(parsed) ?? throw new ValueException($"the font family {reference} does not exist");
        return LoadFontFamilyAt(path).Name;
    }

    /// <summary>Loads the font family at <paramref name="path"/> as <see cref="LoadFontFamily"/> does and returns what was asked of the UI.</summary>
    /// <exception cref="ValueException">The file is not a font family, a rule is broken, or a font cannot be loaded.</exception>
    public FontFamilyPlan LoadFontFamilyAt(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Weft.Content.Assets.AssetFormats.FontFamily.Matches(path))
        {
            throw new ValueException($"{path} is not a font family: its name ends in {Weft.Content.Assets.AssetFormats.FontFamily.Extension}");
        }

        EnsureCallerCanRead(path);
        FontFamilyPlan plan;
        var fonts = new List<byte[]>();
        try
        {
            plan = FontFamilies.Resolve(_content.Assets, path);
            foreach (PlannedFace face in plan.Faces)
            {
                EnsureCallerCanRead(face.Path);
                fonts.Add(_files.ReadAllBytes(face.Path));
            }
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            throw new ValueException(e.Message);
        }

        for (int i = 0; i < plan.Faces.Count; i++)
        {
            LoadPlannedFace(plan.Faces[i], fonts[i]);
        }

        return plan;
    }

    private void LoadPlannedFace(PlannedFace face, byte[] data)
    {
        bool bold = face.Weight == FontWeight.Bold;
        bool italic = face.Style == FontStyle.Italic;
        string family = face.Family;
        if (face.IsFallback && _fallbackFiles.Contains((face.Path, bold, italic)))
        {
            return; // another family brought this file as a fallback already
        }

        var key = (family.ToLowerInvariant(), bold, italic);
        if (_faces.TryGetValue(key, out var existing))
        {
            if (existing.Path == face.Path && existing.Fallback == face.IsFallback)
            {
                return; // loaded already
            }

            if (existing.Path != face.Path || !face.IsFallback)
            {
                Log.Warn("UI", $"the family '{family}' has a {(bold ? "bold" : "regular")} {(italic ? "italic" : "upright")} face already ({existing.Path}); {face.Path} is not loaded, because a face cannot be replaced while the game runs");
                return;
            }

            // The same file is a face of that family and is also wanted as a fallback: RmlUi keeps one face per family, weight and style, so the fallback copy goes under another family name.
            family += " fallback";
            key = (family.ToLowerInvariant(), bold, italic);
            if (_faces.ContainsKey(key))
            {
                return;
            }
        }

        if (!LoadFont(data, family, bold, italic, face.IsFallback))
        {
            throw new ValueException($"{face.Path} cannot be loaded as a font of '{family}': it is not a font RmlUi reads, or the family has this weight and style already");
        }

        _faces[key] = (face.Path, face.IsFallback);
        if (face.IsFallback)
        {
            _fallbackFiles.Add((face.Path, bold, italic));
        }
    }
}
