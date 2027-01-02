using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Fonts;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

internal sealed unsafe class UiFontRegistry(UiSystem ui, VirtualFileSystem files, ContentLoader content)
{
    private static readonly string[] s_defaultFonts = ["Inter-Regular", "Inter-Bold", "Inter-Italic"];
    private static string? s_baseStyle;

    private readonly Dictionary<(string Family, bool Bold, bool Italic), (string Path, bool Fallback)> _faces = [];
    private readonly HashSet<(string Path, bool Bold, bool Italic)> _fallbackFiles = [];

    public static byte[] DefaultFontData() => ReadResource($"Weft.UI.Fonts.{s_defaultFonts[0]}.ttf") ?? throw new InvalidDataException("The default font is missing from the assembly.");
    public static byte[] DefaultBoldFontData() => ReadResource($"Weft.UI.Fonts.{s_defaultFonts[1]}.ttf") ?? throw new InvalidDataException("The default bold font is missing from the assembly.");
    public static string BaseStyle => s_baseStyle ??= ReadResource("Weft.UI.ui_base.css") is { } bytes ? Encoding.UTF8.GetString(bytes) : "";

    private static byte[]? ReadResource(string name)
    {
        using Stream? stream = typeof(UiSystem).Assembly.GetManifestResourceStream(name);
        if (stream is null) return null;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public bool LoadFont(string path, string family, bool bold, bool italic, bool fallback)
    {
        if (!ui.CanCallerRead(path)) return false;
        byte[] data;
        try { data = files.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or FileNotFoundException)
        {
            Log.Warn("UI", $"font {path} cannot be read: {e.Message}");
            return false;
        }
        return LoadFont(data, family, bold, italic, fallback);
    }

    public bool LoadFont(ReadOnlySpan<byte> data, string family, bool bold, bool italic, bool fallback)
    {
        _ = ui;
        fixed (byte* d = data)
        fixed (byte* f = Utf8.ToZeroTerminated(family))
            return Rml.LoadFont(d, (nuint)data.Length, f, italic, bold, fallback);
    }

    public void LoadDefaults()
    {
        foreach (string name in s_defaultFonts)
        {
            byte[]? data = ReadResource($"Weft.UI.Fonts.{name}.ttf");
            if (data is null) { Log.Warn("UI", $"the default font {name} is missing from the assembly"); continue; }
            bool bold = name.EndsWith("Bold", StringComparison.Ordinal);
            bool italic = name.EndsWith("Italic", StringComparison.Ordinal);
            if (!LoadFont(data, "Inter", bold, italic, false))
                Log.Warn("UI", $"the default font {name} did not load");
            else
                RecordDefault(bold, italic, name);
        }
    }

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
