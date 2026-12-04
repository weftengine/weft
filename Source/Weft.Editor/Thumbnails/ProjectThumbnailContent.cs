using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Materials;

namespace Weft.Editor.Thumbnails;

/// <summary>
/// Where the thumbnails of an open project get their data: the project's files, as its session sees them (<c>res://</c> and the mounted packages). <see cref="Prepare"/> runs on the main thread and only looks at
/// timestamps (and, for a material, reads its small document); the data itself is loaded by the <see cref="ThumbnailRequest.Load"/> it returns, which runs on a worker and shares nothing with the main thread but the
/// file system (safe for reads) and the asset database (guarded by a lock).
/// <para>
/// <b>The key</b> of an asset is made of the timestamps and sizes of its file and of the imported artifact that replaces it (so an import, a re-import, an edit, a file moved over it all change it), and for a material of
/// the timestamps of its parents and of the textures it names. It is not a hash of the bytes: it must be cheap to look at for every tile on the screen.
/// </para>
/// </summary>
public sealed class ProjectThumbnailContent : IThumbnailContent
{
    /// <summary>The largest file an image thumbnail decodes, in bytes: a bigger one gets the icon.</summary>
    public const long MaxImageBytes = 256L * 1024 * 1024;

    /// <summary>The most vertices a model may have to get a thumbnail: a model that big is the user's scene, not an asset to preview.</summary>
    public const int MaxVertices = 4_000_000;

    /// <summary>The longest side the textures of a model or a material are kept at for a thumbnail (the sphere is 128 pixels wide).</summary>
    public const int MaxTextureSide = 512;

    private readonly EditorProject _project;
    private readonly TextureCaps _caps;
    private readonly int _size;
    private object? _session;
    private int _sessionNumber;
    private VirtualFileSystem? _keyFiles;
    private ContentLoader? _keyLoader;
    private int _keyLoaderVersion = -1;

    /// <param name="project">The open project.</param>
    /// <param name="caps">The compressed texture formats the GPU samples, for the textures of models and materials.</param>
    /// <param name="size">The side of a thumbnail, in pixels: an image is made to fit it.</param>
    public ProjectThumbnailContent(EditorProject project, TextureCaps caps, int size = ThumbnailGpu.DefaultSize)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _caps = caps;
        _size = size;
    }

    /// <inheritdoc/>
    public int Version
    {
        get
        {
            object session = _project.Session;
            if (!ReferenceEquals(session, _session))
            {
                _session = session;
                _sessionNumber++;
            }

            return _project.AssetsVersion + (_sessionNumber << 20);
        }
    }

    /// <inheritdoc/>
    public ThumbnailRequest? Prepare(string path, ThumbnailKind kind)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (kind == ThumbnailKind.Icon || _project.Session.Files is not { } files || !files.FileExists(path))
        {
            return null;
        }

        string[] roots = [.. _project.Session.World.Assets?.Roots ?? []];
        return kind switch
        {
            ThumbnailKind.Image => PrepareImage(files, roots, path),
            ThumbnailKind.Model => PrepareModel(files, roots, path),
            _ => PrepareMaterial(files, roots, path),
        };
    }

    private ThumbnailRequest PrepareImage(VirtualFileSystem files, string[] roots, string path)
    {
        string key = KeyOf("image", files, path);
        int size = _size;
        return new ThumbnailRequest(key, () => new ThumbnailPayload { Bitmap = LoadImage(files, roots, path, size) });
    }

    private ThumbnailRequest PrepareModel(VirtualFileSystem files, string[] roots, string path)
    {
        string key = KeyOf("model", files, path);
        TextureCaps caps = _caps;
        return new ThumbnailRequest(key, () => new ThumbnailPayload { Model = LoadModel(files, roots, path, caps) });
    }

    private ThumbnailRequest PrepareMaterial(VirtualFileSystem files, string[] roots, string path)
    {
        AssetDatabase? assets = _project.Session.World.Assets;
        ResolvedMaterial resolved;
        var textures = new List<(string Slot, string Path)>();
        try
        {
            resolved = MaterialAsset.Load(files, path).Resolve(assets ?? throw new ContentException("The game has no asset database."), path);
            foreach (string slot in MaterialPreviewModel.TextureNames)
            {
                if (resolved.Texture(slot) is { } texture && assets.Resolve(texture.Ref) is { } texturePath && files.FileExists(texturePath))
                {
                    textures.Add((slot, texturePath));
                }
            }
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            // The document does not read: its version is still told by its file, and the load says why.
            string message = e.Message;
            return new ThumbnailRequest(KeyOf("material-invalid", files, path), () => throw new ContentException(message));
        }

        var parts = new StringBuilder();
        parts.Append(KeyOf("material", files, path));
        foreach (string document in resolved.Chain.Skip(1))
        {
            parts.Append('|').Append(KeyOf("parent", files, document));
        }

        foreach ((string slot, string texturePath) in textures)
        {
            parts.Append('|').Append(slot).Append('=').Append(KeyOf("texture", files, texturePath));
        }

        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parts.ToString())))[..24];
        TextureCaps caps = _caps;
        string name = VfsPath.FileName(path);
        return new ThumbnailRequest(key, () => new ThumbnailPayload { Model = LoadMaterial(files, roots, resolved, name, textures, caps) });
    }

    // ---- Keys ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>The version of one file: its stamp and the stamp of the artifact that replaces it, when an import made one.</summary>
    private string KeyOf(string what, VirtualFileSystem files, string path)
    {
        if (!ReferenceEquals(_keyFiles, files))
        {
            _keyFiles = files;
            _keyLoader = new ContentLoader(files);
            _keyLoaderVersion = Version;
        }
        else if (_keyLoaderVersion != Version)
        {
            _keyLoader!.Refresh(); // the index of the imports is read again
            _keyLoaderVersion = Version;
        }

        string? artifact = null;
        try
        {
            artifact = _keyLoader!.ArtifactPathFor(path);
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException or FormatException)
        {
            // An index that does not read: the file's own stamp still tells.
        }

        return $"{what}:{Stamp(files, path)}:{(artifact is null ? "-" : artifact + "@" + Stamp(files, artifact))}";
    }

    /// <summary>The size and the time of the last write of a file (a file in a pack, which never changes under the editor, has its size only); <c>none</c> when it is not there.</summary>
    public static string Stamp(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            if (files.TryGetPhysicalPath(path) is { } physical)
            {
                var info = new FileInfo(physical);
                return info.Exists ? $"{info.Length}.{info.LastWriteTimeUtc.Ticks}" : "none";
            }

            if (!files.FileExists(path))
            {
                return "none";
            }

            using Stream stream = files.OpenRead(path);
            return stream.CanSeek ? stream.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) : "stream";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or VfsException)
        {
            return "unreadable";
        }
    }

    // ---- Loading, on a worker ---------------------------------------------------------------------------------------------------------------

    private static ContentLoader NewLoader(VirtualFileSystem files, string[] roots)
    {
        var loader = new ContentLoader(files);
        foreach (string root in roots)
        {
            if (!loader.Assets.Roots.Contains(root))
            {
                loader.Assets.Roots.Add(root);
            }
        }

        return loader;
    }

    private static ThumbnailBitmap LoadImage(VirtualFileSystem files, string[] roots, string path, int size)
    {
        ContentLoader loader = NewLoader(files, roots);
        string source = loader.ArtifactPathFor(path) ?? path;
        using (Stream stream = files.OpenRead(source))
        {
            if (stream.CanSeek && stream.Length > MaxImageBytes)
            {
                throw new ContentException($"{path} is {stream.Length / (1024 * 1024)} MB, more than a thumbnail decodes.");
            }
        }

        TextureData texture = loader.LoadTexture(path, srgb: true, TextureCaps.None, mipmaps: false);
        return ThumbnailBitmap.FromTexture(texture, size);
    }

    private static ModelData LoadModel(VirtualFileSystem files, string[] roots, string path, TextureCaps caps)
    {
        ModelData model = NewLoader(files, roots).LoadModel(path, new ContentOptions { TextureCaps = caps });
        long vertices = model.Meshes.Sum(m => (long)m.Vertices.Length);
        if (vertices > MaxVertices)
        {
            throw new ContentException($"{path} has {vertices} vertices, more than a thumbnail draws.");
        }

        return WithSmallTextures(model);
    }

    private static ModelData LoadMaterial(VirtualFileSystem files, string[] roots, ResolvedMaterial material, string name, List<(string Slot, string Path)> paths, TextureCaps caps)
    {
        ContentLoader loader = NewLoader(files, roots);
        var textures = new Dictionary<string, TextureData>(StringComparer.Ordinal);
        foreach ((string slot, string path) in paths)
        {
            try
            {
                textures[slot] = Shrink(loader.LoadTexture(path, srgb: slot is "baseColor" or "emissive", caps, mipmaps: true));
            }
            catch (Exception e) when (e is ContentException or IOException or VfsException or FormatException)
            {
                // A texture that does not load is left out: the sphere is drawn without it, and the thumbnail says what the rest of the material looks like.
            }
        }

        return MaterialPreviewModel.Build(material, name, textures);
    }

    /// <summary>The model with the top mip levels of its big textures left out: a thumbnail is 128 pixels wide, and a four-thousand-pixel texture would stall the upload and take the GPU's memory for nothing.</summary>
    internal static ModelData WithSmallTextures(ModelData model)
    {
        if (model.Textures.All(t => Math.Max(t.Width, t.Height) <= MaxTextureSide || t.LevelCount <= 1))
        {
            return model;
        }

        return new ModelData
        {
            Name = model.Name,
            Meshes = model.Meshes,
            Instances = model.Instances,
            Materials = model.Materials,
            Textures = [.. model.Textures.Select(Shrink)],
            Lights = model.Lights,
            BoundsMin = model.BoundsMin,
            BoundsMax = model.BoundsMax,
        };
    }

    /// <summary>The texture without the mip levels above <see cref="MaxTextureSide"/>; one that has no smaller level to fall back to is kept as it is.</summary>
    internal static TextureData Shrink(TextureData texture)
    {
        int skip = 0;
        while (skip < texture.LevelCount - 1 && Math.Max(texture.Width >> skip, texture.Height >> skip) > MaxTextureSide)
        {
            skip++;
        }

        return skip == 0
            ? texture
            : new TextureData(texture.Name, texture.Format, Math.Max(1, texture.Width >> skip), Math.Max(1, texture.Height >> skip), [.. texture.Mips.Skip(skip)], texture.Srgb, texture.Sampler);
    }
}
