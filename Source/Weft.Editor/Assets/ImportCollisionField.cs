using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Import;
using Weft.Content.Models;

namespace Weft.Editor.Assets;

/// <summary>
/// The collision shape of a model as the import settings form edits it: the <c>&lt;Collision/&gt;</c> element of its <c>.wimp</c> (<see cref="ImportCollision"/>), which is an element and not an attribute of the root, so
/// it is not an <see cref="ImportField"/>. What the person has typed and what the file had are kept apart (<see cref="Changed"/>), the numbers are checked against the schema's ranges, and
/// <see cref="ElementText"/> is what the file should hold.
/// </summary>
public sealed class ImportCollisionField
{
    /// <summary>The words <see cref="Kind"/> takes, in the order the form lists them.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["none", "box", "convex_hull", "decomposed", "mesh"];

    /// <summary>The range of <see cref="MaxHulls"/>.</summary>
    public static readonly (int Min, int Max) HullsRange = (1, 1024);

    /// <summary>The range of <see cref="Resolution"/>.</summary>
    public static readonly (int Min, int Max) ResolutionRange = (10000, 64000000);

    /// <summary>The range of <see cref="MaxVerticesPerHull"/>.</summary>
    public static readonly (int Min, int Max) VerticesRange = (4, 1024);

    private readonly string _originalKind;
    private readonly int _originalHulls;
    private readonly int _originalResolution;
    private readonly int _originalVertices;

    internal ImportCollisionField(ImportCollision? settings, bool presentInFile)
    {
        Kind = _originalKind = settings is null ? "none" : ModelCollisionSummary.KindNameOf(settings.Kind);
        MaxHulls = _originalHulls = settings?.MaxHulls ?? ImportCollision.DefaultMaxHulls;
        Resolution = _originalResolution = settings?.Resolution ?? ImportCollision.DefaultResolution;
        MaxVerticesPerHull = _originalVertices = settings?.MaxVerticesPerHull ?? ImportCollision.DefaultMaxVerticesPerHull;
        WasInFile = presentInFile;
    }

    /// <summary>The shape: <c>none</c>, <c>box</c>, <c>convex_hull</c>, <c>decomposed</c> or <c>mesh</c>.</summary>
    public string Kind { get; internal set; }

    /// <summary>Decomposed: the most hulls to make.</summary>
    public int MaxHulls { get; internal set; }

    /// <summary>Decomposed: the voxel resolution the model is rasterized at.</summary>
    public int Resolution { get; internal set; }

    /// <summary>Convex hull and decomposed: the most points of a hull.</summary>
    public int MaxVerticesPerHull { get; internal set; }

    /// <summary>The file has a <c>&lt;Collision/&gt;</c> element.</summary>
    public bool WasInFile { get; internal set; }

    /// <summary>What is wrong with the values, or null.</summary>
    public string? Problem { get; internal set; }

    /// <summary>The shape makes hulls (the number of hulls applies).</summary>
    public bool UsesHulls => Kind == "decomposed";

    /// <summary>The shape is made of hulls (the points of a hull apply).</summary>
    public bool UsesVertices => Kind is "decomposed" or "convex_hull";

    /// <summary>The shape is voxelised (the resolution applies).</summary>
    public bool UsesResolution => Kind == "decomposed";

    /// <summary>What the file would hold now differs from what it held (only the numbers the shape uses count).</summary>
    public bool Changed => !string.Equals(ElementText(), ElementTextOf(_originalKind, _originalHulls, _originalResolution, _originalVertices), StringComparison.Ordinal);

    /// <summary>The shape is none (and so has no element in the file).</summary>
    public bool IsDefault => Kind == "none";

    /// <summary>Checks the values; sets <see cref="Problem"/>.</summary>
    internal void Validate()
    {
        Problem = null;
        if (!Kinds.Contains(Kind, StringComparer.Ordinal))
        {
            Problem = $"collision is '{Kind}': it has to be one of {string.Join(", ", Kinds)}.";
        }
        else if (UsesHulls && (MaxHulls < HullsRange.Min || MaxHulls > HullsRange.Max))
        {
            Problem = $"maxHulls is {MaxHulls.ToString(CultureInfo.InvariantCulture)}: it has to be a whole number from {HullsRange.Min} to {HullsRange.Max}.";
        }
        else if (UsesResolution && (Resolution < ResolutionRange.Min || Resolution > ResolutionRange.Max))
        {
            Problem = $"resolution is {Resolution.ToString(CultureInfo.InvariantCulture)}: it has to be a whole number from {ResolutionRange.Min} to {ResolutionRange.Max}.";
        }
        else if (UsesVertices && (MaxVerticesPerHull < VerticesRange.Min || MaxVerticesPerHull > VerticesRange.Max))
        {
            Problem = $"maxVerticesPerHull is {MaxVerticesPerHull.ToString(CultureInfo.InvariantCulture)}: it has to be a whole number from {VerticesRange.Min} to {VerticesRange.Max}.";
        }
    }

    /// <summary>The element the file should hold (<c>&lt;Collision kind="decomposed" maxHulls="32"/&gt;</c>), with only the numbers the shape uses and only those that are not the default; null for none (no element).</summary>
    public string? ElementText() => ElementTextOf(Kind, MaxHulls, Resolution, MaxVerticesPerHull);

    private static string? ElementTextOf(string kind, int hulls, int resolution, int vertices)
    {
        if (kind == "none")
        {
            return null;
        }

        string text = $"<Collision kind=\"{kind}\"";
        if (kind == "decomposed" && hulls != ImportCollision.DefaultMaxHulls)
        {
            text += $" maxHulls=\"{hulls.ToString(CultureInfo.InvariantCulture)}\"";
        }

        if (kind == "decomposed" && resolution != ImportCollision.DefaultResolution)
        {
            text += $" resolution=\"{resolution.ToString(CultureInfo.InvariantCulture)}\"";
        }

        if (kind is "decomposed" or "convex_hull" && vertices != ImportCollision.DefaultMaxVerticesPerHull)
        {
            text += $" maxVerticesPerHull=\"{vertices.ToString(CultureInfo.InvariantCulture)}\"";
        }

        return text + "/>";
    }

    /// <summary>Puts the shape back to none (the element is taken out of the file when the settings are applied) and the numbers to their defaults.</summary>
    internal void Reset()
    {
        Kind = "none";
        MaxHulls = ImportCollision.DefaultMaxHulls;
        Resolution = ImportCollision.DefaultResolution;
        MaxVerticesPerHull = ImportCollision.DefaultMaxVerticesPerHull;
    }
}
