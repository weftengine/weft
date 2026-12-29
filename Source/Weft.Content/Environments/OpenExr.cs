using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Core.Logging;
using Weft.Native.Exr;

namespace Weft.Content.Environments;

/// <summary>
/// Reads OpenEXR pictures (<c>.exr</c>) with TinyEXR: scanlines or tiles, half floats, floats or whole numbers, without compression or with RLE, ZIP, PIZ, PXR24 or B44. Of a file with several parts or layers, the
/// first that has a red, a green and a blue is read; a file with luminance only (<c>Y</c>) is grey. Not read: DWAA, DWAB, HTJ2K and Zstandard compression, deep pixels, and colours with fewer samples than the picture has pixels.
/// </summary>
/// <remarks>The file is untrusted: the size of the part is checked against the limits of <see cref="RadianceHdr"/> before its pixels are allocated.</remarks>
public static unsafe class OpenExr
{
    // What an infinitely bright pixel becomes: the largest value a half float holds, which is what the cube map stores.
    private const float Brightest = 65504f;

    // CIE x and y of red, green, blue and white, the colours of the engine and of a file that does not say.
    private static readonly float[] s_rec709 = [0.64f, 0.33f, 0.30f, 0.60f, 0.15f, 0.06f, 0.3127f, 0.3290f];

    /// <summary>Whether <paramref name="bytes"/> start like an OpenEXR file.</summary>
    public static bool IsExr(ReadOnlySpan<byte> bytes) => bytes.StartsWith((ReadOnlySpan<byte>)[0x76, 0x2f, 0x31, 0x01]);

    /// <summary>The picture in <paramref name="bytes"/>, in the engine's colours: a file with other primaries is converted. Light that is negative or not a number is black.</summary>
    /// <exception cref="ContentException">It is not an OpenEXR picture this reads, is over a limit, or is damaged.</exception>
    public static HdrImage Read(string name, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* start = bytes)
        {
            int error;
            ExFile* file = Exr.Open(start, (nuint)bytes.Length, &error);
            if (file == null)
            {
                throw HasNewCompression(bytes)
                    ? Unreadable(name, "a method this does not know, such as Zstandard")
                    : Wrong(name, $"is not an OpenEXR picture this reads: {Text(error)}");
            }

            try
            {
                return Read(name, file);
            }
            finally
            {
                Exr.Close(file);
            }
        }
    }

    private static HdrImage Read(string name, ExFile* file)
    {
        (int index, int red, int green, int blue) = Choose(name, file);
        ExPart part;
        Exr.Part(file, index, &part);
        if (part.Compression > ExCompression.B44a)
        {
            throw Unreadable(name, part.Compression.ToString().ToUpperInvariant());
        }

        foreach (int channel in (ReadOnlySpan<int>)[red, green, blue])
        {
            ExChannel info;
            Exr.Channel(file, index, channel, &info);
            if (info.XSampling != 1 || info.YSampling != 1)
            {
                throw Wrong(name, "has fewer colour samples than pixels, which is not read; save it again as RGB");
            }
        }

        ExWindow data = part.Data;
        ExWindow display = part.Display;
        Check(name, data);
        Check(name, display);

        float[] pixels = Allocate(name, data);
        int error;
        fixed (float* to = pixels)
        {
            error = Exr.Read(file, index, red, green, blue, to, (nuint)pixels.Length);
        }

        if (error == Exr.ErrorTooLarge)
        {
            throw Wrong(name, $"has {part.ChannelCount} channels of {data.Width}x{data.Height} pixels, more than 1 GiB; save it again with red, green and blue only");
        }

        if (error != 0)
        {
            throw Wrong(name, $"cannot be read: {Text(error)}");
        }

        ToEngineColours(name, part, pixels);
        return new HdrImage(display.Width, display.Height, Place(name, pixels, data, display));
    }

    // Whether the header names a compression that came after those of ExCompression: TinyEXR says only that such a file is damaged.
    private static bool HasNewCompression(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> attribute = "compression\0compression\0\u0001\0\0\0"u8;
        int at = IsExr(bytes) ? bytes.IndexOf(attribute) : -1;
        return at >= 0 && at + attribute.Length < bytes.Length && bytes[at + attribute.Length] > (byte)ExCompression.Htj2k32;
    }

    // The part and the three channels to read. "R", "G" and "B" of the file itself come before those of a layer ("sky.R"), and both before grey.
    private static (int Part, int Red, int Green, int Blue) Choose(string name, ExFile* file)
    {
        int parts = Exr.PartCount(file);
        (int, int, int, int)? layer = null;
        (int, int, int, int)? grey = null;
        bool deep = false;
        for (int i = 0; i < parts; i++)
        {
            ExPart part;
            Exr.Part(file, i, &part);
            if (part.Deep)
            {
                deep = true;
                continue;
            }

            var names = new string[part.ChannelCount];
            for (int c = 0; c < names.Length; c++)
            {
                ExChannel channel;
                Exr.Channel(file, i, c, &channel);
                names[c] = Marshal.PtrToStringUTF8((nint)channel.Name) ?? "";
            }

            int Find(string channel) => Array.FindIndex(names, n => n.Equals(channel, StringComparison.OrdinalIgnoreCase));

            if ((Find("R"), Find("G"), Find("B")) is var (r, g, b) && r >= 0 && g >= 0 && b >= 0)
            {
                return (i, r, g, b);
            }

            for (int c = 0; c < names.Length && layer == null; c++)
            {
                if (names[c].EndsWith(".R", StringComparison.OrdinalIgnoreCase))
                {
                    string prefix = names[c][..^1];
                    (int lg, int lb) = (Find(prefix + "G"), Find(prefix + "B"));
                    layer = lg >= 0 && lb >= 0 ? (i, c, lg, lb) : null;
                }
            }

            // A Y next to an X is a direction, and next to RY and BY the brightness of a picture whose colours are in those.
            if (grey == null && Find("Y") is var y && y >= 0 && Find("X") < 0)
            {
                if (Find("RY") >= 0 || Find("BY") >= 0)
                {
                    throw Wrong(name, "stores luminance and chroma (Y, RY, BY), which is not read; save it again as RGB");
                }

                grey = (i, y, y, y);
            }
        }

        return layer ?? grey ?? throw Wrong(name, deep ? "has deep pixels only, which are not read; save it again as a flat picture" : "has no red, green and blue (channels R, G and B)");
    }

    private static void Check(string name, ExWindow window)
    {
        (int width, int height) = (window.Width, window.Height);
        if (width < 1 || width > RadianceHdr.MaxWidth || height < 1 || height > RadianceHdr.MaxHeight || (long)width * height > RadianceHdr.MaxPixels)
        {
            throw Wrong(name, $"is {width}x{height} pixels; a picture is at most {RadianceHdr.MaxWidth} wide, {RadianceHdr.MaxHeight} tall and {RadianceHdr.MaxPixels} pixels");
        }
    }

    private static float[] Allocate(string name, ExWindow window)
    {
        try
        {
            return new float[window.Width * window.Height * 3]; // under 2^31: Check has seen it
        }
        catch (OutOfMemoryException)
        {
            throw Wrong(name, $"does not fit into memory ({window.Width}x{window.Height} pixels)");
        }
    }

    // The pixels in the picture they are a piece of: what is outside is cut off, and where there is none it is black.
    private static float[] Place(string name, float[] pixels, ExWindow data, ExWindow display)
    {
        if (data.X == display.X && data.Y == display.Y && data.Width == display.Width && data.Height == display.Height)
        {
            return pixels;
        }

        float[] placed = Allocate(name, display);
        long left = Math.Max(data.X, display.X);
        long right = Math.Min((long)data.X + data.Width, (long)display.X + display.Width);
        long top = Math.Max(data.Y, display.Y);
        long bottom = Math.Min((long)data.Y + data.Height, (long)display.Y + display.Height);
        for (long y = top; y < bottom && left < right; y++)
        {
            int from = (int)(((y - data.Y) * data.Width) + (left - data.X)) * 3;
            int to = (int)(((y - display.Y) * display.Width) + (left - display.X)) * 3;
            pixels.AsSpan(from, (int)(right - left) * 3).CopyTo(placed.AsSpan(to));
        }

        return placed;
    }

    private static void ToEngineColours(string name, in ExPart part, float[] pixels)
    {
        Matrix4x4 convert = Matrix4x4.Identity;
        if (part.HasChromaticities)
        {
            var colours = new float[8];
            for (int i = 0; i < 8; i++)
            {
                colours[i] = part.Chromaticities[i];
            }

            if (Array.Exists(colours, c => !float.IsFinite(c)) || !TryConversion(colours, out convert))
            {
                Log.Warn("Content", $"'{name}': its chromaticities are no colours; it is read as Rec. 709.");
                convert = Matrix4x4.Identity;
            }
        }

        Span<Vector3> colors = MemoryMarshal.Cast<float, Vector3>(pixels.AsSpan());
        for (int i = 0; i < colors.Length; i++)
        {
            Vector3 c = Light(colors[i]);
            colors[i] = convert.IsIdentity ? c : Light(Vector3.Transform(c, convert));
        }
    }

    private static Vector3 Light(Vector3 c) => new(Light(c.X), Light(c.Y), Light(c.Z));

    private static float Light(float v) => v > 0f ? (float.IsFinite(v) ? v : Brightest) : 0f;

    /// <summary>From light of the primaries and the white in <paramref name="colours"/> to that of Rec. 709; white stays white (a Bradford adaptation).</summary>
    private static bool TryConversion(float[] colours, out Matrix4x4 convert)
    {
        convert = Matrix4x4.Identity;
        if (Array.TrueForAll([0, 1, 2, 3, 4, 5, 6, 7], i => MathF.Abs(colours[i] - s_rec709[i]) < 0.001f))
        {
            return true;
        }

        // Rows and not columns: System.Numerics multiplies a row vector from the left.
        var bradford = new Matrix4x4(0.8951f, -0.7502f, 0.0389f, 0, 0.2664f, 1.7135f, -0.0685f, 0, -0.1614f, 0.0367f, 1.0296f, 0, 0, 0, 0, 1);
        if (!TryToXyz(colours, out Matrix4x4 from, out Vector3 white) || !TryToXyz(s_rec709, out Matrix4x4 to, out Vector3 ourWhite)
            || !Matrix4x4.Invert(to, out Matrix4x4 fromXyz) || !Matrix4x4.Invert(bradford, out Matrix4x4 fromCone))
        {
            return false;
        }

        Vector3 scale = Vector3.Transform(ourWhite, bradford) / Vector3.Transform(white, bradford);
        convert = from * bradford * Matrix4x4.CreateScale(scale) * fromCone * fromXyz;
        for (int i = 0; i < 16; i++)
        {
            if (!float.IsFinite(convert[i / 4, i % 4]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryToXyz(float[] c, out Matrix4x4 matrix, out Vector3 white)
    {
        static Vector3 Xyz(float x, float y) => new(x / y, 1f, (1f - x - y) / y);

        (Vector3 r, Vector3 g, Vector3 b) = (Xyz(c[0], c[1]), Xyz(c[2], c[3]), Xyz(c[4], c[5]));
        white = Xyz(c[6], c[7]);
        matrix = new Matrix4x4(r.X, r.Y, r.Z, 0, g.X, g.Y, g.Z, 0, b.X, b.Y, b.Z, 0, 0, 0, 0, 1);
        if (!Matrix4x4.Invert(matrix, out Matrix4x4 inverse))
        {
            return false;
        }

        // How much of each primary makes white.
        Vector3 amount = Vector3.Transform(white, inverse);
        matrix = Matrix4x4.CreateScale(amount) * matrix;
        return true;
    }

    private static ContentException Unreadable(string name, string compression) => Wrong(name, $"is compressed with {compression}, which is not read; save it again with ZIP or PIZ");

    private static string Text(int error) => Marshal.PtrToStringUTF8((nint)Exr.ErrorText(error)) ?? "unknown error";

    private static ContentException Wrong(string name, string what) => new($"'{name}' {what}.");
}
