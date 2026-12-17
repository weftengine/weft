using System;
using System.IO;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.PhysicsMaterials;
using Weft.Core.Assets;
using Weft.Editor.Assets;

namespace Weft.Editor.Inspector;

/// <summary>
/// Pure editor state for inspecting and editing a <c>.wphy</c> physics material document: loads the document, resolves its parent chain, tracks overrides, and validates edits before saving. No ImGui dependency.
/// </summary>
public sealed class PhysicsMaterialInspectorModel
{
    private readonly VirtualFileSystem _files;
    private readonly AssetDatabase? _assets;

    /// <summary>Creates a model for the <c>.wphy</c> file at <paramref name="path"/>.</summary>
    public PhysicsMaterialInspectorModel(EditorProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(path);
        _files = project.Session.World.Files ?? throw new InvalidOperationException("The project has no virtual file system.");
        _assets = project.Session.World.Assets;
        Path = VfsPath.Normalize(path);
        ReadOnly = !Path.StartsWith("res://", StringComparison.OrdinalIgnoreCase);
        Reload();
    }

    /// <summary>Normalized virtual path of the physics material.</summary>
    public string Path { get; }

    /// <summary>True when the file is in a read-only source (e.g. a mod or package).</summary>
    public bool ReadOnly { get; }

    /// <summary>Error message if the file could not be loaded or resolved; null when valid.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Error message if the last edit was rejected (e.g. parent cycle or invalid value); null when clean.</summary>
    public string? SaveProblem { get; private set; }

    /// <summary>The loaded physics material document, or null when <see cref="LoadProblem"/> is set.</summary>
    public PhysicsMaterialAsset? Document { get; private set; }

    /// <summary>The resolved physics material (with parent chain merged), or null when <see cref="LoadProblem"/> is set.</summary>
    public ResolvedPhysicsMaterial? Resolved { get; private set; }

    /// <summary>The document's UID.</summary>
    public AssetUid Uid => Document?.Uid ?? AssetUid.None;

    /// <summary>True when this material inherits from a parent <c>.wphy</c>.</summary>
    public bool HasParent => Document is { Parent.IsEmpty: false };

    /// <summary>The parent physics material reference (empty if standalone).</summary>
    public AssetRef Parent => Document?.Parent ?? default;

    /// <summary>Effective friction (0 to <see cref="PhysicsMaterialAsset.MaxFriction"/>).</summary>
    public float Friction => Resolved?.Friction ?? PhysicsMaterialAsset.DefaultFriction;

    /// <summary>True when this document explicitly sets <c>friction</c>.</summary>
    public bool IsFrictionOverridden => Document?.Friction is not null;

    /// <summary>Effective restitution (0 to 1).</summary>
    public float Restitution => Resolved?.Restitution ?? PhysicsMaterialAsset.DefaultRestitution;

    /// <summary>True when this document explicitly sets <c>restitution</c>.</summary>
    public bool IsRestitutionOverridden => Document?.Restitution is not null;

    /// <summary>Effective density in kg/m³.</summary>
    public float Density => Resolved?.Density ?? PhysicsMaterialAsset.DefaultDensity;

    /// <summary>True when this document explicitly sets <c>density</c>.</summary>
    public bool IsDensityOverridden => Document?.Density is not null;

    /// <summary>Effective surface name (empty when none).</summary>
    public string Surface => Resolved?.Surface ?? "";

    /// <summary>True when this document explicitly sets <c>surface</c>.</summary>
    public bool IsSurfaceOverridden => Document?.Surface is not null;

    /// <summary>Re-reads the <c>.wphy</c> file from disk and re-resolves its parent chain.</summary>
    public void Reload()
    {
        LoadProblem = null;
        SaveProblem = null;
        try
        {
            if (_assets is null)
            {
                throw new ContentException("The project has no asset database.");
            }

            PhysicsMaterialAsset doc = PhysicsMaterialAsset.Load(_files, Path);
            ResolvedPhysicsMaterial resolved = doc.Resolve(_assets, Path);
            Document = doc;
            Resolved = resolved;
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            Document = null;
            Resolved = null;
            LoadProblem = e.Message;
        }
    }

    /// <summary>Sets the parent physics material reference.</summary>
    public void SetParent(AssetRef parent) =>
        TryApply(doc => new PhysicsMaterialAsset
        {
            Uid = doc.Uid,
            Version = doc.Version,
            Parent = parent,
            Friction = doc.Friction,
            Restitution = doc.Restitution,
            Density = doc.Density,
            Surface = doc.Surface,
        });

    /// <summary>Sets the friction value.</summary>
    public void SetFriction(float value) =>
        TryApply(doc => Clone(doc, friction: Math.Clamp(value, 0f, PhysicsMaterialAsset.MaxFriction)));

    /// <summary>Clears the local friction override so the parent's (or default) is used.</summary>
    public void ResetFriction() =>
        TryApply(doc => Clone(doc, clearFriction: true));

    /// <summary>Sets the restitution value.</summary>
    public void SetRestitution(float value) =>
        TryApply(doc => Clone(doc, restitution: Math.Clamp(value, 0f, 1f)));

    /// <summary>Clears the local restitution override so the parent's (or default) is used.</summary>
    public void ResetRestitution() =>
        TryApply(doc => Clone(doc, clearRestitution: true));

    /// <summary>Sets the density value in kg/m³.</summary>
    public void SetDensity(float value) =>
        TryApply(doc => Clone(doc, density: Math.Clamp(value, 0.001f, PhysicsMaterialAsset.MaxDensity)));

    /// <summary>Clears the local density override so the parent's (or default) is used.</summary>
    public void ResetDensity() =>
        TryApply(doc => Clone(doc, clearDensity: true));

    /// <summary>Sets the surface name (empty/whitespace clears to null).</summary>
    public void SetSurface(string value)
    {
        string? trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        TryApply(doc => trimmed is null ? Clone(doc, clearSurface: true) : Clone(doc, surface: trimmed));
    }

    /// <summary>Clears the local surface override so the parent's (or none) is used.</summary>
    public void ResetSurface() =>
        TryApply(doc => Clone(doc, clearSurface: true));

    private void TryApply(Func<PhysicsMaterialAsset, PhysicsMaterialAsset> mutate)
    {
        if (ReadOnly || Document is null || _assets is null)
        {
            return;
        }

        SaveProblem = null;
        try
        {
            PhysicsMaterialAsset candidate = mutate(Document);
            ResolvedPhysicsMaterial resolved = candidate.Resolve(_assets, Path);
            string xml = AssetTemplates.Declaration + candidate.ToXml();
            _ = PhysicsMaterialAsset.Parse(xml, Path);
            _files.WriteAllText(Path, xml);
            Document = candidate;
            Resolved = resolved;
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            SaveProblem = e.Message;
        }
    }

    private static PhysicsMaterialAsset Clone(
        PhysicsMaterialAsset doc,
        float? friction = null,
        bool clearFriction = false,
        float? restitution = null,
        bool clearRestitution = false,
        float? density = null,
        bool clearDensity = false,
        string? surface = null,
        bool clearSurface = false) =>
        new()
        {
            Uid = doc.Uid,
            Version = doc.Version,
            Parent = doc.Parent,
            Friction = clearFriction ? null : (friction ?? doc.Friction),
            Restitution = clearRestitution ? null : (restitution ?? doc.Restitution),
            Density = clearDensity ? null : (density ?? doc.Density),
            Surface = clearSurface ? null : (surface ?? doc.Surface),
        };
}
