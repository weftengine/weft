using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;
using Weft.Content.Environments;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Textures;
using Weft.Native.Tests;
using Xunit;
using ExrApi = Weft.Native.Exr.Exr;

namespace Weft.Content.Tests;

/// <summary>OpenEXR pictures as environment maps: files of the reference library in every compression, layout and kind of number, and what is refused. <c>Fixtures/Exr/README.md</c> says what each file holds.</summary>
public class OpenExrTests
{
    public OpenExrTests() => NativeRequirements.Require(typeof(ExrApi).Assembly, "exr");

    private static byte[] Bytes(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Exr", name + ".exr"));

    private static HdrImage Picture(string name) => HdrImage.Read(name + ".exr", Bytes(name));

    private static string Refusal(string name, byte[] bytes) => Assert.Throws<ContentException>(() => HdrImage.Read(name, bytes)).Message;

    // (0.5, 0.25, 0.125) of ACES 2065-1 in Rec. 709 with a Bradford adaptation, worked out in double precision elsewhere.
    private static readonly Vector3 s_aces = new(0.928866f, 0.192910f, 0.100111f);

    private static Vector3 Expected(int x, int y) => new(1 + (x / 16f), 1 + (y / 8f), ((x / 8) + (y / 8)) % 2 == 0 ? 0.5f : 20f);

    private static void AssertPicture(HdrImage image, float tolerance = 0f)
    {
        Assert.Equal((64, 32), (image.Width, image.Height));
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                Vector3 off = Vector3.Abs(image.Pixel(x, y) - Expected(x, y)) / Expected(x, y);
                Assert.True(MathF.Max(off.X, MathF.Max(off.Y, off.Z)) <= tolerance, $"{x},{y}: {image.Pixel(x, y)} and not {Expected(x, y)}");
            }
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("rle")]
    [InlineData("zips")]
    [InlineData("zip")]
    [InlineData("piz")]
    [InlineData("pxr24")]
    [InlineData("float")]
    [InlineData("tiled-mipmap")]
    [InlineData("rows-from-below")]
    [InlineData("alpha-and-depth")]
    [InlineData("layers")]
    [InlineData("parts")]
    [InlineData("no-colours")]
    [InlineData("htj2k32")]
    [InlineData("htj2k256")]
    [InlineData("zstd")]
    [InlineData("dwaa", 0.05f)]
    [InlineData("dwab", 0.05f)]
    [InlineData("lj2k", 0.05f)]
    [InlineData("b44", 0.05f)]
    [InlineData("b44a", 0.05f)]
    public void ThePictureIsWhatWasWritten(string name, float tolerance = 0f) => AssertPicture(Picture(name), tolerance);

    [Fact]
    public void WholeNumbersAreRead()
    {
        HdrImage image = Picture("uint");
        Assert.Equal(new Vector3(1, 1, 0), image.Pixel(0, 0));
        Assert.Equal(new Vector3(4, 4, 0), image.Pixel(63, 31));
        Assert.Equal(new Vector3(1, 1, 20), image.Pixel(8, 0));
    }

    [Fact]
    public void ALuminancePictureIsGrey()
    {
        HdrImage image = Picture("grey");
        Assert.Equal(new Vector3(1f), image.Pixel(0, 5));
        Assert.Equal(new Vector3(3f), image.Pixel(32, 31));
    }

    [Fact]
    public void PixelsThatAreAPieceOfThePictureAreWhereTheyBelong()
    {
        HdrImage image = Picture("piece");

        Assert.Equal((80, 40), (image.Width, image.Height));
        for (int y = 0; y < 40; y++)
        {
            for (int x = 0; x < 80; x++)
            {
                (int px, int py) = (x - 10, y + 4);
                Vector3 expected = px is >= 0 and < 64 && py is >= 0 and < 32 ? Expected(px, py) : Vector3.Zero;
                Assert.Equal(expected, image.Pixel(x, y));
            }
        }
    }

    [Fact]
    public void ColoursOfOtherPrimariesAreConvertedAndWhiteStaysWhite()
    {
        HdrImage image = Picture("aces");

        Assert.True(Vector3.Distance(s_aces, image.Pixel(3, 3)) < 2e-4f, image.Pixel(3, 3).ToString());
        Assert.True(Vector3.Distance(new Vector3(0.5f), image.Pixel(40, 3)) < 2e-4f, image.Pixel(40, 3).ToString());
    }

    [Fact]
    public void LightThatDoesNotExistIsBlackAndInfiniteLightIsVeryBright()
    {
        HdrImage image = Picture("not-numbers");

        Assert.Equal(new Vector3(0f, 1f, 1f), image.Pixel(0, 0));
        Assert.Equal(new Vector3(0f, 2f, 2f), image.Pixel(16, 0));
        Assert.Equal(new Vector3(65504f, 3f, 3f), image.Pixel(32, 0));
        Assert.Equal(new Vector3(2f, 4f, 4f), image.Pixel(48, 0));
    }

    [Theory]
    [InlineData("deep", "deep pixels")]
    [InlineData("vectors", "no red, green and blue")]
    public void WhatIsNotReadIsNamed(string name, string what)
    {
        string message = Refusal(name + ".exr", Bytes(name));

        Assert.Contains($"'{name}.exr'", message, StringComparison.Ordinal);
        Assert.Contains(what, message, StringComparison.Ordinal);
    }

    // Changes the four whole numbers of a window in a file's header.
    private static byte[] WithWindow(byte[] bytes, string attribute, int minX, int minY, int maxX, int maxY)
    {
        byte[] name = [.. Encoding.ASCII.GetBytes(attribute + "\0box2i\0"), 16, 0, 0, 0];
        Span<byte> box = bytes.AsSpan(bytes.AsSpan().IndexOf(name) + name.Length);
        foreach (int value in (ReadOnlySpan<int>)[minX, minY, maxX, maxY])
        {
            BinaryPrimitives.WriteInt32LittleEndian(box, value);
            box = box[4..];
        }

        return bytes;
    }

    [Theory]
    [InlineData("dataWindow", 0, 0, 99_999, 99_999)]
    [InlineData("dataWindow", 0, 0, 16_383, 8_191)] // each side is allowed, together they are not
    [InlineData("dataWindow", int.MinValue, 0, int.MaxValue, 31)]
    [InlineData("dataWindow", 5, 5, 0, 0)]
    [InlineData("displayWindow", 0, 0, 99_999, 99_999)]
    [InlineData("displayWindow", 0, 0, 16_384, 1)]
    public void AHugePictureIsRefusedByItsHeader(string window, int minX, int minY, int maxX, int maxY)
    {
        byte[] bytes = WithWindow(Bytes("zip"), window, minX, minY, maxX, maxY);
        long before = GC.GetAllocatedBytesForCurrentThread();

        Refusal("huge.exr", bytes);

        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20);
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("piz")]
    [InlineData("tiled-mipmap")]
    public void ACutPictureIsRefused(string name)
    {
        byte[] bytes = Bytes(name);
        for (int length = 0; length < bytes.Length / 2; length += 1 + (length / 40))
        {
            Refusal("cut.exr", bytes[..length]);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("rle")]
    [InlineData("zip")]
    [InlineData("piz")]
    [InlineData("pxr24")]
    [InlineData("b44")]
    [InlineData("dwaa")]
    [InlineData("dwab")]
    [InlineData("htj2k32")]
    [InlineData("zstd")]
    [InlineData("tiled-mipmap")]
    [InlineData("parts")]
    [InlineData("deep")]
    public void ADamagedPictureIsReadOrRefusedAndNothingElse(string name)
    {
        byte[] good = Bytes(name);
        var random = new Random(41);
        for (int i = 0; i < 300; i++)
        {
            byte[] bytes = [.. good];
            for (int n = random.Next(1, 5); n > 0; n--)
            {
                bytes[random.Next(8, bytes.Length)] = (byte)random.Next(256);
            }

            try
            {
                HdrImage.Read("damaged.exr", bytes);
            }
            catch (ContentException)
            {
                // Refused, which is as good.
            }
        }
    }

    [Fact]
    public void AFileThatIsNoPictureIsRefusedWhateverItsName()
    {
        Assert.Contains("OpenEXR", Refusal("text.exr", Encoding.ASCII.GetBytes("this is not a picture")), StringComparison.Ordinal);
        Assert.Contains("OpenEXR", Refusal("empty.exr", []), StringComparison.Ordinal);

        AssertPicture(HdrImage.Read("renamed.hdr", Bytes("zip"))); // it is read by what it is
    }

    [Fact]
    public void AnExrIsImportedAsAnEnvironmentLikeAnHdr()
    {
        using var folder = new TempFolder();
        File.WriteAllBytes(Path.Combine(folder.Root, "sky.exr"), Bytes("piz"));
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));

        EnvironmentData direct = new ContentLoader(files).LoadEnvironment("res://sky.exr"); // not imported yet
        ImportReport report = new AssetImporter(files).Run();

        Assert.True(report.Success, string.Join("; ", report.Failed));
        WtexInfo info = WtexFile.Read(File.ReadAllBytes(Path.Combine(folder.Root, "imported", "sky.exr.wtex")), "sky").Info;
        Assert.Equal((16, 6, 5, WtexPayload.Rgba16f), (info.Width, info.Faces, info.MipCount, info.Payload));
        EnvironmentData imported = new ContentLoader(files).LoadEnvironment("res://sky.exr");
        Assert.Equal(direct.Texel(0, 2, 5, 5), imported.Texel(0, 2, 5, 5));
        Assert.True(imported.Texel(0, 0, 8, 8).X > 1f);
    }
}
