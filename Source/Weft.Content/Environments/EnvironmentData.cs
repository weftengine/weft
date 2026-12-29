using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Weft.Content.Textures;

namespace Weft.Content.Environments;

/// <summary>
/// An environment map ready to upload: a cube map of linear half-float colours (<c>R16G16B16A16_SFLOAT</c>) with its whole mip chain, each level holding the six faces one after the other
/// (<see cref="CubeMap"/> for their order). It is made from an equirectangular picture, and kept as a <c>.wtex</c> cube map.
/// </summary>
public sealed class EnvironmentData
{
    /// <summary>The smallest face an environment made from a picture has.</summary>
    public const int MinImportSize = 16;

    /// <summary>The largest face an environment made from a picture has.</summary>
    public const int MaxImportSize = 1024;

    /// <summary>The largest face of an environment that is loaded from a file.</summary>
    public const int MaxSize = 2048;

    // The largest value a half float holds.
    private const float MaxValue = 65504f;

    private const int BytesPerTexel = 8;

    private readonly ReadOnlyMemory<byte>[] _levels;

    private EnvironmentData(int size, ReadOnlyMemory<byte>[] levels)
    {
        Size = size;
        _levels = levels;
    }

    /// <summary>The side of a face of level 0 in texels; a power of two.</summary>
    public int Size { get; }

    /// <summary>The number of mip levels: down to one texel.</summary>
    public int MipCount => _levels.Length;

    /// <summary>The levels, the largest first: the six faces of each, one after the other.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Levels => _levels;

    /// <summary>The colour of a texel.</summary>
    public Vector3 Texel(int level, int face, int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)level, (uint)MipCount, nameof(level));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)face, (uint)CubeMap.Faces, nameof(face));
        int side = Size >> level;
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)x, (uint)side, nameof(x));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)side, nameof(y));
        ReadOnlySpan<byte> t = _levels[level].Span.Slice((((face * side) + y) * side + x) * BytesPerTexel, BytesPerTexel);
        return new Vector3(
            (float)BinaryPrimitives.ReadHalfLittleEndian(t),
            (float)BinaryPrimitives.ReadHalfLittleEndian(t[2..]),
            (float)BinaryPrimitives.ReadHalfLittleEndian(t[4..]));
    }

    /// <summary>The side of the face a picture of <paramref name="width"/> pixels gets: the power of two nearest a quarter of the width (a face spans a quarter of the turn), within the limits.</summary>
    public static int SizeFor(int width)
    {
        int size = 1 << (int)Math.Round(Math.Log2(Math.Max(1.0, width / 4.0)));
        return Math.Clamp(size, MinImportSize, MaxImportSize);
    }

    /// <summary>
    /// The cube map of an equirectangular picture (<see cref="CubeMap.EquirectangularUv"/> says which way it faces). Each texel is the average of several samples of the picture, weighted by the solid angle they cover,
    /// so that a small bright sun keeps its light.
    /// </summary>
    /// <param name="image">The picture.</param>
    /// <param name="size">The side of a face, a power of two; 0 for <see cref="SizeFor"/> the picture's width.</param>
    public static EnvironmentData FromEquirectangular(HdrImage image, int size = 0)
    {
        ArgumentNullException.ThrowIfNull(image);
        size = size == 0 ? SizeFor(image.Width) : size;
        int samples = Math.Clamp((int)Math.Ceiling(image.Width / (4.0 * size)) * 2, 2, 8);
        return Build(size, samples, direction => SampleEquirectangular(image, CubeMap.EquirectangularUv(direction)));
    }

    /// <summary>A cube map of a radiance that is a function of the direction (a procedural sky, a studio of soft boxes).</summary>
    /// <param name="size">The side of a face, a power of two up to <see cref="MaxSize"/>.</param>
    /// <param name="radiance">The colour seen in a direction (normalized). It is called from several threads.</param>
    public static EnvironmentData FromRadiance(int size, Func<Vector3, Vector3> radiance)
    {
        ArgumentNullException.ThrowIfNull(radiance);
        return Build(size, 2, radiance);
    }

    /// <summary>The environment as the bytes of a <c>.wtex</c> cube map.</summary>
    public byte[] ToWtex(WtexWriteOptions? options = null)
    {
        var info = new WtexInfo
        {
            Width = Size,
            Height = Size,
            Faces = CubeMap.Faces,
            MipCount = MipCount,
            Payload = WtexPayload.Rgba16f,
            Flags = WtexTraits.Cube | WtexTraits.Hdr,
            Sampler = new SamplerData(TextureFilter.Linear, true, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge),
        };
        return WtexFile.Write(info, _levels, options);
    }

    /// <summary>The environment in a <c>.wtex</c>: a cube map of half floats with its whole mip chain, a power of two up to <see cref="MaxSize"/> a side.</summary>
    /// <exception cref="ContentException">The file is damaged or is a texture of another shape.</exception>
    public static EnvironmentData FromWtex(string name, ReadOnlyMemory<byte> bytes)
    {
        WtexFile file = WtexFile.Read(bytes, name);
        WtexInfo info = file.Info;
        if (info.Faces != CubeMap.Faces || info.Layers != 1 || info.Payload != WtexPayload.Rgba16f)
        {
            throw new ContentException($"'{name}' is not an environment map: it is not a cube map of half floats. Import an .hdr or .exr picture.");
        }

        if (info.Width > MaxSize || !BitOperations.IsPow2(info.Width) || info.MipCount != WtexInfo.FullChain(info.Width))
        {
            throw new ContentException($"'{name}' is not an environment map this engine reads: its faces are {info.Width} texels with {info.MipCount} mip levels; they are a power of two up to {MaxSize} with the whole chain.");
        }

        return new EnvironmentData(info.Width, file.ReadLevels());
    }

    private static EnvironmentData Build(int size, int samples, Func<Vector3, Vector3> radiance)
    {
        if (size < 1 || size > MaxSize || !BitOperations.IsPow2(size))
        {
            throw new ArgumentOutOfRangeException(nameof(size), $"The side of a face is a power of two up to {MaxSize}.");
        }

        var faces = new Vector3[CubeMap.Faces * size * size];
        Parallel.For(0, CubeMap.Faces * size, row =>
        {
            int face = row / size;
            int y = row % size;
            for (int x = 0; x < size; x++)
            {
                Vector3 sum = Vector3.Zero;
                float weights = 0f;
                for (int j = 0; j < samples; j++)
                {
                    for (int i = 0; i < samples; i++)
                    {
                        float s = 2f * (x + (i + 0.5f) / samples) / size - 1f;
                        float t = 2f * (y + (j + 0.5f) / samples) / size - 1f;
                        float distance = 1f + s * s + t * t;
                        float weight = 1f / (distance * MathF.Sqrt(distance));
                        sum += Finite(radiance(Vector3.Normalize(CubeMap.Direction(face, s, t)))) * weight;
                        weights += weight;
                    }
                }

                faces[(row * size) + x] = sum / weights;
            }
        });

        var levels = new ReadOnlyMemory<byte>[WtexInfo.FullChain(size)];
        for (int level = 0; level < levels.Length; level++)
        {
            int side = size >> level;
            if (level > 0)
            {
                var smaller = new Vector3[CubeMap.Faces * side * side];
                int above = side * 2;
                for (int face = 0; face < CubeMap.Faces; face++)
                {
                    for (int y = 0; y < side; y++)
                    {
                        for (int x = 0; x < side; x++)
                        {
                            int from = ((face * above) + (y * 2)) * above + (x * 2);
                            smaller[((face * side) + y) * side + x] = (faces[from] + faces[from + 1] + faces[from + above] + faces[from + above + 1]) * 0.25f;
                        }
                    }
                }

                faces = smaller;
            }

            var bytes = new byte[faces.Length * BytesPerTexel];
            for (int i = 0; i < faces.Length; i++)
            {
                Span<byte> t = bytes.AsSpan(i * BytesPerTexel, BytesPerTexel);
                BinaryPrimitives.WriteHalfLittleEndian(t, (Half)faces[i].X);
                BinaryPrimitives.WriteHalfLittleEndian(t[2..], (Half)faces[i].Y);
                BinaryPrimitives.WriteHalfLittleEndian(t[4..], (Half)faces[i].Z);
                BinaryPrimitives.WriteHalfLittleEndian(t[6..], (Half)1f);
            }

            levels[level] = bytes;
        }

        return new EnvironmentData(size, levels);
    }

    // Negative, infinite and not-a-number light does not exist; what is brighter than a half float holds is as bright as it holds.
    private static Vector3 Finite(Vector3 v) => new(Finite(v.X), Finite(v.Y), Finite(v.Z));

    private static float Finite(float v) => v > 0f ? Math.Min(v, MaxValue) : 0f;

    private static Vector3 SampleEquirectangular(HdrImage image, Vector2 uv)
    {
        float x = uv.X * image.Width - 0.5f;
        float y = uv.Y * image.Height - 0.5f;
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        float fx = x - x0;
        float fy = y - y0;
        int left = ((x0 % image.Width) + image.Width) % image.Width; // the picture goes round
        int right = (left + 1) % image.Width;
        int top = Math.Clamp(y0, 0, image.Height - 1);
        int bottom = Math.Clamp(y0 + 1, 0, image.Height - 1);
        Vector3 a = Vector3.Lerp(Finite(image.Pixel(left, top)), Finite(image.Pixel(right, top)), fx);
        Vector3 b = Vector3.Lerp(Finite(image.Pixel(left, bottom)), Finite(image.Pixel(right, bottom)), fx);
        return Vector3.Lerp(a, b, fy);
    }
}
