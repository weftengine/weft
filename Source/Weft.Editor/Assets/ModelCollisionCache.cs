using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Models;

namespace Weft.Editor.Assets;

/// <summary>What a model's baked collision shape is, in words and numbers: what the inspector and the import settings show.</summary>
/// <param name="Kind">Which shape the model was imported with.</param>
/// <param name="HullCount">Convex hulls (one for a convex hull, several for a decomposed shape); 0 for the others.</param>
/// <param name="PointCount">The points of all the hulls (<see cref="HullCount"/> of them), or the vertices of a mesh.</param>
/// <param name="TriangleCount">The triangles of a mesh shape.</param>
/// <param name="Problem">Why the shape could not be read (the model was not imported, the file is damaged), or null. The kind is then <see cref="CollisionKind.None"/>.</param>
public sealed record ModelCollisionSummary(CollisionKind Kind, int HullCount, int PointCount, int TriangleCount, string? Problem)
{
    /// <summary>The kind as the import settings spell it (<c>convex_hull</c>), which is also what the form lists.</summary>
    public string KindName => KindNameOf(Kind);

    /// <summary>The shape in a few words: <c>12 hulls, 1,204 points</c>, <c>a box</c>, <c>no collision shape</c>.</summary>
    public string Describe()
    {
        static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
        static string Counted(int value, string one, string many) => $"{Number(value)} {(value == 1 ? one : many)}";
        return Problem is not null
            ? Problem
            : Kind switch
            {
                CollisionKind.Box => "a box",
                CollisionKind.ConvexHull or CollisionKind.Decomposed => $"{Counted(HullCount, "hull", "hulls")}, {Counted(PointCount, "point", "points")}",
                CollisionKind.Mesh => $"a triangle mesh, {Counted(TriangleCount, "triangle", "triangles")}",
                _ => "no collision shape",
            };
    }

    /// <summary>The word the sidecar uses for <paramref name="kind"/>: <c>none</c>, <c>box</c>, <c>convex_hull</c>, <c>decomposed</c>, <c>mesh</c>.</summary>
    public static string KindNameOf(CollisionKind kind) => kind switch
    {
        CollisionKind.Box => "box",
        CollisionKind.ConvexHull => "convex_hull",
        CollisionKind.Decomposed => "decomposed",
        CollisionKind.Mesh => "mesh",
        _ => "none",
    };
}

/// <summary>
/// The collision shapes the models of the open project were imported with, read from their <c>.wmdl</c> files (the <c>COLL</c> block) and kept until the files change (<see cref="EditorProject.AssetsVersion"/>), for what
/// the editor shows of them: the line in the inspector of a <c>Collider</c>, the drawing of its hulls in the viewport, the summary in the import settings. It is read-only and never writes a file. Called from the editor's
/// main thread.
/// </summary>
public sealed class ModelCollisionCache(EditorProject project)
{
    private sealed record Entry(int Version, ModelCollision? Collision, ModelCollisionSummary Summary);

    private readonly Dictionary<string, Entry> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, (int Version, string? Path)> _paths = [];

    /// <summary>The path of the model with the handle <paramref name="model"/>, or null for one that has no file (a model made in code) or is not loaded.</summary>
    public string? PathOf(uint model)
    {
        if (model == 0)
        {
            return null;
        }

        if (_paths.TryGetValue(model, out (int Version, string? Path) known) && known.Version == project.AssetsVersion && known.Path is not null)
        {
            return known.Path;
        }

        string? path = project.Session.Models.PathOf(model);
        _paths[model] = (project.AssetsVersion, path);
        return path;
    }

    /// <summary>The collision shape baked into the model at <paramref name="path"/>, or null when it has none or cannot be read (<see cref="SummaryOf(string)"/> says which).</summary>
    public ModelCollision? Of(string path) => Lookup(path).Collision;

    /// <summary>The collision shape baked into the model with the handle <paramref name="model"/>; null when it has none, cannot be read, or the handle names no file.</summary>
    public ModelCollision? Of(uint model) => PathOf(model) is { } path ? Lookup(path).Collision : null;

    /// <summary>What the model at <paramref name="path"/> was imported with.</summary>
    public ModelCollisionSummary SummaryOf(string path) => Lookup(path).Summary;

    /// <summary>What the model with the handle <paramref name="model"/> was imported with; <see cref="CollisionKind.None"/> with a problem for a handle with no file.</summary>
    public ModelCollisionSummary SummaryOf(uint model) =>
        PathOf(model) is { } path ? Lookup(path).Summary : new ModelCollisionSummary(CollisionKind.None, 0, 0, 0, "The model has no file, so it has no collision shape.");

    private Entry Lookup(string path)
    {
        if (_byPath.TryGetValue(path, out Entry? cached) && cached.Version == project.AssetsVersion)
        {
            return cached;
        }

        Entry made;
        try
        {
            VirtualFileSystem files = project.Session.Files ?? throw new ContentException("The session has no file system.");
            ModelCollision collision = new ContentLoader(files).LoadModelCollision(path);
            int hulls = collision.Hulls.Count;
            int points = 0;
            foreach (System.Numerics.Vector3[] hull in collision.Hulls)
            {
                points += hull.Length;
            }

            if (collision.Kind == CollisionKind.Mesh)
            {
                points = collision.MeshVertices.Length;
            }

            made = new Entry(project.AssetsVersion, collision, new ModelCollisionSummary(collision.Kind, hulls, points, collision.MeshIndices.Length / 3, null));
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or VfsException)
        {
            made = new Entry(project.AssetsVersion, null, new ModelCollisionSummary(CollisionKind.None, 0, 0, 0, e.Message));
        }

        _byPath[path] = made;
        return made;
    }
}
