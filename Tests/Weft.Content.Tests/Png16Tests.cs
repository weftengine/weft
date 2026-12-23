using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using Weft.Content.Terrain;
using Xunit;

namespace Weft.Content.Tests;

/// <summary><see cref="Png16"/>: the 16-bit grey PNG that heightmaps are, written and read back, and read from files another encoder made.</summary>
public sealed class Png16Tests
{
    private const int FixtureWidth = 9;
    private const int FixtureHeight = 7;

    // What the fixtures in Fixtures/png16 hold (a script with Python's zlib wrote them, one for each filter type of PNG and one that cycles through all of them).
    private static ushort Expected(int x, int y) => (ushort)((x * 9973) + (y * 4219) + (x * y * 31) + ((x ^ y) * 257));

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "png16", name));

    private static ushort[] Random(int width, int height, int seed)
    {
        var random = new Random(seed);
        ushort[] values = new ushort[width * height];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = (ushort)random.Next(0x10000);
        }

        return values;
    }

    [Theory]
    [InlineData("grey16-filter0.png")]
    [InlineData("grey16-filter1.png")]
    [InlineData("grey16-filter2.png")]
    [InlineData("grey16-filter3.png")]
    [InlineData("grey16-filter4.png")]
    [InlineData("grey16-mixed.png")]
    public void AFileAnotherEncoderMadeIsReadWhateverItsFilter(string name)
    {
        ushort[] values = Png16.Decode(name, Fixture(name), out int width, out int height);

        Assert.Equal((FixtureWidth, FixtureHeight), (width, height));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(Expected(x, y), values[(y * width) + x]);
            }
        }
    }

    [Fact]
    public void TheFixturesAreSixteenBitGreyAndTheEightBitOneIsNot()
    {
        Assert.True(Png16.IsSixteenBitGrey(Fixture("grey16-mixed.png"), out int width, out int height));
        Assert.Equal((FixtureWidth, FixtureHeight), (width, height));
        Assert.False(Png16.IsSixteenBitGrey(Fixture("grey8.png"), out _, out _));
        Assert.False(Png16.IsSixteenBitGrey([1, 2, 3], out _, out _));
        Assert.False(Png16.IsSixteenBitGrey(Weft.Content.Png.Encode(2, 2, new byte[16]), out _, out _));
    }

    [Fact]
    public void ADifferentKindOfPngIsRefusedWithItsName()
    {
        ContentException eight = Assert.Throws<ContentException>(() => Png16.Decode("low.png", Fixture("grey8.png"), out _, out _));
        ContentException interlaced = Assert.Throws<ContentException>(() => Png16.Decode("lace.png", Fixture("grey16-interlaced.png"), out _, out _));
        ContentException colour = Assert.Throws<ContentException>(() => Png16.Decode("col.png", Weft.Content.Png.Encode(2, 2, new byte[16]), out _, out _));

        Assert.Contains("low.png", eight.Message, StringComparison.Ordinal);
        Assert.Contains("lace.png", interlaced.Message, StringComparison.Ordinal);
        Assert.Contains("col.png", colour.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ItWritesBackWhatItReads()
    {
        foreach ((int width, int height) in new[] { (1, 1), (2, 3), (17, 5), (129, 129), (257, 33) })
        {
            ushort[] values = Random(width, height, width * height);

            byte[] file = Png16.Encode(width, height, values);

            Assert.True(Png16.IsSixteenBitGrey(file, out int w, out int h));
            Assert.Equal((width, height), (w, h));
            Assert.Equal(values, Png16.Decode("r.png", file, out _, out _));
        }
    }

    [Fact]
    public void SmoothAndExtremeDataSurviveToo()
    {
        ushort[] ramp = new ushort[257 * 257];
        for (int y = 0; y < 257; y++)
        {
            for (int x = 0; x < 257; x++)
            {
                ramp[(y * 257) + x] = (ushort)Math.Min(65535, (x * 200) + (y * 50));
            }
        }

        ushort[] extremes = [.. Enumerable.Range(0, 64).Select(i => i % 2 == 0 ? ushort.MinValue : ushort.MaxValue)];

        Assert.Equal(ramp, Png16.Decode("ramp.png", Png16.Encode(257, 257, ramp), out _, out _));
        Assert.Equal(extremes, Png16.Decode("ext.png", Png16.Encode(8, 8, extremes), out _, out _));
        Assert.True(Png16.Encode(257, 257, ramp).Length < ramp.Length * 2, "a smooth map compresses");
    }

    [Fact]
    public void TheEncoderIsDeterministic() =>
        Assert.Equal(Png16.Encode(33, 33, Random(33, 33, 5)), Png16.Encode(33, 33, Random(33, 33, 5)));

    [Fact]
    public void TheEncodedFileHasThePngSignatureAndASixteenBitGreyHeader()
    {
        byte[] file = Png16.Encode(4, 4, new ushort[16]);

        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, file[..8]);
        Assert.Equal(16, file[24]);   // bit depth
        Assert.Equal(0, file[25]);    // colour type: grey
    }

    [Fact]
    public void AnEncodedSizeThatDoesNotMatchTheDataIsRefused()
    {
        Assert.Throws<ArgumentException>(() => Png16.Encode(4, 4, new ushort[15]));
        Assert.ThrowsAny<ArgumentException>(() => Png16.Encode(0, 4, []));
    }

    [Fact]
    public void ADamagedFileIsRefusedNotMisread()
    {
        byte[] good = Png16.Encode(16, 16, Random(16, 16, 9));

        foreach (int cut in new[] { 0, 7, 8, 20, 33, good.Length / 2, good.Length - 1 })
        {
            Assert.Throws<ContentException>(() => Png16.Decode("cut.png", good.AsSpan(0, cut), out _, out _));
        }

        byte[] flipped = (byte[])good.Clone();
        flipped[good.Length / 2] ^= 0x55;   // inside the compressed data: the CRC no longer matches
        Assert.Throws<ContentException>(() => Png16.Decode("flip.png", flipped, out _, out _));

        byte[] header = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), 0x7FFFFFFF);   // a width that is enormous
        Assert.Throws<ContentException>(() => Png16.Decode("wide.png", header, out _, out _));
    }

    [Fact]
    public void NothingIsReadFromGarbage()
    {
        var random = new Random(3);
        for (int i = 0; i < 50; i++)
        {
            byte[] junk = new byte[random.Next(1, 200)];
            random.NextBytes(junk);
            Assert.Throws<ContentException>(() => Png16.Decode("junk.png", junk, out _, out _));
        }
    }
}
