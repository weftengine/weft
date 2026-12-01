using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Core.Assets;

namespace Weft.Content.Fonts;

/// <summary>One font file to register with the UI.</summary>
/// <param name="Family">The family name to register it under. For a face of the family that was asked for it is its name; a fallback family's faces keep their family's name, and a fallback font file gets a name made from the family's (<c>Name fallback 1</c>).</param>
/// <param name="Weight">The weight of the face.</param>
/// <param name="Style">The style of the face.</param>
/// <param name="Path">The path of the font file, resolved (the reference may have been a <c>uid://</c> or out of date).</param>
/// <param name="IsFallback">True for a face that is tried for a character the family does not have, false for a face of the family.</param>
public sealed record PlannedFace(string Family, FontWeight Weight, FontStyle Style, string Path, bool IsFallback);

/// <summary>What registering a family means: its name, and the font files to load, the family's own faces first and then the fallback faces in the order they are tried.</summary>
/// <param name="Name">The family name.</param>
/// <param name="Faces">The font files, the family's faces first.</param>
public sealed record FontFamilyPlan(string Name, IReadOnlyList<PlannedFace> Faces);

/// <summary>
/// Turns a font family document into what a UI loads: it follows the fallbacks (other <c>.wfnt</c> families, to <see cref="MaxDepth"/> levels, each family once whatever the number of ways to reach it), finds every
/// font file, and refuses what cannot work: a reference that leads to no file, a cycle (a family that is its own fallback, directly or through others), a chain that is too deep, a plan of more than
/// <see cref="MaxFaces"/> files.
/// </summary>
public static class FontFamilies
{
    /// <summary>The most levels of families a chain may have below the one that is asked for (a fallback of a fallback of a fallback...).</summary>
    public const int MaxDepth = 4;

    /// <summary>The most font files in a plan.</summary>
    public const int MaxFaces = 64;

    /// <summary>Reads the family at <paramref name="path"/> and everything it needs.</summary>
    /// <param name="assets">Finds the files by path or UID, and reads them.</param>
    /// <param name="path">The path of the <c>.wfnt</c> file.</param>
    /// <exception cref="ContentException">The family or one it refers to is not a valid document, a file is missing or is not the kind it should be, there is a cycle, the chain is too deep or the plan is too big.</exception>
    /// <exception cref="System.IO.FileNotFoundException">The family itself does not exist.</exception>
    public static FontFamilyPlan Resolve(AssetDatabase assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(path);
        FontFamilyAsset root = FontFamilyAsset.Load(assets.Files, path);
        var faces = new List<PlannedFace>();
        foreach (FontFace face in root.Faces)
        {
            faces.Add(new PlannedFace(root.Name, face.Weight, face.Style, FindFile(assets, face.File, path, "the face's font"), IsFallback: false));
        }

        var fallbacks = new List<PlannedFace>();
        var seen = new HashSet<(string, FontWeight, FontStyle)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var chain = new List<(string Path, AssetUid Uid, string Name)> { (path, root.Uid, root.Name) };
        Visit(assets, root, path, root.Name, chain, fallbacks, seen, visited);
        faces.AddRange(fallbacks);
        if (faces.Count > MaxFaces)
        {
            throw new ContentException($"{path}: the family and its fallbacks have {faces.Count} font files, more than the {MaxFaces} allowed.");
        }

        return new FontFamilyPlan(root.Name, faces);
    }

    private static void Visit(AssetDatabase assets, FontFamilyAsset family, string owner, string rootName, List<(string Path, AssetUid Uid, string Name)> chain, List<PlannedFace> fallbacks, HashSet<(string, FontWeight, FontStyle)> seen, HashSet<string> visited)
    {
        foreach (AssetRef reference in family.Fallbacks)
        {
            string path = FindFile(assets, reference, owner, "a fallback");
            if (FontFamilyAsset.IsFontFile(new AssetRef(path, default)))
            {
                if (seen.Add((path, FontWeight.Regular, FontStyle.Normal)))
                {
                    string prefix = rootName + " fallback ";
                    fallbacks.Add(new PlannedFace(prefix + (fallbacks.Count(f => f.Family.StartsWith(prefix, StringComparison.Ordinal)) + 1), FontWeight.Regular, FontStyle.Normal, path, IsFallback: true));
                }

                continue;
            }

            if (!AssetFormats.FontFamily.Matches(path))
            {
                throw new ContentException($"{owner}: the fallback {reference} is {path}, which is not a font family or a font file.");
            }

            FontFamilyAsset child = FontFamilyAsset.Load(assets.Files, path);
            int cycleAt = chain.FindIndex(c => c.Path == path || (!child.Uid.IsNone && c.Uid == child.Uid));
            if (cycleAt >= 0)
            {
                string names = string.Join(" -> ", chain.GetRange(cycleAt, chain.Count - cycleAt).ConvertAll(c => c.Name)) + " -> " + child.Name;
                throw new ContentException($"{owner}: the fallbacks go round in a circle ({names}).");
            }

            if (chain.Count > MaxDepth)
            {
                throw new ContentException($"{owner}: the fallbacks are more than {MaxDepth} families deep ({string.Join(" -> ", chain.ConvertAll(c => c.Name))} -> {child.Name}).");
            }

            if (!visited.Add(path))
            {
                continue; // reached another way already: its faces are in the list, in the place that came first
            }

            foreach (FontFace face in child.Faces)
            {
                string file = FindFile(assets, face.File, path, "the face's font");
                if (seen.Add((file, face.Weight, face.Style)))
                {
                    fallbacks.Add(new PlannedFace(child.Name, face.Weight, face.Style, file, IsFallback: true));
                }
            }

            chain.Add((path, child.Uid, child.Name));
            Visit(assets, child, path, rootName, chain, fallbacks, seen, visited);
            chain.RemoveAt(chain.Count - 1);
        }
    }

    private static string FindFile(AssetDatabase assets, AssetRef reference, string owner, string what)
    {
        string path = assets.Resolve(reference) ?? throw new ContentException($"{owner}: {what} {reference} does not exist.");
        return assets.Files.FileExists(path) ? path : throw new ContentException($"{owner}: {what} {reference} does not exist.");
    }
}
