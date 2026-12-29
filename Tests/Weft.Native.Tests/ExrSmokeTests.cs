using System;
using System.Collections.Generic;
using System.Text;
using Weft.Native.Exr;
using Xunit;
using ExrApi = Weft.Native.Exr.Exr;

namespace Weft.Native.Tests;

/// <summary>Reads a picture of two pixels that is written here, and something that is no picture, with our API over the OpenEXR library.</summary>
public unsafe class ExrSmokeTests
{
    // An OpenEXR file of 2x1 pixels, no compression: B is a half float, G a whole number, R a float.
    private static byte[] TwoPixels()
    {
        var file = new List<byte> { 0x76, 0x2f, 0x31, 0x01, 2, 0, 0, 0 };
        void Text(string text) => file.AddRange([.. Encoding.ASCII.GetBytes(text), 0]);
        void Ints(params int[] values) => Array.ForEach(values, v => file.AddRange(BitConverter.GetBytes(v)));
        void Floats(params float[] values) => Array.ForEach(values, v => file.AddRange(BitConverter.GetBytes(v)));
        void Channel(string name, int type)
        {
            Text(name);
            Ints(type, 0, 1, 1);
        }

        Text("channels");
        Text("chlist");
        Ints((3 * 18) + 1);
        Channel("B", 1);
        Channel("G", 0);
        Channel("R", 2);
        file.Add(0);
        Text("compression");
        Text("compression");
        Ints(1);
        file.Add(0);
        foreach (string window in new[] { "dataWindow", "displayWindow" })
        {
            Text(window);
            Text("box2i");
            Ints(16, 0, 0, 1, 0);
        }

        Text("lineOrder");
        Text("lineOrder");
        Ints(1);
        file.Add(0);
        Text("pixelAspectRatio");
        Text("float");
        Ints(4);
        Floats(1);
        Text("screenWindowCenter");
        Text("v2f");
        Ints(8);
        Floats(0, 0);
        Text("screenWindowWidth");
        Text("float");
        Ints(4);
        Floats(1);
        file.Add(0);

        file.AddRange(BitConverter.GetBytes((long)file.Count + 8)); // where the one row starts
        Ints(0, 2 * (2 + 4 + 4));
        file.AddRange([.. BitConverter.GetBytes((Half)0.5f), .. BitConverter.GetBytes(Half.Epsilon)]);
        Ints(3, 70_000);
        Floats(-1.5f, float.PositiveInfinity);
        return [.. file];
    }

    [Fact]
    public void ThePixelsOfAPictureAreRead()
    {
        NativeRequirements.Require(typeof(ExrApi).Assembly, "exr");
        fixed (byte* bytes = TwoPixels())
        {
            int error = 1;
            ExFile* file = ExrApi.Open(bytes, (nuint)TwoPixels().Length, &error);
            Assert.True(file != null, $"error {error}");
            Assert.Equal(0, error);
            Assert.Equal(1, ExrApi.PartCount(file));

            ExPart part;
            Assert.True(ExrApi.Part(file, 0, &part));
            Assert.Equal((2, 1, 3, ExCompression.None), (part.Data.Width, part.Data.Height, part.ChannelCount, part.Compression));
            Assert.False(part.Deep);
            Assert.False(part.HasChromaticities);
            Assert.False(ExrApi.Part(file, 1, &part));
            ExChannel channel;
            Assert.True(ExrApi.Channel(file, 0, 2, &channel));
            Assert.Equal((byte)'R', *channel.Name);
            Assert.False(ExrApi.Channel(file, 0, 3, &channel));

            float* rgb = stackalloc float[6];
            Assert.Equal(0, ExrApi.Read(file, 0, 2, 1, 0, rgb, 6));
            Assert.Equal([-1.5f, 3f, 0.5f, float.PositiveInfinity, 70_000f, (float)Half.Epsilon], new ReadOnlySpan<float>(rgb, 6).ToArray());

            Assert.NotEqual(0, ExrApi.Read(file, 0, 2, 1, 0, rgb, 5)); // no room
            Assert.NotEqual(0, ExrApi.Read(file, 0, 3, 1, 0, rgb, 6)); // no such channel
            ExrApi.Close(file);
        }
    }

    [Fact]
    public void WhatIsNoPictureIsRefused()
    {
        NativeRequirements.Require(typeof(ExrApi).Assembly, "exr");
        int error = 0;
        fixed (byte* junk = "this is not a picture"u8)
        {
            Assert.True(ExrApi.Open(junk, 21, &error) == null);
        }

        Assert.NotEqual(0, error);
        Assert.True(*ExrApi.ErrorText(error) != 0);
        Assert.True(ExrApi.Open(null, 0, null) == null);
        ExrApi.Close(null); // nothing to close
    }
}
