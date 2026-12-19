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
    private static readonly string[] s_licences = [IconCatalog.Isc, IconCatalog.MitFeather, IconCatalog.MitMaterial, IconCatalog.ApacheMdi];

    // ---- The table ----

    [Fact]
    public void EveryIconHasOneRowAndNoNameIsUsedTwice()
    {
        IReadOnlyList<IconEntry> all = IconCatalog.All;

        Assert.Equal(Enum.GetValues<IconId>().Length, all.Count);
        Assert.Equal(Enum.GetValues<IconId>().OrderBy(i => i), all.Select(e => e.Id).OrderBy(i => i));
        Assert.Equal(all.Count, all.Select(e => e.Id).Distinct().Count());
        Assert.Equal(all.Count, all.Select(e => (e.Set, e.Name)).Distinct().Count());
        Assert.Equal(all.Count, all.Select(e => IconCatalog.ResourceName(e, 16)).Distinct().Count());
        Assert.All(all, e => Assert.Same(e, IconCatalog.Entry(e.Id)));
    }

    [Fact]
    public void EveryRowSaysWhereItComesFromAndUnderWhichLicence()
    {
        foreach (IconEntry entry in IconCatalog.All)
        {
            Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", entry.Name);
            Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", entry.Upstream);
            Assert.Contains(entry.Licence, s_licences);
            Assert.Equal(entry.Set == IconSet.FileType, entry.Id.ToString().StartsWith("File", StringComparison.Ordinal));

            // The two folders come from Material Design Icons, every other file-type icon from Material Icon Theme; Lucide's are ISC, or MIT where Feather made them.
            bool folder = entry.Id is IconId.FileFolder or IconId.FileFolderOpen;
            Assert.Equal(folder, entry.Licence == IconCatalog.ApacheMdi);
            Assert.Equal(entry.Set == IconSet.FileType && !folder, entry.Licence == IconCatalog.MitMaterial);
            Assert.Equal(entry.Set == IconSet.Interface ? "Lucide" : folder ? "Material Design Icons" : "Material Icon Theme", entry.SetName);
        }
    }

    [Fact]
    public void ALuauScriptHasTheLuauIconAndAFolderIsPlain()
    {
        Assert.Equal("luau", IconCatalog.Entry(IconId.FileScript).Upstream);
        Assert.Equal(IconId.FileScript, IconCatalog.ForPath("res://scripts/main.luau"));
        Assert.Equal("folder", IconCatalog.Entry(IconId.FileFolder).Upstream);
        Assert.Equal("folder-open", IconCatalog.Entry(IconId.FileFolderOpen).Upstream);
    }

    // ---- The embedded pictures ----

    [Fact]
    public void EveryPictureIsEmbeddedAndDecodesAsASquareOfItsSize()
    {
        foreach (IconEntry entry in IconCatalog.All)
        {
            foreach (int size in IconCatalog.SizesOf(entry.Set))
            {
                ThumbnailBitmap bitmap = IconCatalog.Load(entry, size);

                Assert.Equal(size, bitmap.Width);
                Assert.Equal(size, bitmap.Height);
                Assert.Equal(size * size * 4, bitmap.Rgba.Length);
                int visible = Enumerable.Range(0, size * size).Count(i => bitmap.Rgba[(i * 4) + 3] > 0);
                Assert.True(visible > 0, $"{IconCatalog.ResourceName(entry, size)} is empty.");
                Assert.True(visible < size * size, $"{IconCatalog.ResourceName(entry, size)} fills the whole square: an icon has a transparent background.");
            }
        }
    }

    [Fact]
    public void NoPictureIsEmbeddedThatTheTableDoesNotName()
    {
        string[] embedded = [.. typeof(IconCatalog).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("EditorIcons/", StringComparison.Ordinal))];
        string[] expected = [.. IconCatalog.All.SelectMany(e => IconCatalog.SizesOf(e.Set).Select(size => IconCatalog.ResourceName(e, size)))];

        Assert.Equal(expected.Order(StringComparer.Ordinal), embedded.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void InterfaceIconsAreWhiteSoThatTheEditorCanTintThem()
    {
        ThumbnailBitmap bitmap = IconCatalog.Load(IconCatalog.Entry(IconId.Delete), 48);

        for (int i = 0; i < 48 * 48; i++)
        {
            if (bitmap.Rgba[(i * 4) + 3] > 0)
            {
                Assert.Equal(255, bitmap.Rgba[i * 4]);
                Assert.Equal(255, bitmap.Rgba[(i * 4) + 1]);
                Assert.Equal(255, bitmap.Rgba[(i * 4) + 2]);
            }
        }
    }

    [Fact]
    public void ALoadWithTheWrongSizeIsRefused()
    {
        Assert.Throws<System.IO.InvalidDataException>(() => IconCatalog.Load(IconCatalog.Entry(IconId.New), 17));
    }

    // ---- Sizes ----

    [Theory]
    [InlineData(IconSet.Interface, 0f, 16)]
    [InlineData(IconSet.Interface, 16f, 16)]
    [InlineData(IconSet.Interface, 17f, 20)]
    [InlineData(IconSet.Interface, 32f, 32)]
    [InlineData(IconSet.Interface, 33f, 48)]
    [InlineData(IconSet.Interface, 500f, 48)]
    [InlineData(IconSet.FileType, 20f, 24)]
    [InlineData(IconSet.FileType, 100f, 128)]
    [InlineData(IconSet.FileType, 296f, 256)]
    [InlineData(IconSet.FileType, -5f, 16)]
    [InlineData(IconSet.FileType, float.NaN, 16)]
    public void TheSmallestPictureThatIsNotSmallerIsPicked(IconSet set, float pixels, int expected)
    {
        Assert.Equal(expected, IconCatalog.PickSize(set, pixels));
    }

    // ---- File kinds to icons ----

    [Fact]
    public void EveryKindOfFileOfTheBrowserHasAFileTypeIcon()
    {
        Assert.Equal(Enum.GetValues<BrowserIcon>().OrderBy(k => k), IconCatalog.KnownKinds.OrderBy(k => k));
        foreach (BrowserIcon kind in Enum.GetValues<BrowserIcon>())
        {
            Assert.Equal(IconSet.FileType, IconCatalog.Entry(IconCatalog.ForKind(kind)).Set);
        }
    }

    [Fact]
    public void EveryRegisteredFormatResolvesToAFileTypeIcon()
    {
        Assert.NotEmpty(AssetFormats.All);
        foreach (AssetFormat format in AssetFormats.All)
        {
            IconId icon = EditorIcons.ForFormat(format);

            Assert.True(Enum.IsDefined(icon), format.Label);
            Assert.Equal(IconSet.FileType, IconCatalog.Entry(icon).Set);
        }
    }

    [Fact]
    public void TheMappingFollowsTheFormatTable()
    {
        Assert.Equal(IconId.FileScene, EditorIcons.ForFormat(AssetFormats.Scene));
        Assert.Equal(IconId.FilePrefab, EditorIcons.ForFormat(AssetFormats.Prefab));
        Assert.Equal(IconId.FileMaterial, EditorIcons.ForFormat(AssetFormats.Material));
        Assert.Equal(IconId.FileVisualShader, EditorIcons.ForFormat(AssetFormats.VisualShader));
        Assert.Equal(IconId.FileAnimationGraph, EditorIcons.ForFormat(AssetFormats.AnimationGraph));
        Assert.NotEqual(EditorIcons.ForFormat(AssetFormats.VisualShader), EditorIcons.ForFormat(AssetFormats.Slang));
        Assert.Equal(IconId.FileModel, EditorIcons.ForFormat(AssetFormats.Glb));
        Assert.Equal(IconId.FileTexture, EditorIcons.ForFormat(AssetFormats.Png));
        Assert.Equal(IconId.FileTexture, EditorIcons.ForFormat(AssetFormats.Texture));
        Assert.Equal(IconId.FileSound, EditorIcons.ForFormat(AssetFormats.Ogg));
        Assert.Equal(IconId.FileFont, EditorIcons.ForFormat(AssetFormats.Ttf));
        Assert.Equal(IconId.FileShader, EditorIcons.ForFormat(AssetFormats.Slang));
        Assert.Equal(IconId.FileScript, EditorIcons.ForFormat(AssetFormats.Luau));
        Assert.Equal(IconId.FileXml, EditorIcons.ForFormat(AssetFormats.XmlData));
        Assert.Equal(IconId.FileManifest, EditorIcons.ForFormat(AssetFormats.Game));
        Assert.Equal(IconId.FilePack, EditorIcons.ForFormat(AssetFormats.Pack));
        Assert.Equal(IconId.FileImported, EditorIcons.ForFormat(AssetFormats.Model));
    }

    [Fact]
    public void AnUnknownExtensionGetsTheGenericIcon()
    {
        Assert.Equal(IconId.FileDocument, EditorIcons.ForFormat(null));
        Assert.Equal(IconId.FileDocument, IconCatalog.ForPath("res://notes/readme.zzz"));
        Assert.Equal(IconId.FileDocument, IconCatalog.ForPath("res://notes/Makefile"));
        Assert.Equal(IconId.FileDocument, IconCatalog.ForPath("res://.hidden"));
        Assert.Equal(IconId.FileTexture, IconCatalog.ForPath("res://art/Logo.PNG"));
    }

    [Fact]
    public void ARowOfTheBrowserIsAFolderOrItsFilesKind()
    {
        var folder = new BrowserEntry("res://models", "models", BrowserRowKind.Folder, null, "Folder", BrowserIcon.Folder, 0, true);
        var file = new BrowserEntry("res://a.ogg", "a.ogg", BrowserRowKind.File, AssetFormats.Ogg, "Ogg sound", BrowserIcon.Sound, 10, true);

        Assert.Equal(IconId.FileFolder, EditorIcons.ForEntry(folder));
        Assert.Equal(IconId.FileSound, EditorIcons.ForEntry(file));
    }

    // ---- The GPU side, against a fake renderer ----

    [Fact]
    public void APictureIsUploadedOnceAndFoundAgain()
    {
        var gpu = new FakeThumbnailGpu();
        using var icons = new EditorIcons(() => gpu);

        IconPicture first = icons.Get(IconId.FileScene, 60f);
        IconPicture again = icons.Get(IconId.FileScene, 60f);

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
        _ = icons.Get(IconId.FileModel, 64f);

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
