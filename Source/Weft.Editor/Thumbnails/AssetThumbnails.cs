using Weft.Content.Assets;
using Weft.Editor.Assets;
using Weft.Editor.Icons;

namespace Weft.Editor.Thumbnails;

/// <summary>How the thumbnail of an asset is made.</summary>
public enum ThumbnailKind
{
    /// <summary>No thumbnail: the row is drawn with the picture of its kind (<see cref="AssetThumbnails.IconFor"/>).</summary>
    Icon,

    /// <summary>An image (<c>.png</c>, <c>.jpg</c>, <c>.ktx2</c>, an imported <c>.wtex</c>): its pixels, made smaller, with no renderer.</summary>
    Image,

    /// <summary>A model (<c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>, <c>.obj</c>, <c>.dae</c>): the model drawn by the engine's renderer, from a three-quarter view.</summary>
    Model,

    /// <summary>A material (<c>.wmat</c>): a sphere drawn with the material's values and textures.</summary>
    Material,
}

/// <summary>
/// What a tile of the asset browser draws for an asset: a texture of the thumbnail when there is one, otherwise the icon of the kind of file (<see cref="IsIcon"/>), and when there is no texture of that either (no GPU, a picture
/// that did not load) the placeholder (<see cref="IsPlaceholder"/>), which the panel draws itself.
/// </summary>
/// <param name="Texture">The index of the thumbnail in the bindless heap, to draw with <c>ImGui.Image</c>; 0 for a placeholder (slot 0 of the heap is a white texel, never a thumbnail).</param>
/// <param name="Width">The thumbnail's width in pixels (0 for a placeholder); the tile fits it by its aspect.</param>
/// <param name="Height">The thumbnail's height in pixels (0 for a placeholder).</param>
/// <param name="Icon">The kind of file, whose icon stands in until (and when) there is no thumbnail.</param>
/// <param name="IsIcon">The texture is the icon of the kind of file (<see cref="EditorIcons"/>), not a thumbnail of the asset: the panel draws it as it is, with no ground behind it.</param>
public readonly record struct ThumbnailPicture(uint Texture, int Width, int Height, BrowserIcon Icon, bool IsIcon = false)
{
    /// <summary>There is no texture at all (no thumbnail, and no icon either): the panel draws the plain placeholder.</summary>
    public bool IsPlaceholder => Texture == 0;

    /// <summary>The picture for a row that has no thumbnail.</summary>
    public static ThumbnailPicture Placeholder(BrowserIcon icon) => new(0, 0, 0, icon);
}

/// <summary>Which assets have thumbnails and what stands in for the others.</summary>
public static class AssetThumbnails
{
    /// <summary>
    /// The picture of a kind of file, for rows that have no thumbnail: fonts, sounds, scripts, scenes and the rest, and every row until its thumbnail is ready or when it cannot be made. This is the hook of the icon set:
    /// with <paramref name="icons"/> it is the icon of the kind (<see cref="IconCatalog.ForKind"/>) as a texture, picked for a picture <paramref name="points"/> points high on a display with <paramref name="density"/>
    /// pixels to the point; without it, or when the icon has no texture, it is a placeholder (<see cref="ThumbnailPicture.IsPlaceholder"/>), which the asset browser draws as a plain page.
    /// </summary>
    public static ThumbnailPicture IconFor(BrowserIcon kind, EditorIcons? icons = null, float points = 0f, float density = 1f)
    {
        if (icons is null)
        {
            return ThumbnailPicture.Placeholder(kind);
        }

        IconPicture picture = icons.Get(IconCatalog.ForKind(kind), points, density);
        return picture.IsAvailable ? new ThumbnailPicture(picture.Texture, picture.Size, picture.Size, kind, IsIcon: true) : ThumbnailPicture.Placeholder(kind);
    }

    /// <summary>How the file with <paramref name="format"/> gets its thumbnail, from the table of formats (<see cref="AssetFormats"/>); <see cref="ThumbnailKind.Icon"/> for the files that have none (and for a folder, which has no format).</summary>
    public static ThumbnailKind KindOf(AssetFormat? format)
    {
        if (format is null)
        {
            return ThumbnailKind.Icon;
        }

        if (format == AssetFormats.Png || format == AssetFormats.Jpg || format == AssetFormats.Jpeg || format == AssetFormats.Ktx2 || format == AssetFormats.Texture)
        {
            return ThumbnailKind.Image;
        }

        if (AssetFormats.IsModelSource(format))
        {
            return ThumbnailKind.Model;
        }

        return format == AssetFormats.Material ? ThumbnailKind.Material : ThumbnailKind.Icon;
    }

    /// <summary>How the row gets its thumbnail (a folder has none).</summary>
    public static ThumbnailKind KindOf(BrowserEntry row) => row.IsFolder ? ThumbnailKind.Icon : KindOf(row.Format);
}
