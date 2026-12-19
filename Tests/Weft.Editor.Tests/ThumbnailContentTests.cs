using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Content.Textures;
using Weft.Content.Tests;
using Weft.Editor.Thumbnails;
using Xunit;
using Weft.Content.Assets;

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
        ThumbnailBitmap bitmap = request.Load(TestContext.Current.CancellationToken).Bitmap!;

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
        Assert.ThrowsAny<Exception>(() => request.Load(TestContext.Current.CancellationToken));              // the service shows the placeholder, and logs it once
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
        ModelData model = request.Load(TestContext.Current.CancellationToken).Model!;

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

        Assert.ThrowsAny<Exception>(() => request.Load(TestContext.Current.CancellationToken));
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
        ModelData model = request.Load(TestContext.Current.CancellationToken).Model!;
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

    /// <summary>A material graph with one texture node that gives the base color.</summary>
    private static string TexturedGraph(string texture)
    {
        GraphNode sample = MaterialGraphRegistry.CreateNode("albedo", "texture.sample");
        sample = sample with { Properties = [.. sample.Properties.Where(p => p.Name != "texture"), GraphProperty.Asset("texture", Weft.Core.Assets.AssetRef.FromPath(texture))] };
        return new GraphDocument
        {
            Format = AssetFormats.VisualShader,
            Nodes = [MaterialGraphRegistry.CreateNode("uv", "input.uv"), sample, MaterialGraphRegistry.CreateNode("out", "output.surface")],
            Links = [new GraphLink("uv", "uv", "albedo", "uv"), new GraphLink("albedo", "rgb", "out", "baseColor")],
        }.ToXml();
    }

    [Fact]
    public void AMaterialWithACustomShaderCarriesItAndItsKeyFollowsTheShaderAndWhatItsGraphReads()
    {
        using var rig = new ProjectRig();
        WritePng(rig, "textures/a.png", 8, 8);
        WritePng(rig, "textures/b.png", 8, 8);
        rig.Write("game/graphs/g.vshd", TexturedGraph("res://textures/a.png"));
        rig.Write("game/materials/m.wmat", "<Material version=\"1\" shader=\"res://graphs/g.vshd\"/>");
        ProjectThumbnailContent content = ContentOf(rig);

        ThumbnailRequest request = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!;
        ThumbnailPayload payload = request.Load(TestContext.Current.CancellationToken);

        MaterialShader shader = Assert.IsType<MaterialShader>(payload.Shader);
        Assert.Contains("evaluateMaterialGraph(", shader.Source);
        Assert.NotNull(payload.Model!.Materials[0].BaseColorTexture);       // the graph's default texture is the sphere's
        Assert.Single(payload.Model.Textures);
        string key = request.Key;
        Assert.Equal(key, content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Key);

        // A texture the graph reads, edited (same name, other time): a new key.
        WritePng(rig, "textures/a.png", 16, 16);
        string afterTexture = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Key;
        Assert.NotEqual(key, afterTexture);

        // The graph names another texture, with the file the same length and the same time: its contents are in the key.
        string graph = Path.Combine(rig.Root, "game/graphs/g.vshd");
        DateTime written = File.GetLastWriteTimeUtc(graph);
        File.WriteAllText(graph, TexturedGraph("res://textures/b.png"));
        File.SetLastWriteTimeUtc(graph, written);
        string afterGraph = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Key;
        Assert.NotEqual(afterTexture, afterGraph);
    }

    [Fact]
    public void ASlangShaderOfAMaterialIsInItsKeyByItsContentsAndAShaderThatDoesNotWorkLeavesThePlainSphere()
    {
        using var rig = new ProjectRig();
        string file = rig.Write("game/shaders/custom.slang", "// one");
        rig.Write("game/materials/m.wmat", "<Material version=\"1\" shader=\"res://shaders/custom.slang\"/>");
        rig.Write("game/graphs/empty.vshd", new GraphDocument { Format = AssetFormats.VisualShader }.ToXml());
        rig.Write("game/materials/broken.wmat", "<Material version=\"1\" shader=\"res://graphs/empty.vshd\"/>");
        ProjectThumbnailContent content = ContentOf(rig);
        ThumbnailRequest request = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!;
        Assert.Equal("// one", request.Load(TestContext.Current.CancellationToken).Shader!.Source);

        DateTime written = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "// two");
        File.SetLastWriteTimeUtc(file, written);
        Assert.NotEqual(request.Key, content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Key);

        ThumbnailPayload plain = content.Prepare("res://materials/broken.wmat", ThumbnailKind.Material)!.Load(TestContext.Current.CancellationToken);
        Assert.Null(plain.Shader);                      // the graph has no output: the sphere is the material without its shader
        Assert.NotNull(plain.Model);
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

        ModelData model = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Load(TestContext.Current.CancellationToken).Model!;
        Assert.Empty(model.Textures);
        Assert.Null(model.Materials[0].BaseColorTexture);

        ContentException broken = Assert.Throws<ContentException>(() => content.Prepare("res://materials/broken.wmat", ThumbnailKind.Material)!.Load(TestContext.Current.CancellationToken));
        Assert.Contains("broken.wmat", broken.Message, StringComparison.Ordinal);
        ContentException orphan = Assert.Throws<ContentException>(() => content.Prepare("res://materials/orphan.wmat", ThumbnailKind.Material)!.Load(TestContext.Current.CancellationToken));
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

    // ---- Review: limits before decoding, keys of documents, sub-assets ----------------------------------------------------------------------

    /// <summary>A real PNG whose header claims <paramref name="width"/> x <paramref name="height"/> pixels: a few hundred bytes that would decode to the gigabytes the header says.</summary>
    private static byte[] HostilePng(int width, int height)
    {
        byte[] png = Png.Encode(8, 8, new byte[8 * 8 * 4]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), (uint)width);     // IHDR: width, height
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), (uint)height);
        return png;
    }

    [Fact]
    public void AnImageThatClaimsTooManyPixelsIsRefusedFromItsHeaderBeforeAnythingIsDecoded()
    {
        using var rig = new ProjectRig();
        string path = Path.Combine(rig.Root, "game/textures/hostile.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, HostilePng(16384, 16384));
        ProjectThumbnailContent content = ContentOf(rig);

        ContentException refused = Assert.Throws<ContentException>(() => content.Prepare("res://textures/hostile.png", ThumbnailKind.Image)!.Load(TestContext.Current.CancellationToken));

        Assert.Contains("more than a thumbnail decodes", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMaterialThatDidNotReadAndIsFixedWithinTheSameTimestampGetsANewKeyAndIsMadeAgain()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/lit.slang", "// a shader");
        string good = Material("");
        string file = rig.Write("game/materials/m.wmat", good.Replace("</Material>", "</Materiel>", StringComparison.Ordinal));   // the same length as the fixed document
        DateTime stamp = File.GetLastWriteTimeUtc(file);
        ProjectThumbnailContent content = ContentOf(rig);
        ThumbnailRequest failed = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!;
        Assert.ThrowsAny<Exception>(() => failed.Load(TestContext.Current.CancellationToken));

        File.WriteAllText(file, good);                      // the very same length and the very same time of last write
        File.SetLastWriteTimeUtc(file, stamp);
        rig.Project.NotifyAssetsChanged();

        ThumbnailRequest fixedRequest = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!;
        Assert.NotEqual(failed.Key, fixedRequest.Key);
        Assert.NotNull(fixedRequest.Load(TestContext.Current.CancellationToken).Model);
    }

    [Fact]
    public void AMaterialWhoseParentWasMissingIsMadeOnceTheParentIsThereThoughItsOwnFileDidNotChange()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/lit.slang", "// a shader");
        rig.Write("game/materials/child.wmat", Material("<Float name=\"roughness\" value=\"0.3\"/>", "parent=\"res://materials/base.wmat\""));
        ProjectThumbnailContent content = ContentOf(rig);
        ThumbnailRequest failed = content.Prepare("res://materials/child.wmat", ThumbnailKind.Material)!;
        Assert.Throws<ContentException>(() => failed.Load(TestContext.Current.CancellationToken));

        rig.Write("game/materials/base.wmat", Material("<Float name=\"metallic\" value=\"0.1\"/>"));
        rig.Project.NotifyAssetsChanged();

        // Either the key moved (the parent is part of it) or the old request, tried again, now succeeds.
        ThumbnailRequest again = content.Prepare("res://materials/child.wmat", ThumbnailKind.Material)!;
        Assert.NotNull(again.Key == failed.Key ? failed.Load(TestContext.Current.CancellationToken).Model : again.Load(TestContext.Current.CancellationToken).Model);
    }

    [Fact]
    public void AMaterialEditedToTheSameLengthWithinTheSameTimestampGetsANewKey()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/lit.slang", "// a shader");
        string file = rig.Write("game/materials/m.wmat", Material("<Float name=\"roughness\" value=\"0.3\"/>"));
        DateTime stamp = File.GetLastWriteTimeUtc(file);
        ProjectThumbnailContent content = ContentOf(rig);
        string before = content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Key;

        File.WriteAllText(file, Material("<Float name=\"roughness\" value=\"0.4\"/>"));
        File.SetLastWriteTimeUtc(file, stamp);
        rig.Project.NotifyAssetsChanged();

        Assert.NotEqual(before, content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Key);
    }

    [Fact]
    public void ASubAssetTextureHasItsOwnKeyAndItsParentsArtifactDoesNotStandInForIt()
    {
        using var rig = new ProjectRig();
        string sub = Path.Combine(rig.Root, "game/imported/models/car.glb/0.wtex");
        Directory.CreateDirectory(Path.GetDirectoryName(sub)!);
        File.WriteAllBytes(sub, [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(rig.Root, "game/imported/models/car.glb.wmdl"), [9, 9, 9]);
        ProjectThumbnailContent content = ContentOf(rig);
        string before = content.Prepare("res://imported/models/car.glb/0.wtex", ThumbnailKind.Image)!.Key;

        File.WriteAllBytes(sub, [1, 2, 3, 4, 5]);          // the parent's artifact is untouched
        rig.Project.NotifyAssetsChanged();

        Assert.NotEqual(before, content.Prepare("res://imported/models/car.glb/0.wtex", ThumbnailKind.Image)!.Key);
    }

    [Fact]
    public void TheHeaderOfAnImageAWtexAndAKtx2FileTellsItsSizeAndOnlyOneOverTheLimitIsRefused()
    {
        byte[] png = Png.Encode(40, 30, new byte[40 * 30 * 4]);
        byte[] wtex = WtexFile.Write(new WtexInfo { Width = 40, Height = 30, MipCount = 1, Payload = WtexPayload.Rgba8, Flags = WtexTraits.Portable }, [new byte[40 * 30 * 4]]);
        byte[] ktx2 = new byte[80];
        Ktx2Loader.Magic.CopyTo(ktx2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ktx2.AsSpan(20), 16384);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ktx2.AsSpan(24), 16384);

        Assert.True(TextureLoader.TryReadSize(png, out int width, out int height));
        Assert.Equal((40, 30), (width, height));
        Assert.True(TextureLoader.TryReadSize(wtex, out width, out height));
        Assert.Equal((40, 30), (width, height));
        Assert.True(TextureLoader.TryReadSize(ktx2, out width, out height));
        Assert.Equal((16384, 16384), (width, height));

        ProjectThumbnailContent.CheckSize("png", png, maxPixels: 1200);                              // exactly the limit: allowed
        Assert.Throws<ContentException>(() => ProjectThumbnailContent.CheckSize("png", png, maxPixels: 1199));
        Assert.Throws<ContentException>(() => ProjectThumbnailContent.CheckSize("wtex", wtex, maxPixels: 1199));
        Assert.Throws<ContentException>(() => ProjectThumbnailContent.CheckSize("ktx2", ktx2, ThumbnailBitmap.MaxSourcePixels));
        ProjectThumbnailContent.CheckSize("junk", [1, 2, 3], maxPixels: 1);                          // a header that does not say is the decoder's to refuse
    }

    [Fact]
    public void ALoadThatWasToldToStopStopsBeforeItReadsAnything()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/lit.slang", "// a shader");
        WritePng(rig, "textures/a.png", 8, 8);
        string model = Path.Combine(rig.Root, "game/models/triangle.gltf");
        Directory.CreateDirectory(Path.GetDirectoryName(model)!);
        File.WriteAllBytes(model, new GltfBuilder().AddMesh(GltfBuilder.Triangle, [0, 1, 2]).ToBytes());
        rig.Write("game/materials/m.wmat", Material("<Texture name=\"baseColor\" ref=\"res://textures/a.png\"/>"));
        ProjectThumbnailContent content = ContentOf(rig);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        Assert.Throws<OperationCanceledException>(() => content.Prepare("res://textures/a.png", ThumbnailKind.Image)!.Load(stop.Token));
        Assert.Throws<OperationCanceledException>(() => content.Prepare("res://models/triangle.gltf", ThumbnailKind.Model)!.Load(stop.Token));
        Assert.Throws<OperationCanceledException>(() => content.Prepare("res://materials/m.wmat", ThumbnailKind.Material)!.Load(stop.Token));
    }

    // A glTF whose buffer is a file of its own (a .bin of the given size), as the model's folder has it.
    private static long WriteSplitModel(ProjectRig rig, int binBytes)
    {
        string text = System.Text.Encoding.UTF8.GetString(new GltfBuilder().AddMesh(GltfBuilder.Triangle, [0, 1, 2]).ToBytes());
        int start = text.IndexOf("data:application/octet-stream;base64,", StringComparison.Ordinal);
        int end = text.IndexOf('"', start);
        byte[] bin = Convert.FromBase64String(text[(start + "data:application/octet-stream;base64,".Length)..end]);
        byte[] padded = new byte[binBytes];
        bin.CopyTo(padded, 0);
        text = string.Concat(text.AsSpan(0, start), "tri.bin", text.AsSpan(end)).Replace($"\"byteLength\":{bin.Length},\"uri\"", $"\"byteLength\":{binBytes},\"uri\"", StringComparison.Ordinal);
        string folder = Path.Combine(rig.Root, "game/models");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "split.gltf"), text);
        File.WriteAllBytes(Path.Combine(folder, "tri.bin"), padded);
        return System.Text.Encoding.UTF8.GetByteCount(text);
    }

    [Fact]
    public void AModelReadsNoFileThatIsOverTheLimitAndNoMoreInAllThanTheTotalLimit()
    {
        using var rig = new ProjectRig();
        long gltf = WriteSplitModel(rig, 100_000);
        VirtualFileSystem files = rig.Project.Session.Files!;
        CancellationToken token = TestContext.Current.CancellationToken;

        Assert.Single(ProjectThumbnailContent.LoadModel(files, [], "res://models/split.gltf", TextureCaps.None, token).Meshes);                      // under every limit
        ContentException one = Assert.Throws<ContentException>(() => ProjectThumbnailContent.LoadModel(files, [], "res://models/split.gltf", TextureCaps.None, token, maxFileBytes: 50_000));
        Assert.Contains("tri.bin", one.Message, StringComparison.Ordinal);                                                                         // the buffer is over the per-file limit: refused by its size, not read
        ContentException all = Assert.Throws<ContentException>(() => ProjectThumbnailContent.LoadModel(files, [], "res://models/split.gltf", TextureCaps.None, token, maxTotalBytes: gltf + 99_999));
        Assert.Contains("tri.bin", all.Message, StringComparison.Ordinal);                                                                         // each file is under the per-file limit, together they are not
        Assert.Single(ProjectThumbnailContent.LoadModel(files, [], "res://models/split.gltf", TextureCaps.None, token, maxTotalBytes: gltf + 100_000).Meshes);   // the total itself is allowed
        Assert.Throws<ContentException>(() => ProjectThumbnailContent.LoadModel(files, [], "res://models/split.gltf", TextureCaps.None, token, maxFileBytes: gltf - 1));   // the model's own file counts
    }

    [Fact]
    public void AModelWithMoreVerticesThanTheLimitIsRefusedWhileItIsReadAndAHostileOneWithoutTheBytesIsRefused()
    {
        using var rig = new ProjectRig();
        string folder = Path.Combine(rig.Root, "game/models");
        Directory.CreateDirectory(folder);
        byte[] triangle = new GltfBuilder().AddMesh(GltfBuilder.Triangle, [0, 1, 2]).ToBytes();
        File.WriteAllBytes(Path.Combine(folder, "triangle.gltf"), triangle);
        string hostile = System.Text.Encoding.UTF8.GetString(triangle).Replace("\"count\":3,\"type\":\"VEC3\"", "\"count\":1073741824,\"type\":\"VEC3\"", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(folder, "hostile.gltf"), hostile);
        VirtualFileSystem files = rig.Project.Session.Files!;
        CancellationToken token = TestContext.Current.CancellationToken;

        Assert.Single(ProjectThumbnailContent.LoadModel(files, [], "res://models/triangle.gltf", TextureCaps.None, token, maxVertices: 3).Meshes);
        ContentException error = Assert.Throws<ContentException>(() => ProjectThumbnailContent.LoadModel(files, [], "res://models/triangle.gltf", TextureCaps.None, token, maxVertices: 2));
        Assert.Contains("over 2 vertices", error.Message, StringComparison.Ordinal);
        Assert.Throws<ContentException>(() => ProjectThumbnailContent.LoadModel(files, [], "res://models/hostile.gltf", TextureCaps.None, token));
    }
}
