using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Editor.Thumbnails;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The editor's icon set without a window: the table, the mapping from file kinds, the embedded pictures, and the GPU side against a fake renderer.</summary>
public class EditorIconsTests
{
    // ---- The table ----

    [Fact]
    public void EveryIconHasOneRowAndNoNameIsUsedTwice()
    {
        IReadOnlyList<IconEntry> all = IconCatalog.All;

        Assert.Equal(Enum.GetValues<IconId>().Length, all.Count);
        Assert.Equal(Enum.GetValues<IconId>().OrderBy(i => i), all.Select(e => e.Id).OrderBy(i => i));
        Assert.Equal(all.Count, all.Select(e => e.Id).Distinct().Count());
        Assert.Equal(all.Count, all.Select(e => e.Name).Distinct().Count());
        Assert.Equal(all.Count, all.Select(e => IconCatalog.ResourceName(e, 16)).Distinct().Count());
        Assert.All(all, e => Assert.Same(e, IconCatalog.Entry(e.Id)));
    }

    [Fact]
    public void AnIconIsNamedAsItsFilesAre()
    {
        Assert.All(IconCatalog.All, entry => Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", entry.Name));
    }

    [Fact]
    public void EveryColorOfAKindIsItsOwnAndPlainHasNone()
    {
        foreach (bool light in new[] { false, true })
        {
            IconColor[] kinds = [.. Enum.GetValues<IconColor>().Where(c => c != IconColor.Plain)];

            Assert.Equal(0u, IconCatalog.ColorOf(IconColor.Plain, light));
            Assert.All(kinds, kind => Assert.Equal(0xFFu, IconCatalog.ColorOf(kind, light) >> 24));
            Assert.Equal(kinds.Length, kinds.Select(kind => IconCatalog.ColorOf(kind, light)).Distinct().Count());
        }
    }

    // ---- The embedded pictures ----

    [Fact]
    public void EveryPictureIsEmbeddedAndDecodesAsASquareOfItsSize()
    {
        foreach (IconEntry entry in IconCatalog.All)
        {
            foreach (int size in IconCatalog.SizesOf(entry))
            {
                ThumbnailBitmap bitmap = IconCatalog.Load(entry, size);

                Assert.Equal(size, bitmap.Width);
                Assert.Equal(size, bitmap.Height);
                Assert.Equal(size * size * 4, bitmap.Rgba.Length);
                int visible = Enumerable.Range(0, size * size).Count(i => bitmap.Rgba[(i * 4) + 3] > 0);
                Assert.True(visible > 0, $"{IconCatalog.ResourceName(entry, size)} is empty.");
                int opaque = Enumerable.Range(0, size * size).Count(i => bitmap.Rgba[(i * 4) + 3] == 255);
                Assert.True(opaque < size * size, $"{IconCatalog.ResourceName(entry, size)} fills the whole square: an icon has a transparent background.");
            }
        }
    }

    [Fact]
    public void NoPictureIsEmbeddedThatTheTableDoesNotName()
    {
        string[] embedded = [.. typeof(IconCatalog).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("EditorIcons/", StringComparison.Ordinal))];
        string[] expected = [.. IconCatalog.All.SelectMany(e => IconCatalog.SizesOf(e).Select(size => IconCatalog.ResourceName(e, size)))];

        Assert.Equal(expected.Order(StringComparer.Ordinal), embedded.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryPictureIsWhiteSoThatTheEditorCanTintIt()
    {
        foreach (IconEntry entry in IconCatalog.All)
        {
            byte[] rgba = IconCatalog.Load(entry, 48).Rgba;
            Assert.True(Enumerable.Range(0, 48 * 48).All(i => rgba[(i * 4) + 3] == 0 || (rgba[i * 4] == 255 && rgba[(i * 4) + 1] == 255 && rgba[(i * 4) + 2] == 255)), $"{entry.Name} has a color of its own.");
        }
    }

    // ---- Sizes ----

    [Theory]
    [InlineData(IconId.Delete, 0f, 16)]
    [InlineData(IconId.Delete, 17f, 20)]
    [InlineData(IconId.Delete, 500f, 48)]
    [InlineData(IconId.Scene, 100f, 128)]
    [InlineData(IconId.Scene, float.NaN, 16)]
    public void TheSmallestPictureThatIsNotSmallerIsPicked(IconId icon, float pixels, int expected)
    {
        Assert.Equal(expected, IconCatalog.PickSize(IconCatalog.Entry(icon), pixels));
    }

    // ---- File kinds to icons ----

    [Fact]
    public void EveryKindOfFileOfTheBrowserHasAnIconForATile()
    {
        Assert.Equal(Enum.GetValues<BrowserIcon>().OrderBy(k => k), IconCatalog.KnownKinds.OrderBy(k => k));
        foreach (BrowserIcon kind in Enum.GetValues<BrowserIcon>())
        {
            Assert.True(IconCatalog.Entry(IconCatalog.ForKind(kind)).Large, kind.ToString());
        }
    }

    [Fact]
    public void EveryRegisteredFormatHasAnIconForATile()
    {
        Assert.NotEmpty(AssetFormats.All);
        foreach (AssetFormat format in AssetFormats.All)
        {
            IconId icon = EditorIcons.ForFormat(format);

            Assert.True(Enum.IsDefined(icon), format.Label);
            Assert.True(IconCatalog.Entry(icon).Large, format.Label);
        }
    }

    [Fact]
    public void AnUnknownExtensionGetsTheGenericIcon()
    {
        Assert.Equal(IconId.Document, EditorIcons.ForFormat(null));
        Assert.Equal(IconId.Document, IconCatalog.ForPath("res://notes/readme.zzz"));
        Assert.Equal(IconId.Document, IconCatalog.ForPath("res://notes/Makefile"));
        Assert.Equal(IconId.Document, IconCatalog.ForPath("res://.hidden"));
        Assert.Equal(IconId.Texture, IconCatalog.ForPath("res://art/Logo.PNG"));
    }

    [Fact]
    public void ARowOfTheBrowserIsAFolderOrItsFilesKind()
    {
        var folder = new BrowserEntry("res://models", "models", BrowserRowKind.Folder, null, "Folder", BrowserIcon.Folder, 0, true);
        var file = new BrowserEntry("res://a.ogg", "a.ogg", BrowserRowKind.File, AssetFormats.Ogg, "Ogg sound", BrowserIcon.Sound, 10, true);

        Assert.Equal(IconId.Folder, EditorIcons.ForEntry(folder));
        Assert.Equal(IconId.Audio, EditorIcons.ForEntry(file));
    }

    // ---- The GPU side, against a fake renderer ----

    [Fact]
    public void APictureIsUploadedOnceAndFoundAgain()
    {
        var gpu = new FakeThumbnailGpu();
        using var icons = new EditorIcons(() => gpu);

        IconPicture first = icons.Get(IconId.Scene, 60f);
        IconPicture again = icons.Get(IconId.Scene, 60f);

        Assert.True(first.IsAvailable);
        Assert.Equal(64, first.Size);
        Assert.Equal(first, again);
        Assert.Equal(1, gpu.Uploads);
        Assert.Equal(1, icons.Loaded);
    }

    [Fact]
    public void EachSizeOfAnIconIsItsOwnTexture()
    {
        var gpu = new FakeThumbnailGpu();
        using var icons = new EditorIcons(() => gpu);

        IconPicture small = icons.Get(IconId.New, 16f);
        IconPicture big = icons.Get(IconId.New, 30f);
        IconPicture other = icons.Get(IconId.Delete, 16f);

        Assert.Equal(16, small.Size);
        Assert.Equal(32, big.Size);
        Assert.Equal(3, new[] { small.Texture, big.Texture, other.Texture }.Distinct().Count());
        Assert.Equal(3, gpu.Uploads);
    }

    [Fact]
    public void ThePointsAreTimesTheDensityOfTheDisplay()
    {
        var gpu = new FakeThumbnailGpu();
        using var icons = new EditorIcons(() => gpu);

        Assert.Equal(16, icons.Get(IconId.Search, 16f, 1f).Size);
        Assert.Equal(32, icons.Get(IconId.Search, 16f, 2f).Size);
        Assert.Equal(16, icons.Get(IconId.Search, 16f, 0f).Size); // a density that is not positive counts as 1
    }

    [Fact]
    public void WithNoRendererThereIsNoPictureAndNoFailure()
    {
        var gpu = new FakeThumbnailGpu { Usable = false };
        using var none = new EditorIcons(() => null);
        using var broken = new EditorIcons(() => gpu);

        Assert.False(none.Get(IconId.New, 16f).IsAvailable);
        Assert.False(broken.Get(IconId.New, 16f).IsAvailable);
        Assert.Equal(0, gpu.Uploads);

        // The renderer shows up later (it is made when the first thumbnail needs it): the icon is then uploaded, nothing was remembered.
        gpu.Usable = true;
        Assert.True(broken.Get(IconId.New, 16f).IsAvailable);
    }

    [Fact]
    public void AnUploadThatFailsIsNotTriedAgain()
    {
        var gpu = new FakeThumbnailGpu { Fails = () => true };
        using var icons = new EditorIcons(() => gpu);

        Assert.False(icons.Get(IconId.Play, 16f).IsAvailable);
        gpu.Fails = null;
        Assert.False(icons.Get(IconId.Play, 16f).IsAvailable);
        Assert.Equal(0, icons.Loaded);

        // Another picture is not affected.
        Assert.True(icons.Get(IconId.Stop, 16f).IsAvailable);
    }

    [Fact]
    public void DisposeFreesEveryTextureAfterTheGpuIsIdle()
    {
        var gpu = new FakeThumbnailGpu();
        var icons = new EditorIcons(() => gpu);
        _ = icons.Get(IconId.New, 16f);
        _ = icons.Get(IconId.Model, 64f);

        icons.Dispose();
        icons.Dispose();

        Assert.All(gpu.Made, texture => Assert.True(texture.Disposed));
        Assert.Equal(2, gpu.Made.Count);
        Assert.Equal("wait", gpu.Events[0]);
        Assert.False(icons.Get(IconId.New, 16f).IsAvailable);
        Assert.Equal(2, gpu.Uploads);
    }

    [Fact]
    public void TheHookGivesTheIconOfTheKindAsATextureOrThePlaceholder()
    {
        var gpu = new FakeThumbnailGpu();
        using var icons = new EditorIcons(() => gpu);

        ThumbnailPicture picture = AssetThumbnails.IconFor(BrowserIcon.Sound, icons, 100f, 1f);

        Assert.True(picture.IsIcon);
        Assert.False(picture.IsPlaceholder);
        Assert.Equal(BrowserIcon.Sound, picture.Icon);
        Assert.Equal(128, picture.Width);
        Assert.Equal(128, picture.Height);

        // With no icons, or none that can be drawn, it is the placeholder the panel draws itself.
        Assert.Equal(ThumbnailPicture.Placeholder(BrowserIcon.Sound), AssetThumbnails.IconFor(BrowserIcon.Sound));
        using var dark = new EditorIcons(() => null);
        ThumbnailPicture plain = AssetThumbnails.IconFor(BrowserIcon.Sound, dark, 100f, 1f);
        Assert.True(plain.IsPlaceholder);
        Assert.False(plain.IsIcon);
    }
}
