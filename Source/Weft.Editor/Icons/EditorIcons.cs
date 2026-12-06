using System;
using System.Collections.Generic;
using Weft.Content.Assets;
using Weft.Core.Logging;
using Weft.Editor.Assets;
using Weft.Editor.Thumbnails;

namespace Weft.Editor.Icons;

/// <summary>An icon ready to draw: its texture in the bindless heap (what <c>ImGui.Image</c> takes) and the side of the picture it is.</summary>
/// <param name="Texture">The index of the texture in the bindless heap; 0 when there is none (slot 0 of the heap is a white texel, never an icon).</param>
/// <param name="Size">The side of the picture in pixels (0 when there is none).</param>
public readonly record struct IconPicture(uint Texture, int Size)
{
    /// <summary>There is a texture to draw: false with no GPU, for a picture that could not be loaded, and after <see cref="EditorIcons.Dispose"/>.</summary>
    public bool IsAvailable => Texture != 0;

    /// <summary>What <see cref="EditorIcons.Get"/> gives when there is no icon: the caller draws no picture (and keeps its text).</summary>
    public static IconPicture None => default;
}

/// <summary>
/// The editor's icons on the GPU: each picture of <see cref="IconCatalog"/> is decoded from the PNG embedded in the editor and uploaded the first time something asks for it (a size of an icon is a few KiB; a
/// browser that shows twenty kinds of file uploads twenty), and kept until the editor ends. They are textures of the bindless heap like the thumbnails (<see cref="IThumbnailGpu.Upload"/>, which is how the editor
/// shows any texture in ImGui), so the panels draw them with <c>ImDrawListAddImage</c>.
/// <para>
/// <b>Who owns what.</b> The editor makes one for its device, after the thumbnail renderer whose uploads it uses and so before it in the order of disposal, and disposes it when the frames are done: it frees the textures,
/// which no frame may still sample. <see cref="Get"/> is for the main thread. With no GPU (the renderer is null or broken), or for a picture that cannot be decoded or uploaded (logged once, not tried again),
/// <see cref="Get"/> gives <see cref="IconPicture.None"/> and the panels draw their text alone.
/// </para>
/// </summary>
public sealed class EditorIcons : IDisposable
{
    private readonly Func<IThumbnailGpu?> _gpu;
    private readonly Dictionary<(IconId Icon, int Size), IThumbnailTexture?> _textures = [];
    private bool _disposed;

    /// <summary>Icons that are uploaded through <paramref name="gpu"/>, asked for each time one is needed (the renderer is made when it is first used and may never exist).</summary>
    public EditorIcons(Func<IThumbnailGpu?> gpu)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        _gpu = gpu;
    }

    /// <summary>How many pictures are on the GPU.</summary>
    public int Loaded
    {
        get
        {
            int count = 0;
            foreach (IThumbnailTexture? texture in _textures.Values)
            {
                count += texture is null ? 0 : 1;
            }

            return count;
        }
    }

    /// <summary>The icon of the kind of file <paramref name="kind"/> (see <see cref="IconCatalog.ForKind"/>).</summary>
    public static IconId ForKind(BrowserIcon kind) => IconCatalog.ForKind(kind);

    /// <summary>The icon of a file with <paramref name="format"/>, the generic one when it is null (see <see cref="IconCatalog.ForFormat"/>).</summary>
    public static IconId ForFormat(AssetFormat? format) => IconCatalog.ForFormat(format);

    /// <summary>The icon of a row of the asset browser (see <see cref="IconCatalog.ForEntry"/>).</summary>
    public static IconId ForEntry(BrowserEntry row) => IconCatalog.ForEntry(row);

    /// <summary>
    /// The picture of <paramref name="id"/> to draw <paramref name="pixels"/> pixels on the screen (the size in points times the display's density): the smallest one that is not smaller than that, or the biggest.
    /// Uploads it when it is the first time.
    /// </summary>
    /// <returns>The picture, or <see cref="IconPicture.None"/> when there is none to draw.</returns>
    public IconPicture Get(IconId id, float pixels)
    {
        if (_disposed)
        {
            return IconPicture.None;
        }

        IconEntry entry = IconCatalog.Entry(id);
        int size = IconCatalog.PickSize(entry.Set, pixels);
        if (_textures.TryGetValue((id, size), out IThumbnailTexture? known))
        {
            return known is null ? IconPicture.None : new IconPicture(known.Index, size);
        }

        IThumbnailGpu? gpu = _gpu();
        if (gpu is not { IsUsable: true })
        {
            return IconPicture.None; // no renderer (yet, or any more): ask again next time
        }

        IThumbnailTexture? texture = null;
        try
        {
            texture = gpu.Upload(IconCatalog.Load(entry, size));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("Icons", $"The icon {id} at {size} px could not be loaded: {e.Message}");
        }

        _textures[(id, size)] = texture; // a failure is remembered as null: it is not tried (and not logged) again
        return texture is null ? IconPicture.None : new IconPicture(texture.Index, size);
    }

    /// <summary>The picture of <paramref name="id"/> for an icon <paramref name="points"/> points high on a display with <paramref name="density"/> pixels to the point.</summary>
    public IconPicture Get(IconId id, float points, float density) => Get(id, points * (density > 0f ? density : 1f));

    /// <summary>Frees every texture, after the GPU has finished the frames that drew them. A second call does nothing.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Loaded > 0)
        {
            _gpu()?.WaitIdle(); // every frame that sampled an icon is finished before its texture goes
        }

        foreach (IThumbnailTexture? texture in _textures.Values)
        {
            texture?.Dispose();
        }

        _textures.Clear();
    }
}
