using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Content.Textures;
using Weft.Core.Graphics;

namespace Weft.Editor.Thumbnails;

/// <summary>
/// Where the thumbnails of an open project get their data: the project's files, as its session sees them (<c>res://</c> and the mounted packages). <see cref="Prepare"/> runs on the main thread and only looks at
/// timestamps (and, for a material, reads its small document); the data itself is loaded by the <see cref="ThumbnailRequest.Load"/> it returns, which runs on a worker and shares nothing with the main thread but the
/// file system (safe for reads) and the asset database (guarded by a lock).
/// <para>
/// <b>The key</b> of an asset is made of the timestamps and sizes of its file and of the imported artifact that replaces it (so an import, a re-import, an edit, a file moved over it all change it), and for a material of
/// the timestamps of its parents and of the textures it names. It is not a hash of the bytes of the big files (images, models): it must be cheap to look at for every tile on the screen, so a file that is
/// rewritten to the same size within the file system's timestamp granularity looks unchanged until its size or its time moves (a failed one is tried again after a delay anyway, see <see cref="ThumbnailRetry"/>).
/// A material is a small document, and its key does include a hash of the bytes of the document and of each parent, so an edit that keeps its length is seen, and so is a broken document that is fixed (or broken
/// again another way) within the same tick.
/// </para>
/// <para>
/// <b>Limits</b> are checked before anything is allocated: a file over <see cref="MaxImageBytes"/> is not read, and an image, a texture or a KTX 2 file whose header claims more than
/// <see cref="ThumbnailBitmap.MaxSourcePixels"/> pixels is refused from its header, as the decoders would allocate the pixels first.
/// </para>
/// <para>
/// <b>Cancellation.</b> A load checks its token between its steps (the file, the header, the decode, each texture of a material, each file a glTF model reads), so that closing the project does not wait long for it;
/// the one decode of one image that has begun is not interrupted (it is bounded by the limits above).
/// </para>
/// </summary>
public sealed class ProjectThumbnailContent : IThumbnailContent
{
    /// <summary>The largest file an image thumbnail decodes, in bytes: a bigger one gets the icon.</summary>
    public const long MaxImageBytes = 256L * 1024 * 1024;

    /// <summary>The most bytes of one file a model thumbnail reads (the model, a buffer or an image it names), checked before the file is read.</summary>
    public const long MaxModelFileBytes = MaxImageBytes;

    /// <summary>The most bytes a model thumbnail reads in all, over the model and every file it names.</summary>
    public const long MaxModelTotalBytes = 512L * 1024 * 1024;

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
        return new ThumbnailRequest(key, token => new ThumbnailPayload { Bitmap = LoadImage(files, roots, path, size, token) });
    }

    private ThumbnailRequest PrepareModel(VirtualFileSystem files, string[] roots, string path)
    {
        string key = KeyOf("model", files, path);
        TextureCaps caps = _caps;
        return new ThumbnailRequest(key, token => new ThumbnailPayload { Model = LoadModel(files, roots, path, caps, token) });
    }

    private ThumbnailRequest PrepareMaterial(VirtualFileSystem files, string[] roots, string path)
    {
        AssetDatabase? assets = _project.Session.World.Assets;
        ResolvedMaterial resolved;
        var textures = new List<(string Slot, string Path)>();
        try
        {
            resolved = MaterialAsset.Load(files, path).Resolve(assets ?? throw new ContentException("The game has no asset database."), path);
            foreach (MaterialTextureSlot slot in MaterialMapper.TextureSlots)
            {
                if (resolved.Texture(slot.Name) is { } texture && assets.Resolve(texture.Ref) is { } texturePath && files.FileExists(texturePath))
                {
                    textures.Add((slot.Name, texturePath));
                }
            }
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            // The document does not read: its version is still told by its file, and the load says why.
            string message = e.Message;
            return new ThumbnailRequest($"{KeyOf("material-invalid", files, path)}#{HashOf(files, path)}", _ => throw new ContentException(message));
        }

        var parts = new StringBuilder();
        parts.Append(KeyOf("material", files, path)).Append('#').Append(HashOf(files, path));
        foreach (string document in resolved.Chain.Skip(1))
        {
            parts.Append('|').Append(KeyOf("parent", files, document)).Append('#').Append(HashOf(files, document));
        }

        foreach ((string slot, string texturePath) in textures)
        {
            parts.Append('|').Append(slot).Append('=').Append(KeyOf("texture", files, texturePath));
        }

        string? shaderSource = null;
        string? shaderPath = null;
        if (!resolved.Shader.IsEmpty && assets.Resolve(resolved.Shader) is { } resolvedShaderPath && files.FileExists(resolvedShaderPath))
        {
            shaderPath = VfsPath.Normalize(resolvedShaderPath);
            parts.Append("|shader=").Append(KeyOf("shader", files, shaderPath)).Append('#').Append(HashOf(files, shaderPath));
            if (AssetFormats.Graph.Matches(shaderPath))
            {
                try
                {
                    Weft.Content.Graphs.GraphDocument graph = Weft.Content.Graphs.GraphDocument.Load(files, shaderPath);
                    MaterialGraphCompileResult compiled = MaterialGraphCompiler.Compile(graph);
                    if (compiled.Success)
                    {
                        shaderSource = compiled.SlangSource;
                        foreach (Weft.Content.Graphs.GraphNode node in graph.Nodes)
                        {
                            if (node.Type != "texture.sample" || node.FindProperty("texture") is not { IsRef: true, Ref.IsEmpty: false } texProp)
                            {
                                continue;
                            }

                            string slot = node.FindProperty("slot")?.Value ?? "baseColor";
                            if (textures.Any(t => t.Slot == slot))
                            {
                                continue;
                            }

                            if (assets.Resolve(texProp.Ref) is { } nodeTexPath && files.FileExists(nodeTexPath))
                            {
                                textures.Add((slot, nodeTexPath));
                            }
                        }
                    }
                }
                catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
                {
                    // Fall back to default preview if the graph cannot be read.
                }
            }
            else if (AssetFormats.Slang.Matches(shaderPath))
            {
                try
                {
                    shaderSource = files.ReadAllText(shaderPath);
                }
                catch (Exception e) when (e is IOException or VfsException or UnauthorizedAccessException)
                {
                    // Fall back to default preview if the shader cannot be read.
                }
            }
        }

        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parts.ToString())))[..24];
        TextureCaps caps = _caps;
        string name = VfsPath.FileName(path);
        return new ThumbnailRequest(key, token => new ThumbnailPayload { Model = LoadMaterial(files, roots, resolved, name, textures, caps, token), ShaderSource = shaderSource, ShaderKey = shaderPath });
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

    /// <summary>The documents a hash is taken of are small; a bigger file is told by its stamp alone.</summary>
    private const long MaxHashedBytes = 1024 * 1024;

    /// <summary>A short hash of the bytes of a small document (a material), so that an edit that leaves the file's size and time as they were is still seen. <c>unread</c> when it cannot be read, <c>big</c> when it is not small.</summary>
    internal static string HashOf(VirtualFileSystem files, string path)
    {
        try
        {
            using Stream stream = files.OpenRead(path);
            if (stream.CanSeek && stream.Length > MaxHashedBytes)
            {
                return "big";
            }

            return Convert.ToHexString(SHA256.HashData(stream))[..16];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or VfsException)
        {
            return "unread";
        }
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

    internal static ContentLoader NewLoader(VirtualFileSystem files, string[] roots)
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

    /// <summary>
    /// The texture or image at <paramref name="path"/>, read and checked before it is decoded: the file's size is under <see cref="MaxImageBytes"/> (before it is read) and its header, which every format has, claims at most
    /// <see cref="ThumbnailBitmap.MaxSourcePixels"/> pixels (before a pixel is allocated). Otherwise as <see cref="ContentLoader.LoadTexture"/>: an imported artifact stands in for its source.
    /// </summary>
    internal static TextureData LoadTextureChecked(VirtualFileSystem files, ContentLoader loader, string path, bool srgb, TextureCaps caps, bool mipmaps, CancellationToken token)
    {
        string? artifact = loader.ArtifactPathFor(path);
        byte[] bytes = ReadLimited(files, artifact ?? path, path, MaxImageBytes);
        token.ThrowIfCancellationRequested();
        CheckSize(path, bytes, ThumbnailBitmap.MaxSourcePixels);
        token.ThrowIfCancellationRequested();
        if (artifact is not null)
        {
            return TextureLoader.Load(path, bytes, TextureLoader.IsSrgb(path, bytes), caps);       // the artifact knows which it is
        }

        return TextureLoader.IsTexture(bytes) ? TextureLoader.Load(path, bytes, srgb, caps, SamplerData.Default) : ImageDecoder.Decode(path, bytes, srgb, SamplerData.Default, mipmaps);
    }

    /// <summary>The bytes of the file, which is not read when it is bigger than <paramref name="limit"/> (a stream that does not say how long it is is stopped when it has given more).</summary>
    internal static byte[] ReadLimited(VirtualFileSystem files, string source, string path, long limit)
    {
        using Stream stream = files.OpenRead(source);
        if (stream.CanSeek)
        {
            if (stream.Length > limit)
            {
                throw new ContentException($"{path} is {stream.Length / (1024 * 1024)} MB, more than a thumbnail reads.");
            }

            byte[] bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }

        using var copy = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            copy.Write(buffer, 0, read);
            if (copy.Length > limit)
            {
                throw new ContentException($"{path} is more than {limit / (1024 * 1024)} MB, more than a thumbnail reads.");
            }
        }

        return copy.ToArray();
    }

    /// <summary>Refuses a file whose header claims more than <paramref name="maxPixels"/> pixels, before anything is decoded. A header that does not say is left to the decoder, which fails with its own reason.</summary>
    /// <exception cref="ContentException">The picture the header describes is too big.</exception>
    internal static void CheckSize(string name, byte[] file, long maxPixels)
    {
        if (TextureLoader.TryReadSize(file, out int width, out int height) && (long)width * height > maxPixels)
        {
            throw new ContentException($"{name} is {width}x{height} pixels, more than a thumbnail decodes.");
        }
    }

    private static ThumbnailBitmap LoadImage(VirtualFileSystem files, string[] roots, string path, int size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TextureData texture = LoadTextureChecked(files, NewLoader(files, roots), path, srgb: true, TextureCaps.None, mipmaps: false, token);
        token.ThrowIfCancellationRequested();
        return ThumbnailBitmap.FromTexture(texture, size);
    }

    /// <summary>
    /// The model at <paramref name="path"/> with its textures, under limits that are checked before anything is allocated: every file it reads (the model, each buffer and image a glTF names, the parts of an imported
    /// one) is under <paramref name="maxFileBytes"/> and all of them together under <paramref name="maxTotalBytes"/> (the size is looked at before the file is read), the glTF's accessors are added up while it is
    /// read and refused over <paramref name="maxVertices"/> before a vertex is made, and an image whose header claims more than <see cref="ThumbnailBitmap.MaxSourcePixels"/> pixels is not decoded.
    /// </summary>
    internal static ModelData LoadModel(VirtualFileSystem files, string[] roots, string path, TextureCaps caps, CancellationToken token, long maxFileBytes = MaxModelFileBytes, long maxTotalBytes = MaxModelTotalBytes, long maxVertices = MaxVertices)
    {
        token.ThrowIfCancellationRequested();
        long total = 0;
        var options = new ContentOptions
        {
            TextureCaps = caps,
            MaxVertices = maxVertices,
            MaxImagePixels = ThumbnailBitmap.MaxSourcePixels,
            ReadFile = file =>
            {
                token.ThrowIfCancellationRequested();       // each buffer and image a glTF file names: a stop is seen between them
                byte[] bytes = ReadLimited(files, file, file, Math.Min(maxFileBytes, maxTotalBytes - total));
                total += bytes.Length;
                return bytes;
            },
        };
        ModelData model = NewLoader(files, roots).LoadModel(path, options);
        token.ThrowIfCancellationRequested();
        long vertices = model.Meshes.Sum(m => (long)m.Vertices.Length);
        if (vertices > maxVertices)
        {
            throw new ContentException($"{path} has {vertices} vertices, more than a thumbnail draws.");
        }

        return WithSmallTextures(model);
    }

    private static ModelData LoadMaterial(VirtualFileSystem files, string[] roots, ResolvedMaterial material, string name, List<(string Slot, string Path)> paths, TextureCaps caps, CancellationToken token)
    {
        ContentLoader loader = NewLoader(files, roots);
        var textures = new Dictionary<string, TextureData>(StringComparer.Ordinal);
        foreach ((string slot, string path) in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                textures[slot] = Shrink(LoadTextureChecked(files, loader, path, srgb: slot is "baseColor" or "emissive", caps, mipmaps: true, token));
            }
            catch (Exception e) when (e is ContentException or IOException or VfsException or FormatException)
            {
                // A texture that does not load is left out: the sphere is drawn without it, and the thumbnail says what the rest of the material looks like.
            }
        }

        token.ThrowIfCancellationRequested();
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
