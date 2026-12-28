using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Editor.Assets;
using Weft.Editor.Thumbnails;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What needs no window, no GPU and no project to test: which assets have thumbnails, the downscaling of images, the camera, the retry delays and the sphere that stands for a material.</summary>
public sealed class ThumbnailPureTests
{
    [Fact]
    public void TheKindOfThumbnailComesFromTheTableOfFormats()
    {
        Assert.Equal(ThumbnailKind.Image, AssetThumbnails.KindOf(AssetFormats.Png));
        Assert.Equal(ThumbnailKind.Image, AssetThumbnails.KindOf(AssetFormats.Jpg));
        Assert.Equal(ThumbnailKind.Image, AssetThumbnails.KindOf(AssetFormats.Jpeg));
        Assert.Equal(ThumbnailKind.Image, AssetThumbnails.KindOf(AssetFormats.Ktx2));
        Assert.Equal(ThumbnailKind.Image, AssetThumbnails.KindOf(AssetFormats.Texture));      // an imported texture, and a model's sub-asset
        Assert.Equal(ThumbnailKind.Model, AssetThumbnails.KindOf(AssetFormats.Glb));
        Assert.Equal(ThumbnailKind.Model, AssetThumbnails.KindOf(AssetFormats.Gltf));
        Assert.Equal(ThumbnailKind.Material, AssetThumbnails.KindOf(AssetFormats.Material));

        foreach (AssetFormat other in new[] { AssetFormats.Scene, AssetFormats.Prefab, AssetFormats.Ttf, AssetFormats.Wav, AssetFormats.Ogg, AssetFormats.Luau, AssetFormats.Slang, AssetFormats.Data, AssetFormats.Pack })
        {
            Assert.Equal(ThumbnailKind.Icon, AssetThumbnails.KindOf(other));
        }

        Assert.Equal(ThumbnailKind.Icon, AssetThumbnails.KindOf((AssetFormat?)null));
    }

    [Fact]
    public void RowsAreSortedByFormatAndFoldersHaveNoThumbnail()
    {
        var folder = new BrowserEntry("res://models", "models", BrowserRowKind.Folder, null, "Folder", BrowserIcon.Folder, 0, true);
        var model = new BrowserEntry("res://models/car.glb", "car.glb", BrowserRowKind.File, AssetFormats.Glb, "glTF binary model", BrowserIcon.Model, 10, true);
        var texture = new BrowserEntry("res://imported/car.glb/0.wtex", "texture/albedo", BrowserRowKind.SubAsset, AssetFormats.Texture, "Imported texture", BrowserIcon.Texture, 10, false, "res://models/car.glb");

        Assert.Equal(ThumbnailKind.Icon, AssetThumbnails.KindOf(folder));
        Assert.Equal(ThumbnailKind.Model, AssetThumbnails.KindOf(model));
        Assert.Equal(ThumbnailKind.Image, AssetThumbnails.KindOf(texture));
    }

    [Theory]
    [InlineData(300, 100, 128, 128, 43)]
    [InlineData(100, 300, 128, 43, 128)]
    [InlineData(64, 32, 128, 64, 32)]       // a small picture is not blown up
    [InlineData(4000, 1, 128, 128, 1)]      // never less than a pixel
    public void AnImageFitsTheSquareByItsLongerSide(int width, int height, int size, int expectedWidth, int expectedHeight) =>
        Assert.Equal((expectedWidth, expectedHeight), ThumbnailBitmap.FitSize(width, height, size));

    [Fact]
    public void TheBoxFilterAveragesWhatEachPixelCoversAndLetsTransparentPixelsNotDarkenTheRest()
    {
        // 4 x 2 -> 2 x 1 at size 2: each result pixel is the mean of a 2 x 2 block.
        byte[] rgba =
        [
            255, 0, 0, 255, 255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 0,
            255, 0, 0, 255, 255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 0,
        ];
        ThumbnailBitmap small = ThumbnailBitmap.Fit(4, 2, rgba, 2);

        Assert.Equal((2, 1), (small.Width, small.Height));
        Assert.Equal([255, 0, 0, 255], small.Rgba[..4]);              // the red block is red
        Assert.Equal([0, 0, 0, 0], small.Rgba[4..]);                  // the empty one is empty

        // Half-transparent: the color is the mean of the colors weighted by alpha, the alpha is the mean alpha.
        byte[] mixed = [255, 0, 0, 255, 0, 0, 0, 0];
        ThumbnailBitmap one = ThumbnailBitmap.Fit(2, 1, mixed, 1);
        Assert.Equal([255, 0, 0, 128], one.Rgba);

        // A picture that already fits is copied, not resampled.
        byte[] source = [1, 2, 3, 4, 5, 6, 7, 8];
        ThumbnailBitmap same = ThumbnailBitmap.Fit(2, 1, source, 128);
        Assert.Equal(source, same.Rgba);
        Assert.NotSame(source, same.Rgba);
    }

    [Fact]
    public void ABitmapNeedsFourBytesAPixel()
    {
        Assert.Throws<ArgumentException>(() => new ThumbnailBitmap(2, 2, new byte[15]));
        Assert.Throws<ArgumentException>(() => ThumbnailBitmap.Fit(2, 2, new byte[3], 2));
        Assert.Throws<ArgumentException>(() => new ThumbnailBitmap(0, 1, []));
    }

    private static TextureData Texture(PixelFormat format, params int[] sides) =>
        new("texture", format, sides[0], sides[0], [.. sides.Select((s, level) => Enumerable.Repeat((byte)(level + 1), s * s * 4).ToArray())], srgb: true, SamplerData.Default);

    [Fact]
    public void AnImageThumbnailReadsTheSmallestMipLevelThatIsStillBigEnough()
    {
        // Levels of 512, 256, 128 and 64 pixels (each filled with its level number + 1): 128 is the smallest that is at least the size asked for.
        ThumbnailBitmap bitmap = ThumbnailBitmap.FromTexture(Texture(PixelFormat.R8G8B8A8Unorm, 512, 256, 128, 64), 128);

        Assert.Equal((128, 128), (bitmap.Width, bitmap.Height));
        Assert.All(bitmap.Rgba, b => Assert.Equal(3, b));

        // With a bigger size asked for the level above is used and made smaller.
        ThumbnailBitmap big = ThumbnailBitmap.FromTexture(Texture(PixelFormat.R8G8B8A8Srgb, 512, 256, 128, 64), 200);
        Assert.Equal((200, 200), (big.Width, big.Height));

        // A picture with no level that big is used whole.
        ThumbnailBitmap tiny = ThumbnailBitmap.FromTexture(Texture(PixelFormat.R8G8B8A8Unorm, 16, 8), 128);
        Assert.Equal((16, 16), (tiny.Width, tiny.Height));
    }

    [Fact]
    public void AnImageThumbnailRefusesPixelsItCannotRead()
    {
        var packed = new TextureData("block", PixelFormat.Bc7UnormBlock, 8, 8, [new byte[64]], srgb: false, SamplerData.Default);

        Assert.Throws<ContentException>(() => ThumbnailBitmap.FromTexture(packed, 128));
    }

    [Fact]
    public void TheCameraSeesTheWholeBoxFromInFrontToTheRightAndAbove()
    {
        Vector3 min = new(-2, 0, -1);
        Vector3 max = new(2, 3, 1);
        ThumbnailView view = ThumbnailFraming.For(min, max);
        Camera camera = view.ToCamera();

        Assert.Equal(new Vector3(0, 1.5f, 0), view.Center);
        Assert.True(view.Position.Z > view.Center.Z && view.Position.X > view.Center.X && view.Position.Y > view.Center.Y);
        Assert.True(Vector3.Distance(view.Position, view.Center) > view.Radius);
        Assert.True(view.Near > 0 && view.Near < Vector3.Distance(view.Position, view.Center) - view.Radius + 1e-3f);
        Assert.True(view.Far > Vector3.Distance(view.Position, view.Center) + view.Radius);

        // Every corner of the box lands inside the picture.
        Matrix4x4 viewProjection = camera.View * camera.Projection(1f);
        foreach (Vector3 corner in new[] { min, max, new Vector3(min.X, max.Y, min.Z), new Vector3(max.X, min.Y, max.Z), new Vector3(min.X, min.Y, max.Z), new Vector3(max.X, max.Y, min.Z) })
        {
            Vector3 relative = corner - view.Position;
            Vector4 clip = Vector4.Transform(new Vector4(relative, 1f), viewProjection);
            Assert.True(clip.W > 0, "in front of the camera");
            Assert.InRange(clip.X / clip.W, -1f, 1f);
            Assert.InRange(clip.Y / clip.W, -1f, 1f);
        }

        // The middle of the box is the middle of the picture.
        Vector4 middle = Vector4.Transform(new Vector4(view.Center - view.Position, 1f), viewProjection);
        Assert.Equal(0f, middle.X / middle.W, 1e-3f);
        Assert.Equal(0f, middle.Y / middle.W, 1e-3f);
    }

    [Fact]
    public void ABallIsFramedByItselfAndNotByTheCornersOfItsBox()
    {
        var center = new Vector3(5f, 0f, 0f);
        var ball = new ModelData
        {
            Name = "ball",
            Meshes = [ProceduralMeshes.Sphere("ball", 1f, 48, 24, 0)],
            Instances = [new MeshInstance(0, Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(5f, 0f, 0f))],
            Materials = [],
            Textures = [],
            Lights = [],
            BoundsMin = center - new Vector3(2f),
            BoundsMax = center + new Vector3(2f),
        };
        ThumbnailView box = ThumbnailFraming.For(ball.BoundsMin, ball.BoundsMax);

        ThumbnailView view = ThumbnailFraming.For(ball, ball.BoundsMin, ball.BoundsMax);
        Assert.Equal(2f, view.Radius, 1e-3f);
        Assert.Equal(center, view.Center);
        Assert.True(Vector3.Distance(view.Position, center) < Vector3.Distance(box.Position, center));
        Assert.True(view.Near < Vector3.Distance(view.Position, center) - 2f);
    }

    [Fact]
    public void ABoxThatIsEmptyFlatOrNotANumberStillGetsASensibleCamera()
    {
        foreach ((Vector3 min, Vector3 max) in new[]
        {
            (Vector3.Zero, Vector3.Zero),                                   // a point
            (new Vector3(0, 0, 0), new Vector3(4, 0, 4)),                   // a plane
            (new Vector3(float.NaN), new Vector3(1)),                       // not a number
            (new Vector3(1), new Vector3(-1)),                              // inverted: nothing in the model
            (new Vector3(float.NegativeInfinity), new Vector3(float.PositiveInfinity)),
        })
        {
            ThumbnailView view = ThumbnailFraming.For(min, max);
            Assert.True(float.IsFinite(view.Position.X) && float.IsFinite(view.Position.Y) && float.IsFinite(view.Position.Z));
            Assert.True(view.Radius >= ThumbnailFraming.MinRadius);
            Assert.True(view.Near > 0 && view.Far > view.Near);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 8)]
    [InlineData(9, 300)]
    [InlineData(1000, 300)]
    public void ARetryWaitsLongerEachTimeUpToAFewMinutes(int failures, double seconds) => Assert.Equal(seconds, ThumbnailRetry.DelayAfter(failures));

    // ---- The sphere of a material ----------------------------------------------------------------------------------------------------------

    private static ResolvedMaterial Resolved(IEnumerable<MaterialParameter> parameters, AlphaMode alpha = AlphaMode.Opaque, bool doubleSided = false, float cutoff = 0.5f) =>
        new(new AssetRef("res://shaders/lit.slang", AssetUid.None), alpha, cutoff, doubleSided, [.. parameters], [], ["res://m.wmat"]);

    private static TextureData SmallTexture(string name) => new(name, PixelFormat.R8G8B8A8Unorm, 4, 4, [new byte[64]], srgb: true, SamplerData.Default);

    [Fact]
    public void AMaterialIsAUnitSphereWithTheValuesOfItsWellKnownNames()
    {
        ResolvedMaterial material = Resolved(
        [
            MaterialParameter.Color("baseColor", new Vector4(0.8f, 0.2f, 0.1f, 1f)),
            MaterialParameter.Float("metallic", 0.7f),
            MaterialParameter.Float("roughness", 0.2f),
            MaterialParameter.Float("normalScale", 1.5f),
            MaterialParameter.Float("occlusionStrength", 0.4f),
            MaterialParameter.Vec3("emissive", new Vector3(0, 0.5f, 1)),
            MaterialParameter.Bool("unlit", true),
            MaterialParameter.Float("somethingOfTheShader", 9f),       // a name only the shader knows: not shown, not an error
        ],
            AlphaMode.Mask, doubleSided: true, cutoff: 0.3f);

        ModelData model = MaterialPreviewModel.Build(material, "paint.wmat", new Dictionary<string, TextureData>());
        MaterialData surface = Assert.Single(model.Materials);
        MeshData sphere = Assert.Single(model.Meshes);

        Assert.Equal(new Vector4(0.8f, 0.2f, 0.1f, 1f), surface.BaseColorFactor);
        Assert.Equal(0.7f, surface.MetallicFactor);
        Assert.Equal(0.2f, surface.RoughnessFactor);
        Assert.Equal(1.5f, surface.NormalScale);
        Assert.Equal(0.4f, surface.OcclusionStrength);
        Assert.Equal(new Vector3(0, 0.5f, 1), surface.EmissiveFactor);
        Assert.True(surface.Unlit);
        Assert.Equal(AlphaMode.Mask, surface.AlphaMode);
        Assert.Equal(0.3f, surface.AlphaCutoff);
        Assert.True(surface.DoubleSided);
        Assert.Equal(0, sphere.MaterialIndex);
        Assert.Equal(new Vector3(-MaterialPreviewModel.Radius), model.BoundsMin);
        Assert.Equal(new Vector3(MaterialPreviewModel.Radius), model.BoundsMax);
        Assert.Single(model.Instances);
        Assert.Empty(model.Textures);
        Assert.Null(surface.BaseColorTexture);
    }

    [Fact]
    public void AMaterialThatSaysLittleIsNeutral()
    {
        ModelData model = MaterialPreviewModel.Build(Resolved([]), "empty.wmat", new Dictionary<string, TextureData>());
        MaterialData surface = model.Materials[0];

        Assert.Equal(Vector4.One, surface.BaseColorFactor);
        Assert.Equal(0f, surface.MetallicFactor);                      // not the glTF default of fully metallic: a neutral preview
        Assert.Equal(0.5f, surface.RoughnessFactor);
        Assert.Equal(Vector3.Zero, surface.EmissiveFactor);
        Assert.False(surface.Unlit);
        Assert.Equal(AlphaMode.Opaque, surface.AlphaMode);
    }

    [Fact]
    public void AColorAsThreeNumbersAndAParameterOfTheWrongTypeAreRead()
    {
        ModelData three = MaterialPreviewModel.Build(Resolved([MaterialParameter.Vec3("baseColor", new Vector3(0.1f, 0.2f, 0.3f))]), "m", new Dictionary<string, TextureData>());
        Assert.Equal(new Vector4(0.1f, 0.2f, 0.3f, 1f), three.Materials[0].BaseColorFactor);

        ModelData wrong = MaterialPreviewModel.Build(Resolved([MaterialParameter.Bool("baseColor", true), MaterialParameter.Int("metallic", 1), MaterialParameter.Float("roughness", float.NaN)]), "m", new Dictionary<string, TextureData>());
        Assert.Equal(Vector4.One, wrong.Materials[0].BaseColorFactor);   // the document's type is not one a color has: left at the default
        Assert.Equal(0f, wrong.Materials[0].MetallicFactor);
        Assert.Equal(0.5f, wrong.Materials[0].RoughnessFactor);          // not finite: the default
    }

    [Fact]
    public void TheTexturesOfAMaterialAreNumberedInTheOrderTheyAreUsedAndThoseThatDidNotLoadAreLeftOut()
    {
        var textures = new Dictionary<string, TextureData>
        {
            ["normal"] = SmallTexture("n"),
            ["baseColor"] = SmallTexture("b"),
            ["occlusion"] = SmallTexture("o"),
        };
        ModelData model = MaterialPreviewModel.Build(Resolved([]), "m", textures);
        MaterialData surface = model.Materials[0];

        Assert.Equal(3, model.Textures.Count);
        Assert.Equal(0, surface.BaseColorTexture!.Value.Texture);
        Assert.Equal(1, surface.NormalTexture!.Value.Texture);
        Assert.Equal(2, surface.OcclusionTexture!.Value.Texture);
        Assert.Null(surface.EmissiveTexture);
        Assert.Null(surface.MetallicRoughnessTexture);
        Assert.Equal(["b", "n", "o"], model.Textures.Select(t => t.Name));
    }
}
