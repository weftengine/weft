using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Physics;

namespace Weft.Editor.Assets;

/// <summary>
/// The ragdolls the models of the open project were imported with, read from their <c>.wmdl</c> files (the <c>RAGD</c> block) and kept until the files change (<see cref="EditorProject.AssetsVersion"/>), for what the
/// editor shows of them: the line in the inspector of a model, the drawing of the parts in the viewport, the summary in the import settings. It is read-only and never writes a file. Called from the editor's main thread.
/// </summary>
public sealed class ModelRagdollCache(EditorProject project)
{
    private sealed record Entry(int Version, ModelRagdoll Ragdoll, string? Problem);

    private readonly Dictionary<string, Entry> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, (int Version, RagdollTemplate? Template)> _templates = [];

    /// <summary>The number of parts of the ragdoll baked into the model at <paramref name="path"/>: 0 when it has none or cannot be read.</summary>
    public int PartCountOf(string path) => Lookup(path).Ragdoll.Parts.Count;

    /// <summary>Why the ragdoll of the model at <paramref name="path"/> could not be read, or null.</summary>
    public string? ProblemOf(string path) => Lookup(path).Problem;

    /// <summary>The ragdoll baked into the model at <paramref name="path"/>: <see cref="ModelRagdoll.None"/> when it has none or cannot be read.</summary>
    public ModelRagdoll Of(string path) => Lookup(path).Ragdoll;

    /// <summary>
    /// The ragdoll of the model with the handle <paramref name="model"/> as the physics world makes it from the model's first skin; null when it has none, cannot be read, or the handle names no file or no skin.
    /// </summary>
    public RagdollTemplate? TemplateOf(uint model)
    {
        if (model == 0)
        {
            return null;
        }

        if (_templates.TryGetValue(model, out (int Version, RagdollTemplate? Template) known) && known.Version == project.AssetsVersion)
        {
            return known.Template;
        }

        RagdollTemplate? template = null;
        if (project.Session.Models.PathOf(model) is { } path && project.Session.Models.AnimationDataOf(model) is { Skins.Count: > 0 } animation && Lookup(path).Ragdoll is { IsEmpty: false } ragdoll)
        {
            try
            {
                template = Weft.Host.ModelPhysics.CreateRagdoll(ragdoll, animation.Skins[0]);
            }
            catch (ArgumentException)
            {
                // the ragdoll names a joint the skin does not have: there is nothing to draw
            }
        }

        _templates[model] = (project.AssetsVersion, template);
        return template;
    }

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
            made = new Entry(project.AssetsVersion, new ContentLoader(files).LoadModelRagdoll(path), null);
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or VfsException)
        {
            made = new Entry(project.AssetsVersion, ModelRagdoll.None, e.Message);
        }

        _byPath[path] = made;
        return made;
    }
}
