using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Fonts;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.UI;

internal sealed class UiFontRegistry(UiSystem ui, VirtualFileSystem files, ContentLoader content)
{
    private readonly Dictionary<(string Family, bool Bold, bool Italic), (string Path, bool Fallback)> _faces = [];
    private readonly HashSet<(string Path, bool Bold, bool Italic)> _fallbackFiles = [];

    public string LoadFontFamily(string reference)
    {
        if (!AssetRef.TryParse(reference, out AssetRef parsed) || parsed.IsEmpty)
        {
            throw new ValueException($"'{reference}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        string path = content.Assets.Resolve(parsed) ?? throw new ValueException($"the font family {reference} does not exist");
        return LoadFontFamilyAt(path).Name;
    }

    public FontFamilyPlan LoadFontFamilyAt(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Content.Assets.AssetFormats.FontFamily.Matches(path))
        {
            throw new ValueException($"{path} is not a font family: its name ends in {Content.Assets.AssetFormats.FontFamily.Extension}");
        }

        ui.EnsureCallerCanRead(path);
        FontFamilyPlan plan;
        var fonts = new List<byte[]>();
        try
        {
            plan = FontFamilies.Resolve(content.Assets, path);
            foreach (PlannedFace face in plan.Faces)
            {
                ui.EnsureCallerCanRead(face.Path);
                fonts.Add(files.ReadAllBytes(face.Path));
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

    public void RecordDefault(bool bold, bool italic, string name) => _faces[("inter", bold, italic)] = ($"the default font {name}", false);

    public void Clear()
    {
        _faces.Clear();
        _fallbackFiles.Clear();
    }

    private void LoadPlannedFace(PlannedFace face, byte[] data)
    {
        bool bold = face.Weight == FontWeight.Bold;
        bool italic = face.Style == FontStyle.Italic;
        string family = face.Family;
        if (face.IsFallback && _fallbackFiles.Contains((face.Path, bold, italic)))
        {
            return;
        }

        var key = (family.ToLowerInvariant(), bold, italic);
        if (_faces.TryGetValue(key, out var existing))
        {
            if (existing.Path == face.Path && existing.Fallback == face.IsFallback)
            {
                return;
            }

            if (existing.Path != face.Path || !face.IsFallback)
            {
                Log.Warn("UI", $"the family '{family}' has a {(bold ? "bold" : "regular")} {(italic ? "italic" : "upright")} face already ({existing.Path}); {face.Path} is not loaded, because a face cannot be replaced while the game runs");
                return;
            }

            family += " fallback";
            key = (family.ToLowerInvariant(), bold, italic);
            if (_faces.ContainsKey(key))
            {
                return;
            }
        }

        if (!ui.LoadFont(data, family, bold, italic, face.IsFallback))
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
