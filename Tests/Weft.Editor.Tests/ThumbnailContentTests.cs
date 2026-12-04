using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Tests;
using Weft.Editor.Thumbnails;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What the thumbnails read from a real project: the keys that say an asset changed, and the data that is loaded for an image, a model and a material. No GPU.</summary>
[Collection("editor")]
public sealed class ThumbnailContentTests
{
    private const string Lit = "res://shaders/lit.slang";

    private static ProjectThumbnailContent ContentOf(ProjectRig rig) => new(rig.Project, TextureCaps.None);

    private static void WritePng(ProjectRig rig, string name, int width, int height, byte red = 200)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgba[i * 4] = red;
            rgba[(i * 4) + 3] = 255;
        }

        string path = Path.Combine(rig.Root, "game", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Png.Encode(width, height, rgba));
    }

    private static string Material(string children, string attributes = "") => $"<Material version=\"1\" shader=\"{Lit}\" {attributes}>{children}</Material>";

    // ---- Images ----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnImageIsMadeToFitAndItsKeyChangesWhenTheFileDoes()
    {
        using var rig = new ProjectRig();
        WritePng(rig, "textures/wide.png", 300, 150);
        ProjectThumbnailContent content = ContentOf(rig);

        ThumbnailRequest request = content.Prepare("res://textures/wide.png", ThumbnailKind.Image)!;
        ThumbnailBitmap bitmap = request.Load().Bitmap!;

        Assert.Equal((128, 64), (bitmap.Width, bitmap.Height));
        Assert.Equal(200, bitmap.Rgba[0]);
        Assert.Equal(255, bitmap.Rgba[3]);
        Assert.Equal(request.Key, content.Prepare("res://textures/wide.png", ThumbnailKind.Image)!.Key);       // looking again changes nothing

        WritePng(rig, "textures/wide.png", 300, 150, red: 10);
        File.SetLastWriteTimeUtc(Path.Combine(rig.Root, "game/textures/wide.png"), DateTime.UtcNow.AddMinutes(5));
        Assert.NotEqual(request.Key, content.Prepare("res://textures/wide.png", ThumbnailKind.Image)!.Key);
    }

    [Fact]
    public void AFileThatIsNotThereHasNoRequestAndOneThatIsNotAnImageFailsWhenLoaded()
    {
        using var rig = new ProjectRig();
        rig.Write("game/textures/broken.png", "this is not a png");
        ProjectThumbnailContent content = ContentOf(rig);

        Assert.Null(content.Prepare("res://textures/none.png", ThumbnailKind.Image));
        Assert.Null(content.Prepare("res://textures/none.png", ThumbnailKind.Material));
        Assert.Null(content.Prepare("res://textures/broken.png", ThumbnailKind.Icon));

        ThumbnailRequest request = content.Prepare("res://textures/broken.png", ThumbnailKind.Image)!;
        Assert.NotNull(request);
        Assert.ThrowsAny<Exception>(() => request.Load());              // the service shows the placeholder, and logs it once
    }

    [Fact]
    public void ANewVersionIsReportedWhenTheProjectSaysFilesChanged()
    {
        using var rig = new ProjectRig();
        ProjectThumbnailContent content = ContentOf(rig);
        int before = content.Version;

        Assert.Equal(before, content.Version);
        rig.Project.NotifyAssetsChanged();

        Assert.NotEqual(before, content.Version);
    }

    [Fact]
    public void TheStampOfAFileChangesWithItsSizeAndItsTimeAndIsNoneForAFileThatIsNotThere()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "one");
        var files = rig.Project.Session.Files!;

        string first = ProjectThumbnailContent.Stamp(files, "res://a.txt");
        rig.Write("game/a.txt", "one more");
        string second = ProjectThumbnailContent.Stamp(files, "res://a.txt");

        Assert.NotEqual(first, second);
        Assert.Equal("none", ProjectThumbnailContent.Stamp(files, "res://missing.txt"));
    }

    // ---- Models ----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AModelIsLoadedFromItsFileWithItsBoundsAndNothingIsPutOnAGpu()
    {
        using var rig = new ProjectRig();
        string path = Path.Combine(rig.Root, "game/models/triangle.gltf");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new GltfBuilder().AddMesh(GltfBuilder.Triangle, [0, 1, 2]).ToBytes());
        ProjectThumbnailContent content = ContentOf(rig);

        ThumbnailRequest request = content.Prepare("res://models/triangle.gltf", ThumbnailKind.Model)!;
        ModelData model = request.Load().Model!;

        Assert.Single(model.Meshes);
        Assert.Equal(Vector3.Zero, model.BoundsMin);
        Assert.Equal(new Vector3(1, 1, 0), model.BoundsMax);
        Assert.NotEqual(request.Key, content.Prepare("res://models/triangle.gltf", ThumbnailKind.Image)!.Key);   // what it is for is part of the key
    }

    [Fact]
    public void AModelThatDoesNotLoadFailsWhenLoadedNotWhenAsked()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/bad.glb", "not a model");
        ProjectThumbnailContent content = ContentOf(rig);

        ThumbnailRequest request = content.Prepare("res://models/bad.glb", ThumbnailKind.Model)!;

        Assert.ThrowsAny<Exception>(() => request.Load());
    }

    [Fact]
    public void TheTexturesOfABigModelAreKeptSmall()
    {
        TextureData big = new("big", Weft.Core.Graphics.PixelFormat.R8G8B8A8Srgb, 2048, 2048, [new byte[2048 * 2048 * 4], new byte[1024 * 1024 * 4], new byte[512 * 512 * 4], new byte[256 * 256 * 4]], srgb: true, SamplerData.Default);
        TextureData single = new("single", Weft.Core.Graphics.PixelFormat.R8G8B8A8Unorm, 1024, 1024, [new byte[1024 * 1024 * 4]], srgb: false, SamplerData.Default);

        TextureData shrunk = ProjectThumbnailContent.Shrink(big);

        Assert.Equal((512, 512), (shrunk.Width, shrunk.Height));
        Assert.Equal(2, shrunk.LevelCount);
        Assert.True(shrunk.Srgb);
        Assert.Equal(512 * 512 * 4, shrunk.Mips[0].Length);
        Assert.Same(single, ProjectThumbnailContent.Shrink(single));       // nothing smaller to fall back to: as it is
    }

    // ---- Materials -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AMaterialIsASphereWithItsValuesAndItsTexturesAndItsKeyFollowsItsParentsAndTextures()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/lit.slang", "// a shader");
        WritePng(rig, "textures/brick.png", 16, 16);
        rig.Write("game/materials/base.wmat", Material("<Float name=\"roughness\" value=\"0.9\"/><Float name=\"metallic\" value=\"0.1\"/>"));
        rig.Write("game/materials/brick.wmat", Material("<Color name=\"baseColor\" value=\"0.8 0.2 0.1 1\"/><Float name=\"roughness\" value=\"0.3\"/><Texture name=\"baseColor\" ref=\"res://textures/brick.png\"/>", "parent=\"res://materials/base.wmat\""));
        ProjectThumbnailContent content = ContentOf(rig);

        ThumbnailRequest request = content.Prepare("res://materials/brick.wmat", ThumbnailKind.Material)!;
        ModelData model = request.Load().Model!;
        MaterialData surface = Assert.Single(model.Materials);

        Assert.Equal(new Vector4(0.8f, 0.2f, 0.1f, 1f), surface.BaseColorFactor);
        Assert.Equal(0.3f, surface.RoughnessFactor);                   // its own
        Assert.Equal(0.1f, surface.MetallicFactor);                    // its parent's
        Assert.NotNull(surface.BaseColorTexture);
        Assert.Single(model.Textures);
        Assert.Equal(16, model.Textures[0].Width);

        // The key moves with the document, with its parent and with a texture it names.
        string key = request.Key;
        Assert.Equal(key, content.Prepare("res://materials/brick.wmat", ThumbnailKind.Material)!.Key);

        rig.Write("game/materials/base.wmat", Material("<Float name=\"roughness\" value=\"0.5\"/><Float name=\"metallic\" value=\"0.1\"/>"));
        File.SetLastWriteTimeUtc(Path.Combine(rig.Root, "game/materials/base.wmat"), DateTime.UtcNow.AddMinutes(5));   // the same length: the time tells (a file system's clock may tick coarsely)
        string afterParent = content.Prepare("res://materials/brick.wmat", ThumbnailKind.Material)!.Key;
        Assert.NotEqual(key, afterParent);

        WritePng(rig, "textures/brick.png", 32, 32);
        string afterTexture = content.Prepare("res://materials/brick.wmat", ThumbnailKind.Material)!.Key;
        Assert.NotEqual(afterParent, afterTexture);
    }

    [Fact]
    public void ATextureThatDoesNotLoadIsLeftOutOfTheSphereAndADocumentThatDoesNotReadSaysWhyWhenLoaded()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/lit.slang", "// a shader");
        rig.Write("game/textures/bad.png", "not an image");
        rig.Write("game/materials/m.wmat", Material("<Texture name=\"baseColor\" ref=\"res://textures/bad.png\"/><Texture name=\"normal\" ref=\"res://textures/gone.png\"/>"));
        rig.Write("game/materials/broken.wmat", "<Material version=\"1\"");
        rig.Write("game/materials/orphan.wmat", Material("", "parent=\"res://materials/nowhere.wmat\""));
        ProjectThumbnailContent content = ContentOf(rig);

        ModelData model = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Load().Model!;
        Assert.Empty(model.Textures);
        Assert.Null(model.Materials[0].BaseColorTexture);

        ContentException broken = Assert.Throws<ContentException>(() => content.Prepare("res://materials/broken.wmat", ThumbnailKind.Material)!.Load());
        Assert.Contains("broken.wmat", broken.Message, StringComparison.Ordinal);
        ContentException orphan = Assert.Throws<ContentException>(() => content.Prepare("res://materials/orphan.wmat", ThumbnailKind.Material)!.Load());
        Assert.Contains("nowhere.wmat", orphan.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheKeysOfDifferentKindsOfAssetsNeverCollide()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/lit.slang", "// a shader");
        rig.Write("game/materials/m.wmat", Material(""));
        WritePng(rig, "textures/a.png", 4, 4);
        ProjectThumbnailContent content = ContentOf(rig);

        string[] keys =
        [
            content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Key,
            content.Prepare("res://textures/a.png", ThumbnailKind.Image)!.Key,
            content.Prepare("res://textures/a.png", ThumbnailKind.Model)!.Key,
        ];

        Assert.Equal(keys.Length, keys.Distinct().Count());
    }
}
