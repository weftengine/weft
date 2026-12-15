using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Materials;
using Weft.Core.Assets;

namespace Weft.Editor.Inspector;

/// <summary>
/// Pure editor state for inspecting and editing a <c>.wmat</c> material document: loads the document, resolves its parent chain, tracks overrides, validates edits before saving,
/// and triggers live hot reload in <see cref="Weft.Rendering.MaterialLibrary"/>. No ImGui dependency.
/// </summary>
public sealed class MaterialInspectorModel
{
    private readonly EditorProject _project;
    private readonly VirtualFileSystem _files;
    private readonly AssetDatabase? _assets;

    /// <summary>Creates a model for the <c>.wmat</c> file at <paramref name="path"/>.</summary>
    public MaterialInspectorModel(EditorProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(path);
        _project = project;
        _files = project.Session.World.Files ?? throw new InvalidOperationException("The project has no virtual file system.");
        _assets = project.Session.World.Assets;
        Path = VfsPath.Normalize(path);
        ReadOnly = !Path.StartsWith("res://", StringComparison.OrdinalIgnoreCase);
        Reload();
    }

    /// <summary>Normalized virtual path of the material.</summary>
    public string Path { get; }

    /// <summary>True when the file is in a read-only source (e.g. a mod or package).</summary>
    public bool ReadOnly { get; }

    /// <summary>Error message if the file could not be loaded or resolved; null when valid.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Error message if the last edit was rejected (e.g. parent cycle or missing shader); null when clean.</summary>
    public string? SaveProblem { get; private set; }

    /// <summary>The loaded material document, or null when <see cref="LoadProblem"/> is set.</summary>
    public MaterialAsset? Document { get; private set; }

    /// <summary>The resolved material (with parent chain merged), or null when <see cref="LoadProblem"/> is set.</summary>
    public ResolvedMaterial? Resolved { get; private set; }

    /// <summary>The document's UID.</summary>
    public AssetUid Uid => Document?.Uid ?? AssetUid.None;

    /// <summary>True when this material inherits from a parent <c>.wmat</c>.</summary>
    public bool HasParent => Document is { Parent.IsEmpty: false };

    /// <summary>The shader template reference (empty if inherited from parent).</summary>
    public AssetRef Shader => Document?.Shader ?? default;

    /// <summary>The parent material reference (empty if standalone).</summary>
    public AssetRef Parent => Document?.Parent ?? default;

    /// <summary>Effective alpha mode.</summary>
    public AlphaMode AlphaMode => Resolved?.AlphaMode ?? AlphaMode.Opaque;

    /// <summary>True when this document explicitly sets <c>alphaMode</c>.</summary>
    public bool IsAlphaModeOverridden => Document?.AlphaMode is not null;

    /// <summary>Effective alpha cutoff.</summary>
    public float AlphaCutoff => Resolved?.AlphaCutoff ?? MaterialAsset.DefaultAlphaCutoff;

    /// <summary>True when this document explicitly sets <c>alphaCutoff</c>.</summary>
    public bool IsAlphaCutoffOverridden => Document?.AlphaCutoff is not null;

    /// <summary>Effective double-sided flag.</summary>
    public bool DoubleSided => Resolved?.DoubleSided ?? false;

    /// <summary>True when this document explicitly sets <c>doubleSided</c>.</summary>
    public bool IsDoubleSidedOverridden => Document?.DoubleSided is not null;

    /// <summary>Re-reads the <c>.wmat</c> file from disk and re-resolves its parent chain.</summary>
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

            MaterialAsset doc = MaterialAsset.Load(_files, Path);
            ResolvedMaterial resolved = doc.Resolve(_assets, Path);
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

    /// <summary>True when this document explicitly defines or overrides the parameter <paramref name="name"/>.</summary>
    public bool HasOwnParameter(string name)
    {
        if (Document is null)
        {
            return false;
        }

        foreach (MaterialParameter p in Document.Parameters)
        {
            if (p.Name == name)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when this document explicitly defines or overrides the texture <paramref name="name"/>.</summary>
    public bool HasOwnTexture(string name)
    {
        if (Document is null)
        {
            return false;
        }

        foreach (MaterialTexture t in Document.Textures)
        {
            if (t.Name == name)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gets a 4-component color parameter (or fallback).</summary>
    public Vector4 GetColor4(string name, Vector4 fallback)
    {
        if (Resolved?.Parameter(name) is not { } p)
        {
            return fallback;
        }

        return p.Type switch
        {
            MaterialParameterType.Color or MaterialParameterType.Vec4 => p.Value,
            MaterialParameterType.Vec3 => new Vector4(p.Value.X, p.Value.Y, p.Value.Z, 1f),
            _ => fallback,
        };
    }

    /// <summary>Gets a 3-component color parameter (or fallback).</summary>
    public Vector3 GetColor3(string name, Vector3 fallback)
    {
        if (Resolved?.Parameter(name) is { Type: MaterialParameterType.Vec3 or MaterialParameterType.Color or MaterialParameterType.Vec4 } p)
        {
            return new Vector3(p.Value.X, p.Value.Y, p.Value.Z);
        }

        return fallback;
    }

    /// <summary>Gets a float parameter (or fallback).</summary>
    public float GetFloat(string name, float fallback) =>
        Resolved?.Parameter(name) is { Type: MaterialParameterType.Float } p && float.IsFinite(p.AsFloat) ? p.AsFloat : fallback;

    /// <summary>Gets a boolean parameter (or fallback).</summary>
    public bool GetBool(string name, bool fallback) =>
        Resolved?.Parameter(name) is { Type: MaterialParameterType.Bool } p ? p.AsBool : fallback;

    /// <summary>Gets a texture slot reference (or empty).</summary>
    public AssetRef GetTexture(string name) =>
        Resolved?.Texture(name)?.Ref ?? default;

    /// <summary>Sets the shader template reference.</summary>
    public void SetShader(AssetRef shader) =>
        TryApply(doc => new MaterialAsset
        {
            Uid = doc.Uid,
            Version = doc.Version,
            Shader = shader,
            Parent = doc.Parent,
            AlphaMode = doc.AlphaMode,
            AlphaCutoff = doc.AlphaCutoff,
            DoubleSided = doc.DoubleSided,
            Parameters = doc.Parameters,
            Textures = doc.Textures,
        });

    /// <summary>Sets the parent material reference.</summary>
    public void SetParent(AssetRef parent) =>
        TryApply(doc => new MaterialAsset
        {
            Uid = doc.Uid,
            Version = doc.Version,
            Shader = doc.Shader,
            Parent = parent,
            AlphaMode = doc.AlphaMode,
            AlphaCutoff = doc.AlphaCutoff,
            DoubleSided = doc.DoubleSided,
            Parameters = doc.Parameters,
            Textures = doc.Textures,
        });

    /// <summary>Sets the alpha mode.</summary>
    public void SetAlphaMode(AlphaMode mode) =>
        TryApply(doc => Clone(doc, alphaMode: mode, clearAlphaMode: false));

    /// <summary>Clears the alpha mode override.</summary>
    public void ResetAlphaMode() =>
        TryApply(doc => Clone(doc, alphaMode: null, clearAlphaMode: true));

    /// <summary>Sets the alpha cutoff for masked materials.</summary>
    public void SetAlphaCutoff(float cutoff) =>
        TryApply(doc => Clone(doc, alphaCutoff: Math.Clamp(cutoff, 0f, 1f), clearAlphaCutoff: false));

    /// <summary>Clears the alpha cutoff override.</summary>
    public void ResetAlphaCutoff() =>
        TryApply(doc => Clone(doc, alphaCutoff: null, clearAlphaCutoff: true));

    /// <summary>Sets whether both triangle faces are drawn.</summary>
    public void SetDoubleSided(bool doubleSided) =>
        TryApply(doc => Clone(doc, doubleSided: doubleSided, clearDoubleSided: false));

    /// <summary>Clears the double-sided override.</summary>
    public void ResetDoubleSided() =>
        TryApply(doc => Clone(doc, doubleSided: null, clearDoubleSided: true));

    /// <summary>Sets a color parameter.</summary>
    public void SetColor(string name, Vector4 value) =>
        SetParameter(MaterialParameter.Color(name, value));

    /// <summary>Sets a 3-component vector parameter.</summary>
    public void SetVec3(string name, Vector3 value) =>
        SetParameter(MaterialParameter.Vec3(name, value));

    /// <summary>Sets a float parameter.</summary>
    public void SetFloat(string name, float value) =>
        SetParameter(MaterialParameter.Float(name, value));

    /// <summary>Sets a boolean parameter.</summary>
    public void SetBool(string name, bool value) =>
        SetParameter(MaterialParameter.Bool(name, value));

    /// <summary>Removes a parameter override from this document.</summary>
    public void ResetParameter(string name) =>
        TryApply(doc =>
        {
            var list = new List<MaterialParameter>(doc.Parameters.Count);
            foreach (MaterialParameter p in doc.Parameters)
            {
                if (p.Name != name)
                {
                    list.Add(p);
                }
            }

            return Clone(doc, parameters: list);
        });

    /// <summary>Sets a texture slot reference.</summary>
    public void SetTexture(string name, AssetRef textureRef)
    {
        if (textureRef.IsEmpty)
        {
            ResetTexture(name);
            return;
        }

        TryApply(doc =>
        {
            var list = new List<MaterialTexture>(doc.Textures);
            int idx = list.FindIndex(t => t.Name == name);
            var updated = new MaterialTexture(name, textureRef);
            if (idx >= 0)
            {
                list[idx] = updated;
            }
            else
            {
                list.Add(updated);
            }

            return Clone(doc, textures: list);
        });
    }

    /// <summary>Removes a texture override from this document.</summary>
    public void ResetTexture(string name) =>
        TryApply(doc =>
        {
            var list = new List<MaterialTexture>(doc.Textures.Count);
            foreach (MaterialTexture t in doc.Textures)
            {
                if (t.Name != name)
                {
                    list.Add(t);
                }
            }

            return Clone(doc, textures: list);
        });

    private void SetParameter(MaterialParameter parameter) =>
        TryApply(doc =>
        {
            var list = new List<MaterialParameter>(doc.Parameters);
            int idx = list.FindIndex(p => p.Name == parameter.Name);
            if (idx >= 0)
            {
                list[idx] = parameter;
            }
            else
            {
                list.Add(parameter);
            }

            return Clone(doc, parameters: list);
        });

    private void TryApply(Func<MaterialAsset, MaterialAsset> mutate)
    {
        if (ReadOnly || Document is null || _assets is null)
        {
            return;
        }

        SaveProblem = null;
        try
        {
            MaterialAsset candidate = mutate(Document);
            if (candidate.Shader.IsEmpty && candidate.Parent.IsEmpty)
            {
                throw new ContentException("A material must have either a shader or a parent.");
            }

            ResolvedMaterial resolved = candidate.Resolve(_assets, Path);
            string xml = candidate.ToXml();
            _files.WriteAllText(Path, xml);
            Document = candidate;
            Resolved = resolved;
            _project.Session.Materials.Reload(Path);
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            SaveProblem = e.Message;
        }
    }

    private static MaterialAsset Clone(
        MaterialAsset doc,
        AlphaMode? alphaMode = null,
        bool clearAlphaMode = false,
        float? alphaCutoff = null,
        bool clearAlphaCutoff = false,
        bool? doubleSided = null,
        bool clearDoubleSided = false,
        IReadOnlyList<MaterialParameter>? parameters = null,
        IReadOnlyList<MaterialTexture>? textures = null) =>
        new()
        {
            Uid = doc.Uid,
            Version = doc.Version,
            Shader = doc.Shader,
            Parent = doc.Parent,
            AlphaMode = clearAlphaMode ? null : (alphaMode ?? doc.AlphaMode),
            AlphaCutoff = clearAlphaCutoff ? null : (alphaCutoff ?? doc.AlphaCutoff),
            DoubleSided = clearDoubleSided ? null : (doubleSided ?? doc.DoubleSided),
            Parameters = parameters ?? doc.Parameters,
            Textures = textures ?? doc.Textures,
        };
}
