using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Environments;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Textures;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Radiance pictures imported to cube maps: the reader, which way the cube faces, the artifact, and what a damaged or huge file gets.</summary>
public class EnvironmentImportTests
{
    private static bool Close(Vector3 expected, Vector3 actual, float tolerance = 0.02f) => Vector3.Distance(expected, actual) <= tolerance * Math.Max(1f, expected.Length());

    // A picture that is a different colour in each of the six directions: what the face ahead of an axis must show.
    private static Vector3 ByAxis(Vector3 d)
    {
        float x = MathF.Abs(d.X), y = MathF.Abs(d.Y), z = MathF.Abs(d.Z);
        if (x >= y && x >= z)
        {
            return d.X > 0 ? new Vector3(8f, 0f, 0f) : new Vector3(0f, 4f, 0f);
        }

        if (y >= z)
        {
            return d.Y > 0 ? new Vector3(0f, 0f, 2f) : new Vector3(1f, 1f, 0f);
        }

        return d.Z > 0 ? new Vector3(0f, 0.5f, 0.5f) : new Vector3(0.25f, 0f, 0.25f);
    }

    private static Vector3 AtPixel(int x, int y, int width, int height) => ByAxis(CubeMap.EquirectangularDirection((x + 0.5f) / width, (y + 0.5f) / height));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePictureReadsBackAsItWasWritten(bool runLength)
    {
        // Values a shared exponent holds exactly, in runs and in literals.
        static Vector3 Colour(int x, int y) => (x / 5 + y) % 2 == 0 ? new Vector3(x % 4 + 1, 2f, 0.5f) : new Vector3(1000f, 0f, 8f);
        HdrImage image = RadianceHdr.Read("test.hdr", HdrBytes.Picture(32, 6, Colour, runLength));

        Assert.Equal((32, 6), (image.Width, image.Height));
        for (int y = 0; y < 6; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                Assert.True(Close(Colour(x, y), image.Pixel(x, y), 0.01f), $"{x},{y}: {image.Pixel(x, y)}");
            }
        }
    }

    [Fact]
    public void APictureWhoseRowsGoUpIsTurnedOver()
    {
        byte[] down = HdrBytes.Picture(8, 4, (_, y) => new Vector3(y + 1, 0, 0));
        string text = Encoding.Latin1.GetString(down).Replace("-Y 4 +X 8", "+Y 4 +X 8", StringComparison.Ordinal);
        HdrImage image = RadianceHdr.Read("test.hdr", Encoding.Latin1.GetBytes(text));

        Assert.True(Close(new Vector3(4, 0, 0), image.Pixel(0, 0)));
        Assert.True(Close(new Vector3(1, 0, 0), image.Pixel(0, 3)));
    }

    [Fact]
    public void EveryFaceOfTheCubeLooksTheWayItsAxisPoints()
    {
        const int Width = 256, Height = 128;
        EnvironmentData environment = EnvironmentData.FromEquirectangular(RadianceHdr.Read("test.hdr", HdrBytes.Picture(Width, Height, (x, y) => AtPixel(x, y, Width, Height))));

        Assert.Equal(64, environment.Size);
        Assert.Equal(7, environment.MipCount);
        for (int face = 0; face < CubeMap.Faces; face++)
        {
            int centre = environment.Size / 2;
            Vector3 expected = ByAxis(CubeMap.TexelDirection(face, centre, centre, environment.Size));
            Assert.True(Close(expected, environment.Texel(0, face, centre, centre)), $"face {face}: {environment.Texel(0, face, centre, centre)} and not {expected}");

            // Near the edges too, which would catch a face that is mirrored or turned.
            foreach ((int x, int y) in new[] { (4, 32), (59, 32), (32, 4), (32, 59) })
            {
                Vector3 want = ByAxis(CubeMap.TexelDirection(face, x, y, environment.Size));
                Assert.True(Close(want, environment.Texel(0, face, x, y)), $"face {face} at {x},{y}");
            }
        }
    }

    [Fact]
    public void DirectionsAndTheEquirectangularPictureAgree()
    {
        Assert.Equal(new Vector2(0.5f, 0.5f), CubeMap.EquirectangularUv(-Vector3.UnitZ)); // ahead is the middle
        Assert.Equal(0.75f, CubeMap.EquirectangularUv(Vector3.UnitX).X, 1e-6f); // the right is to the right
        Assert.Equal(0f, CubeMap.EquirectangularUv(Vector3.UnitY).Y, 1e-3f); // up is the top row
        foreach (Vector3 d in new[] { new Vector3(1, 2, 3), new Vector3(-3, 0.5f, -1), new Vector3(0.2f, -1, 0.1f) })
        {
            Vector2 uv = CubeMap.EquirectangularUv(d);
            Assert.True(Vector3.Distance(Vector3.Normalize(d), CubeMap.EquirectangularDirection(uv.X, uv.Y)) < 1e-3f);
        }
    }

    [Fact]
    public void TheSolidAnglesOfTheTexelsAreTheWholeSphere()
    {
        double total = 0;
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                total += CubeMap.TexelSolidAngle(x, y, 16);
            }
        }

        Assert.Equal(4 * Math.PI, total * CubeMap.Faces, 1e-4);
    }

    [Fact]
    public void ASmallBrightSunKeepsItsLight()
    {
        // One texel of 4096 in a dark picture: the cube map's total light is the picture's.
        const int Width = 128, Height = 64;
        EnvironmentData environment = EnvironmentData.FromEquirectangular(
            RadianceHdr.Read("sun.hdr", HdrBytes.Picture(Width, Height, (x, y) => x is >= 62 and < 66 && y is >= 30 and < 34 ? new Vector3(1000f) : Vector3.Zero)));

        double light = 0;
        for (int face = 0; face < CubeMap.Faces; face++)
        {
            for (int y = 0; y < environment.Size; y++)
            {
                for (int x = 0; x < environment.Size; x++)
                {
                    light += environment.Texel(0, face, x, y).X * CubeMap.TexelSolidAngle(x, y, environment.Size);
                }
            }
        }

        double solidAngle = 4 * (2 * Math.PI / Width) * (4 * (Math.PI / Height)); // 4 by 4 pixels at the equator
        Assert.Equal(1000 * solidAngle, light, 1000 * solidAngle * 0.1);
    }

    [Theory]
    [InlineData(16, 16)]
    [InlineData(1024, 256)]
    [InlineData(2048, 512)]
    [InlineData(4096, 1024)]
    [InlineData(8192, 1024)]
    [InlineData(3000, 1024)]
    [InlineData(1400, 256)]
    public void AFaceIsAboutAQuarterOfThePicturesWidth(int width, int size) => Assert.Equal(size, EnvironmentData.SizeFor(width));

    [Fact]
    public void AnImportedPictureIsAWtexCubeMapThatTheLoaderReads()
    {
        using var folder = new TempFolder();
        string root = Path.Combine(folder.Root, "game");
        Directory.CreateDirectory(Path.Combine(root, "skies"));
        File.WriteAllBytes(Path.Combine(root, "skies", "studio.hdr"), HdrBytes.Picture(64, 32, (_, _) => new Vector3(3f, 2f, 1f)));
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(root, writable: true));

        ImportReport report = new AssetImporter(files).Run();

        Assert.True(report.Success, string.Join("; ", report.Failed.Select(f => f.Message)));
        byte[] artifact = File.ReadAllBytes(Path.Combine(root, "imported", "skies", "studio.hdr.wtex"));
        WtexInfo info = WtexFile.Read(artifact, "studio").Info;
        Assert.Equal((16, 6, 5, WtexPayload.Rgba16f), (info.Width, info.Faces, info.MipCount, info.Payload));
        Assert.Equal(WtexTraits.Cube | WtexTraits.Hdr, info.Flags);
        Assert.True(File.Exists(Path.Combine(root, "skies", "studio.hdr.wimp")));

        var content = new ContentLoader(files);
        EnvironmentData environment = content.LoadEnvironment("res://skies/studio.hdr");
        Assert.Equal(16, environment.Size);
        for (int level = 0; level < environment.MipCount; level++)
        {
            Assert.True(Close(new Vector3(3f, 2f, 1f), environment.Texel(level, 3, 0, 0)));
        }

        // Importing again does nothing.
        Assert.Empty(new AssetImporter(files).Run().Imported);
    }

    [Fact]
    public void ACookedPackHoldsTheCubeMapAsItWasImportedAndNotThePicture()
    {
        using var folder = new TempFolder();
        string root = Path.Combine(folder.Root, "game");
        Directory.CreateDirectory(Path.Combine(root, "skies"));
        File.WriteAllBytes(Path.Combine(root, "skies", "studio.hdr"), HdrBytes.Picture(64, 32, (_, _) => new Vector3(3f, 2f, 1f)));

        // Even settings that name a world texture do not make a cube map one that is transcoded.
        File.WriteAllText(Path.Combine(root, "skies", "studio.hdr.wimp"), "<Import group=\"world\"/>");
        var project = new VirtualFileSystem();
        project.Mount("res://", new DirectorySource(root, writable: true));
        Assert.True(new AssetImporter(project).Run().Success);
        string output = Path.Combine(folder.Root, "cooked.wpak");

        GamePacker.Pack(new PackRequest { Folder = root, Output = output, Cooked = true });

        using PackSource pack = PackSource.Open(output);
        Assert.Equal(File.ReadAllBytes(Path.Combine(root, "imported", "skies", "studio.hdr.wtex")), pack.ReadAllBytes("imported/skies/studio.hdr.wtex"));
        var shipped = new VirtualFileSystem();
        shipped.Mount("res://", pack);
        Assert.False(shipped.FileExists("res://skies/studio.hdr"));
        Assert.True(Close(new Vector3(3f, 2f, 1f), new ContentLoader(shipped).LoadEnvironment("res://skies/studio.hdr").Texel(0, 2, 5, 5)));
    }

    [Fact]
    public void APictureThatWasNotImportedIsStillAnEnvironment()
    {
        using var folder = new TempFolder();
        File.WriteAllBytes(Path.Combine(folder.Root, "a.hdr"), HdrBytes.Picture(64, 32, (_, _) => Vector3.One));
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));

        Assert.Equal(16, new ContentLoader(files).LoadEnvironment("res://a.hdr").Size);
    }

    [Fact]
    public void ADamagedPictureFailsItsOwnImportAndMakesNothing()
    {
        using var folder = new TempFolder();
        byte[] picture = HdrBytes.Picture(64, 32, (x, y) => new Vector3(x, y, 1));
        File.WriteAllBytes(Path.Combine(folder.Root, "cut.hdr"), picture[..(picture.Length / 2)]);
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));

        ImportReport report = new AssetImporter(files).Run();

        (string source, string message) = Assert.Single(report.Failed);
        Assert.Equal("cut.hdr", source);
        Assert.Contains("cut short", message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(folder.Root, "imported", "cut.hdr.wtex")));
    }

    [Theory]
    [InlineData("-Y 100000 +X 100000")]
    [InlineData("-Y 8192 +X 16384")] // each side is allowed, together they are not
    [InlineData("-Y 8193 +X 16")]
    [InlineData("-Y 16 +X 16385")]
    [InlineData("-Y 0 +X 16")]
    [InlineData("-Y 2147483647 +X 2147483647")]
    public void AHugePictureIsRefusedByItsSizeLine(string sizeLine)
    {
        byte[] bytes = [.. HdrBytes.Header(0, 0, sizeLine), 2, 2, 0, 16];
        long before = GC.GetAllocatedBytesForCurrentThread();

        ContentException e = Assert.Throws<ContentException>(() => RadianceHdr.Read("huge.hdr", bytes));

        Assert.Contains("pixels", e.Message, StringComparison.Ordinal);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATruncatedPictureIsRefusedBeforeItIsAllocated(bool runLength)
    {
        // A size that is allowed (4096x2048, 32 MiB as RGBE) with a few rows of data.
        byte[] rows = HdrBytes.Picture(4096, 2, (_, _) => new Vector3(1f, 2f, 3f), runLength);
        byte[] bytes = [.. HdrBytes.Header(4096, 2048), .. rows.AsSpan(HdrBytes.Header(4096, 2).Length)];
        long before = GC.GetAllocatedBytesForCurrentThread();

        ContentException e = Assert.Throws<ContentException>(() => RadianceHdr.Read("cut.hdr", bytes));

        Assert.Contains("cut short", e.Message, StringComparison.Ordinal);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20);
    }

    [Fact]
    public void EveryCutOfAPictureIsRefused()
    {
        byte[] picture = HdrBytes.Picture(16, 8, (x, y) => new Vector3(x % 3, y, 1));
        for (int length = 0; length < picture.Length; length++)
        {
            Assert.Throws<ContentException>(() => RadianceHdr.Read("cut.hdr", picture.AsSpan(0, length)));
        }

        RadianceHdr.Read("whole.hdr", picture);
    }

    [Fact]
    public void ThingsThatAreNotPicturesThisReadsAreNamed()
    {
        static string Message(byte[] bytes) => Assert.Throws<ContentException>(() => RadianceHdr.Read("x.hdr", bytes)).Message;
        static byte[] Text(string text) => Encoding.ASCII.GetBytes(text);

        Assert.Contains("#?RADIANCE", Message(Text("P6\n1 1\n255\n")), StringComparison.Ordinal);
        Assert.Contains("32-bit_rle_rgbe", Message(Text("#?RADIANCE\nFORMAT=32-bit_rle_xyze\n\n-Y 1 +X 1\nabcd")), StringComparison.Ordinal);
        Assert.Contains("FORMAT", Message(Text("#?RADIANCE\n\n-Y 1 +X 1\nabcd")), StringComparison.Ordinal);
        Assert.Contains("size line", Message(Text("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n+X 1 -Y 1\nabcd")), StringComparison.Ordinal);
        Assert.Contains("header", Message([.. Text("#?RADIANCE\n#"), .. new byte[RadianceHdr.MaxHeaderBytes]]), StringComparison.Ordinal);
        Assert.Contains("old run-length", Message([.. HdrBytes.Header(2, 1), 10, 10, 10, 128, 1, 1, 1, 1]), StringComparison.Ordinal);

        // A run longer than the row, and a run of nothing.
        Assert.Contains("does not fit", Message([.. HdrBytes.Header(8, 1), 2, 2, 0, 8, 128 + 9, 5]), StringComparison.Ordinal);
        Assert.Contains("does not fit", Message([.. HdrBytes.Header(8, 1), 2, 2, 0, 8, 0, 5]), StringComparison.Ordinal);
    }

    [Fact]
    public void ATextureThatIsNotAnEnvironmentIsRefused()
    {
        var info = new WtexInfo { Width = 4, Height = 4, MipCount = 1, Payload = WtexPayload.Rgba8 };
        byte[] flat = WtexFile.Write(info, [new byte[64]]);
        Assert.Contains("not an environment map", Assert.Throws<ContentException>(() => EnvironmentData.FromWtex("flat.wtex", flat)).Message, StringComparison.Ordinal);

        var noMips = new WtexInfo { Width = 4, Height = 4, Faces = 6, MipCount = 1, Payload = WtexPayload.Rgba16f, Flags = WtexTraits.Cube | WtexTraits.Hdr };
        byte[] cube = WtexFile.Write(noMips, [new byte[4 * 4 * 6 * 8]]);
        Assert.Contains("whole chain", Assert.Throws<ContentException>(() => EnvironmentData.FromWtex("cube.wtex", cube)).Message, StringComparison.Ordinal);
    }
}
