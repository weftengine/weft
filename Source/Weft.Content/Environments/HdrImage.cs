using System;
using System.Numerics;
using Weft.Content.Assets;

namespace Weft.Content.Environments;

/// <summary>A high dynamic range image as its file holds it, the top row first: four bytes a pixel (three mantissas and a shared exponent, a Radiance picture) or three floats (an OpenEXR one).</summary>
public sealed class HdrImage
{
    private readonly byte[]? _rgbe;
    private readonly float[]? _rgb;

    internal HdrImage(int width, int height, byte[] rgbe)
    {
        Width = width;
        Height = height;
        _rgbe = rgbe;
    }

    internal HdrImage(int width, int height, float[] rgb)
    {
        Width = width;
        Height = height;
        _rgb = rgb;
    }

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>The picture in <paramref name="bytes"/>, whichever of the formats it is in: OpenEXR (<see cref="OpenExr"/>) or Radiance (<see cref="RadianceHdr"/>).</summary>
    /// <exception cref="ContentException">It is not a picture this reads, is over a limit, or is damaged.</exception>
    public static HdrImage Read(string name, ReadOnlySpan<byte> bytes) => OpenExr.IsExr(bytes) || AssetFormats.Exr.Matches(name) ? OpenExr.Read(name, bytes) : RadianceHdr.Read(name, bytes);

    /// <summary>The linear colour of a pixel.</summary>
    public Vector3 Pixel(int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)x, (uint)Width, nameof(x));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
        int at = (y * Width) + x;
        if (_rgb is { } rgb)
        {
            return new Vector3(rgb.AsSpan(at * 3, 3));
        }

        ReadOnlySpan<byte> p = _rgbe.AsSpan(at * 4, 4);
        if (p[3] == 0)
        {
            return Vector3.Zero;
        }

        float scale = MathF.ScaleB(1f, p[3] - (128 + 8));
        return new Vector3(p[0] * scale, p[1] * scale, p[2] * scale);
    }
}
