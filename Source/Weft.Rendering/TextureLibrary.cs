using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Textures;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// A 3D colour lookup table stored as a horizontal RGBA8 strip of <see cref="Size"/> slices of <see cref="Size"/> x <see cref="Size"/> pixels (<c>256 x 16</c> or <c>1024 x 32</c>): red increases to the right within
/// each slice, green increases downwards, and blue increases from slice to slice. The pixels hold display-encoded numbers directly (no sRGB decoding and no mip chain).
/// </summary>
public sealed class ColorLutData
{
    private readonly byte[] _pixels;

    /// <param name="name">What the table is called in logs and GPU labels (typically its path).</param>
    /// <param name="size">The cube edge length: 16 (for a 256 x 16 strip) or 32 (for a 1024 x 32 strip).</param>
    /// <param name="pixels">Tightly packed RGBA8 pixels, top row first (<c>size * size * size * 4</c> bytes).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is neither 16 nor 32.</exception>
    /// <exception cref="ArgumentException"><paramref name="pixels"/> does not have <c>size * size * size * 4</c> bytes.</exception>
    public ColorLutData(string name, int size, byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(pixels);
        if (size is not (16 or 32))
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "A colour LUT must have size 16 (256x16) or 32 (1024x32).");
        }

        int expected = size * size * size * 4;
        if (pixels.Length != expected)
        {
            throw new ArgumentException($"A size-{size} colour LUT needs {expected} RGBA8 bytes, got {pixels.Length}.", nameof(pixels));
        }

        Name = name;
        Size = size;
        _pixels = (byte[])pixels.Clone();
    }

    /// <summary>What the table is called (its path or a test name).</summary>
    public string Name { get; }

    /// <summary>Cube edge length in texels: 16 or 32.</summary>
    public int Size { get; }

    /// <summary>Width of the 2D strip in pixels (<c>Size * Size</c>: 256 or 1024).</summary>
    public int Width => Size * Size;

    /// <summary>Height of the 2D strip in pixels (<c>Size</c>: 16 or 32).</summary>
    public int Height => Size;

    /// <summary>Tightly packed RGBA8 texels of the strip, top row first.</summary>
    public ReadOnlyMemory<byte> Pixels => _pixels;

    /// <summary>True when <paramref name="width"/> x <paramref name="height"/> is a valid LUT strip (<c>256 x 16</c> or <c>1024 x 32</c>), setting <paramref name="size"/> to 16 or 32.</summary>
    public static bool IsValidShape(int width, int height, out int size)
    {
        if (width == 256 && height == 16)
        {
            size = 16;
            return true;
        }

        if (width == 1024 && height == 32)
        {
            size = 32;
            return true;
        }

        size = 0;
        return false;
    }
}

/// <summary>
/// The textures components name directly (<see cref="PostProcess.Lut"/> is an id from here; scripts see this as <c>textures</c>). A texture is given one id per path and reloaded when its file changes, so
/// entities keep their id. Ids are never reused.
/// </summary>
/// <remarks>
/// Like <see cref="EnvironmentLibrary"/>: an id is handed out as soon as a path names a readable file; the picture is read the first time something draws with it, and a file that cannot be read or has the
/// wrong shape for a LUT is logged once and ignored until it is reloaded. Everything runs on the thread that renders.
/// </remarks>
[WeftClass]
public sealed partial class TextureLibrary : EngineObject, IDisposable
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _textures = [];
    private uint _next = 1;

    private sealed class Entry(string? path)
    {
        public string? Path { get; } = path;

        public ColorLutData? Lut { get; set; }

        public bool LutFailed { get; set; }
    }

    /// <param name="files">Where textures are read from.</param>
    /// <param name="content">Resolves paths and UIDs and locates imported artifacts.</param>
    public TextureLibrary(VirtualFileSystem files, ContentLoader content)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(content);
        _files = files;
        _content = content;
    }

    /// <summary>How many textures have an id.</summary>
    public int Count => _textures.Count;

    /// <summary>
    /// The id of the texture at <paramref name="path"/> (an image file or its <c>uid://…</c>), which is the same for every call with that path. The file has to exist (or, in a game that shipped only its
    /// imported artifacts, be an imported one); its contents are decoded when first drawn.
    /// </summary>
    [Method]
    public uint Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        path = _content.ResolveAssetPath(path);
        string canonical = VfsPath.Normalize(path);
        if (_byPath.TryGetValue(canonical, out uint id))
        {
            return id;
        }

        if (!_files.FileExists(canonical) && _content.ArtifactPathFor(canonical) is null)
        {
            throw new FileNotFoundException($"There is no texture file at {path}.");
        }

        id = _next++;
        _textures[id] = new Entry(canonical);
        _byPath[canonical] = id;
        return id;
    }

    /// <summary>Gives a colour LUT made in code an id.</summary>
    public uint AddLut(ColorLutData lut)
    {
        ArgumentNullException.ThrowIfNull(lut);
        uint id = _next++;
        _textures[id] = new Entry(null) { Lut = lut };
        return id;
    }

    /// <summary>
    /// The colour LUT with that id, read now if it has not been; null when there is none (0, or one that was removed), its file does not load, or its picture does not have a valid strip shape
    /// (<c>256 x 16</c> or <c>1024 x 32</c>). A wrong shape or load error is logged once until the file is reloaded.
    /// </summary>
    public ColorLutData? FindLut(uint id)
    {
        if (!_textures.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Lut is null && !entry.LutFailed && entry.Path is not null)
        {
            try
            {
                entry.Lut = ReadLut(entry.Path);
                if (entry.Lut is null)
                {
                    entry.LutFailed = true;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.LutFailed = true;
                Log.Error("Textures", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Lut;
    }

    /// <summary>The path the texture <paramref name="id"/> was loaded from, or null for an id the library does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => _textures.TryGetValue(id, out Entry? entry) ? entry.Path : null;

    /// <summary>The id of the texture loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;
    }

    /// <summary>
    /// Reads the texture at <paramref name="path"/> again, if it has an id, under the same id. When the file no longer loads the exception propagates and the old LUT stays. Returns false when the path has no id.
    /// </summary>
    public bool Reload(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string canonical = VfsPath.Normalize(path);
        if (!_byPath.TryGetValue(canonical, out uint id))
        {
            return false;
        }

        Entry entry = _textures[id];
        entry.LutFailed = false;
        if (entry.Lut is not null)
        {
            ColorLutData? reloaded = ReadLut(canonical);
            entry.Lut = reloaded;
            entry.LutFailed = reloaded is null;
        }

        return true;
    }

    /// <summary>Forgets a texture; a component that still names its id gets none. Returns false when there was none.</summary>
    public bool Remove(uint id)
    {
        if (!_textures.Remove(id, out Entry? entry))
        {
            return false;
        }

        if (entry.Path is not null)
        {
            _byPath.Remove(entry.Path);
        }

        return true;
    }

    /// <summary>Forgets every texture.</summary>
    public void Dispose() => Destroy();

    /// <summary>Forgets every texture.</summary>
    protected override void OnDestroyed()
    {
        _textures.Clear();
        _byPath.Clear();
    }

    private ColorLutData? ReadLut(string canonical)
    {
        if (_content.ArtifactPathFor(canonical) is { } artifactPath)
        {
            return ReadWtexLut(canonical, _files.ReadAllBytes(artifactPath));
        }

        byte[] bytes = _files.ReadAllBytes(canonical);
        if (WtexFile.IsWtex(bytes))
        {
            return ReadWtexLut(canonical, bytes);
        }

        if (Ktx2Loader.IsKtx2(bytes))
        {
            if (TextureLoader.TryReadSize(bytes, out int ktxWidth, out int ktxHeight) && !ColorLutData.IsValidShape(ktxWidth, ktxHeight, out _))
            {
                LogWrongShape(canonical, ktxWidth, ktxHeight);
                return null;
            }

            TextureData decoded = TextureLoader.Load(canonical, bytes, srgb: false, TextureCaps.None);
            if (!ColorLutData.IsValidShape(decoded.Width, decoded.Height, out int ktxSize))
            {
                LogWrongShape(canonical, decoded.Width, decoded.Height);
                return null;
            }

            return new ColorLutData(canonical, ktxSize, decoded.Mips[0]);
        }

        if (ImageDecoder.TryReadSize(bytes, out int headerWidth, out int headerHeight) && !ColorLutData.IsValidShape(headerWidth, headerHeight, out _))
        {
            LogWrongShape(canonical, headerWidth, headerHeight);
            return null;
        }

        byte[] pixels = ImageDecoder.DecodeRgba8(canonical, bytes, out int width, out int height);
        if (!ColorLutData.IsValidShape(width, height, out int size))
        {
            LogWrongShape(canonical, width, height);
            return null;
        }

        return new ColorLutData(canonical, size, pixels);
    }

    private static ColorLutData? ReadWtexLut(string canonical, byte[] file)
    {
        WtexFile wtex = WtexFile.Read(file, canonical);
        WtexInfo info = wtex.Info;
        if (info.Layers > 1 || info.Faces > 1 || info.Depth > 1 || (info.Flags & (WtexTraits.Array | WtexTraits.Cube)) != 0)
        {
            Log.Error("Textures", $"Color LUT '{canonical}' is {info.Width}x{info.Height} and not a plain 2D strip; expected a 256x16 or 1024x32 strip, ignoring it.");
            return null;
        }

        if (!ColorLutData.IsValidShape(info.Width, info.Height, out int size))
        {
            LogWrongShape(canonical, info.Width, info.Height);
            return null;
        }

        if (info.Payload == WtexPayload.Rgba8)
        {
            return new ColorLutData(canonical, size, wtex.ReadLevel(0).ToArray());
        }

        if (info.Payload == WtexPayload.Uastc)
        {
            Log.Warn("Textures", $"Color LUT '{canonical}' was imported with UASTC compression; set compression=\"none\" srgb=\"false\" mips=\"false\" maxSize=\"none\" in its .wimp sidecar so its colours are exact.");
            TextureData decoded = TextureLoader.Load(canonical, file, srgb: false, TextureCaps.None);
            return new ColorLutData(canonical, size, decoded.Mips[0]);
        }

        Log.Error("Textures", $"Color LUT '{canonical}' is stored as block-compressed {info.Payload}; set compression=\"none\" srgb=\"false\" mips=\"false\" maxSize=\"none\" in its .wimp sidecar and reimport, ignoring it.");
        return null;
    }

    private static void LogWrongShape(string path, int width, int height) =>
        Log.Error("Textures", $"Color LUT '{path}' is {width}x{height} pixels; expected a 256x16 or 1024x32 strip, ignoring it.");
}
