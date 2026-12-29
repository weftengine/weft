using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>
/// CPU math and twin of the colour grading in <c>tonemap.slang</c>: white balance, contrast, lift/gamma/gain, saturation, vignette, 3D LUT trilinear lookup and per-frame film grain.
/// White balance is computed as a Von Kries gain in CIECAM02 CAT02 LMS cone space, converted back to linear Rec.709 and normalized so that a neutral grey keeps its Rec.709 luminance.
/// </summary>
public static class ColorGradingMath
{
    /// <summary>Mid-grey pivot used by contrast and lift (18% linear reflectance).</summary>
    public const float MidGrey = 0.18f;

    /// <summary>Minimum exponent for contrast (<c>max(1 + Contrast, 0.01)</c>).</summary>
    public const float MinContrastExponent = 0.01f;

    /// <summary>Minimum denominator for gamma (<c>max(1 + Gamma, 0.1)</c>).</summary>
    public const float MinGammaDenominator = 0.1f;

    /// <summary>Rec.709 / sRGB luminance weights.</summary>
    public static Vector3 Rec709Luma { get; } = new(0.2126f, 0.7152f, 0.0722f);

    // IEC 61966-2-1 linear Rec.709 / sRGB to CIE XYZ (D65), row-major.
    private static readonly double[] s_rec709ToXyz =
    [
        0.4124564, 0.3575761, 0.1804375,
        0.2126729, 0.7151522, 0.0721750,
        0.0193339, 0.1191920, 0.9503041,
    ];

    // CIECAM02 CAT02 XYZ to LMS chromatic adaptation matrix, row-major.
    private static readonly double[] s_xyzToCat02 =
    [
         0.7328,  0.4296, -0.1624,
        -0.7036,  1.6975,  0.0061,
         0.0030,  0.0136,  0.9834,
    ];

    // Linear Rec.709 to CAT02 LMS and its exact inverse, computed once in double precision.
    private static readonly double[] s_rec709ToLms = Multiply3x3(s_xyzToCat02, s_rec709ToXyz);
    private static readonly double[] s_lmsToRec709 = Invert3x3(s_rec709ToLms);

    // D65 chromaticity derived from Rec.709 white (1, 1, 1) so temperature = 0, tint = 0 gives the exact identity.
    private static readonly (double X, double Y) s_d65Chromaticity = ComputeD65Chromaticity();
    private static readonly (double L, double M, double S) s_d65Lms = Mul3(s_rec709ToLms, 1.0, 1.0, 1.0);

    /// <summary>
    /// Computes the three rows of the linear Rec.709 white-balance matrix for <paramref name="temperature"/> (<c>-1..1</c>, positive is warmer) and <paramref name="tint"/> (<c>-1..1</c>, positive is magenta).
    /// The adaptation is a Von Kries gain in CIECAM02 CAT02 LMS space, scaled so that neutral grey <c>(v, v, v)</c> keeps its Rec.709 luminance <c>v</c>.
    /// </summary>
    public static (Vector3 Row0, Vector3 Row1, Vector3 Row2) WhiteBalanceMatrix(float temperature, float tint)
    {
        float t = float.IsFinite(temperature) ? Math.Clamp(temperature, -1f, 1f) : 0f;
        float g = float.IsFinite(tint) ? Math.Clamp(tint, -1f, 1f) : 0f;
        if (t == 0f && g == 0f)
        {
            return (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        }

        // Shift the assumed scene illuminant along the CIE daylight locus (temperature) and perpendicular to it (tint):
        // positive temperature assumes a cooler source (smaller x) so adapting to D65 warms the picture;
        // positive tint assumes a greener source (larger y) so adapting to D65 shifts towards magenta.
        double x0 = s_d65Chromaticity.X;
        double y0 = s_d65Chromaticity.Y;
        double yOffset = y0 - (2.87 * x0 - 3.0 * x0 * x0);
        double x = x0 - (t * 0.06);
        double y = (2.87 * x) - (3.0 * x * x) + yOffset + (g * 0.05);

        double srcX = x / y;
        double srcY = 1.0;
        double srcZ = (1.0 - x - y) / y;
        (double srcL, double srcM, double srcS) = Mul3(s_xyzToCat02, srcX, srcY, srcZ);

        double gainL = s_d65Lms.L / Math.Max(srcL, 1e-6);
        double gainM = s_d65Lms.M / Math.Max(srcM, 1e-6);
        double gainS = s_d65Lms.S / Math.Max(srcS, 1e-6);

        double[] scaled =
        [
            s_rec709ToLms[0] * gainL, s_rec709ToLms[1] * gainL, s_rec709ToLms[2] * gainL,
            s_rec709ToLms[3] * gainM, s_rec709ToLms[4] * gainM, s_rec709ToLms[5] * gainM,
            s_rec709ToLms[6] * gainS, s_rec709ToLms[7] * gainS, s_rec709ToLms[8] * gainS,
        ];
        double[] matrix = Multiply3x3(s_lmsToRec709, scaled);

        // Normalize so neutral white (1, 1, 1) keeps Rec.709 luminance 1.0.
        double rWhite = matrix[0] + matrix[1] + matrix[2];
        double gWhite = matrix[3] + matrix[4] + matrix[5];
        double bWhite = matrix[6] + matrix[7] + matrix[8];
        double luma = (0.2126 * rWhite) + (0.7152 * gWhite) + (0.0722 * bWhite);
        double norm = luma > 1e-6 ? 1.0 / luma : 1.0;
        for (int i = 0; i < 9; i++)
        {
            matrix[i] *= norm;
        }

        return (
            new Vector3((float)matrix[0], (float)matrix[1], (float)matrix[2]),
            new Vector3((float)matrix[3], (float)matrix[4], (float)matrix[5]),
            new Vector3((float)matrix[6], (float)matrix[7], (float)matrix[8]));
    }

    /// <summary>
    /// Packs <paramref name="settings"/> into a <see cref="GpuTonemapGrading"/> record and returns the active <see cref="GpuTonemapGradingFlags"/> bits.
    /// Non-finite values are refused (treated as neutral) and out-of-range values are clamped. Returns 0 when every grading stage is neutral.
    /// </summary>
    public static uint Prepare(RenderSettings settings, uint lutTextureIndex, uint lutSamplerIndex, uint frameIndex, out GpuTonemapGrading grading)
    {
        ArgumentNullException.ThrowIfNull(settings);
        float temperature = ClampFinite(settings.Temperature, -1f, 1f);
        float tint = ClampFinite(settings.Tint, -1f, 1f);
        float contrast = ClampFinite(settings.Contrast, -1f, 1f);
        Vector3 lift = ClampFinite(settings.Lift, -1f, 1f);
        Vector3 gamma = ClampFinite(settings.Gamma, -1f, 1f);
        Vector3 gain = ClampFinite(settings.Gain, -1f, 1f);
        float saturation = ClampFinite(settings.Saturation, -1f, 1f);
        float vignette = ClampFinite(settings.Vignette, 0f, 1f);
        float vignetteSoftness = float.IsFinite(settings.VignetteSoftness) && settings.VignetteSoftness > 0f
            ? Math.Clamp(settings.VignetteSoftness, 0.01f, 1f)
            : 0.5f;
        float lutFade = ClampFinite(settings.LutFade, 0f, 1f);
        float grain = ClampFinite(settings.Grain, 0f, 1f);

        uint flags = 0;
        if (temperature != 0f || tint != 0f)
        {
            flags |= GpuTonemapGradingFlags.WhiteBalance;
        }

        if (contrast != 0f)
        {
            flags |= GpuTonemapGradingFlags.Contrast;
        }

        if (lift != Vector3.Zero || gain != Vector3.Zero)
        {
            flags |= GpuTonemapGradingFlags.LiftGain;
        }

        if (gamma != Vector3.Zero)
        {
            flags |= GpuTonemapGradingFlags.Gamma;
        }

        if (saturation != 0f)
        {
            flags |= GpuTonemapGradingFlags.Saturation;
        }

        if (vignette > 0f)
        {
            flags |= GpuTonemapGradingFlags.Vignette;
        }

        bool hasLut = settings.Lut is not null && lutTextureIndex != 0 && lutFade < 1f;
        if (hasLut)
        {
            flags |= GpuTonemapGradingFlags.Lut;
        }

        if (grain > 0f)
        {
            flags |= GpuTonemapGradingFlags.Grain;
        }

        if (flags == 0)
        {
            grading = default;
            return 0;
        }

        (Vector3 row0, Vector3 row1, Vector3 row2) = (flags & GpuTonemapGradingFlags.WhiteBalance) != 0
            ? WhiteBalanceMatrix(temperature, tint)
            : (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);

        float contrastExponent = MathF.Max(1f + contrast, MinContrastExponent);
        float saturationFactor = 1f + saturation;
        var invGamma = new Vector3(
            1f / MathF.Max(1f + gamma.X, MinGammaDenominator),
            1f / MathF.Max(1f + gamma.Y, MinGammaDenominator),
            1f / MathF.Max(1f + gamma.Z, MinGammaDenominator));

        grading = new GpuTonemapGrading
        {
            WhiteBalance0 = new Vector4(row0, contrastExponent),
            WhiteBalance1 = new Vector4(row1, saturationFactor),
            WhiteBalance2 = new Vector4(row2, vignette),
            Lift = new Vector4(lift, vignetteSoftness),
            Gain = new Vector4(Vector3.One + gain, lutFade),
            InvGamma = new Vector4(invGamma, grain),
            Lut = new UInt4(hasLut ? lutTextureIndex : 0u, lutSamplerIndex, hasLut ? (uint)settings.Lut!.Size : 0u, frameIndex),
        };
        return flags;
    }

    /// <summary>Applies the linear HDR grading stages (white balance, contrast, lift/gamma/gain, saturation, vignette) matching <c>applyLinearGrading</c> in <c>tonemap.slang</c>.</summary>
    public static Vector3 ApplyLinear(Vector3 color, Vector2 uv, uint gradeFlags, in GpuTonemapGrading grading)
    {
        if ((gradeFlags & GpuTonemapGradingFlags.LinearMask) == 0)
        {
            return color;
        }

        if ((gradeFlags & GpuTonemapGradingFlags.WhiteBalance) != 0)
        {
            color = Vector3.Max(new Vector3(
                Vector3.Dot(new Vector3(grading.WhiteBalance0.X, grading.WhiteBalance0.Y, grading.WhiteBalance0.Z), color),
                Vector3.Dot(new Vector3(grading.WhiteBalance1.X, grading.WhiteBalance1.Y, grading.WhiteBalance1.Z), color),
                Vector3.Dot(new Vector3(grading.WhiteBalance2.X, grading.WhiteBalance2.Y, grading.WhiteBalance2.Z), color)), Vector3.Zero);
        }

        if ((gradeFlags & GpuTonemapGradingFlags.Contrast) != 0)
        {
            float exponent = grading.WhiteBalance0.W;
            color = new Vector3(
                SafePow(color.X / MidGrey, exponent),
                SafePow(color.Y / MidGrey, exponent),
                SafePow(color.Z / MidGrey, exponent)) * MidGrey;
        }

        if ((gradeFlags & GpuTonemapGradingFlags.LiftGain) != 0)
        {
            var lift = new Vector3(grading.Lift.X, grading.Lift.Y, grading.Lift.Z);
            var gain = new Vector3(grading.Gain.X, grading.Gain.Y, grading.Gain.Z);
            color = Vector3.Max((color * gain) + (lift * MidGrey), Vector3.Zero);
        }

        if ((gradeFlags & GpuTonemapGradingFlags.Gamma) != 0)
        {
            color = new Vector3(
                SafePow(color.X, grading.InvGamma.X),
                SafePow(color.Y, grading.InvGamma.Y),
                SafePow(color.Z, grading.InvGamma.Z));
        }

        if ((gradeFlags & GpuTonemapGradingFlags.Saturation) != 0)
        {
            float luma = Vector3.Dot(color, Rec709Luma);
            color = Vector3.Max(Vector3.Lerp(new Vector3(luma), color, grading.WhiteBalance1.W), Vector3.Zero);
        }

        if ((gradeFlags & GpuTonemapGradingFlags.Vignette) != 0)
        {
            Vector2 d = (uv * 2f) - Vector2.One;
            float r = d.Length() * 0.70710678f;
            float softness = grading.Lift.W;
            float t = Math.Clamp((r - (1f - softness)) / MathF.Max(softness, 1e-4f), 0f, 1f);
            float mask = t * t * (3f - (2f * t));
            color *= 1f - (grading.WhiteBalance2.W * mask);
        }

        return new Vector3(Sanitize(color.X), Sanitize(color.Y), Sanitize(color.Z));
    }

    /// <summary>Trilinear lookup into a 2D colour LUT strip, matching <c>sampleLut</c> in <c>tonemap.slang</c>.</summary>
    public static Vector3 SampleLut(ColorLutData lut, Vector3 srgb)
    {
        ArgumentNullException.ThrowIfNull(lut);
        Vector3 c = Vector3.Clamp(srgb, Vector3.Zero, Vector3.One);
        int size = lut.Size;
        int maxIndex = size - 1;
        int width = lut.Width;
        ReadOnlySpan<byte> pixels = lut.Pixels.Span;

        float r = c.X * maxIndex;
        float g = c.Y * maxIndex;
        float b = c.Z * maxIndex;

        int r0 = (int)MathF.Floor(r);
        int g0 = (int)MathF.Floor(g);
        int b0 = (int)MathF.Floor(b);
        int r1 = Math.Min(r0 + 1, maxIndex);
        int g1 = Math.Min(g0 + 1, maxIndex);
        int b1 = Math.Min(b0 + 1, maxIndex);

        float fr = r - r0;
        float fg = g - g0;
        float fb = b - b0;

        Vector3 s0 = Vector3.Lerp(
            Vector3.Lerp(Texel(pixels, width, size, b0, r0, g0), Texel(pixels, width, size, b0, r1, g0), fr),
            Vector3.Lerp(Texel(pixels, width, size, b0, r0, g1), Texel(pixels, width, size, b0, r1, g1), fr),
            fg);
        Vector3 s1 = Vector3.Lerp(
            Vector3.Lerp(Texel(pixels, width, size, b1, r0, g0), Texel(pixels, width, size, b1, r1, g0), fr),
            Vector3.Lerp(Texel(pixels, width, size, b1, r0, g1), Texel(pixels, width, size, b1, r1, g1), fr),
            fg);
        return Vector3.Lerp(s0, s1, fb);
    }

    /// <summary>PCG-RXS-M-XS 32-bit hash matching <c>gradePcg</c> in <c>tonemap.slang</c>.</summary>
    public static uint Pcg(uint value)
    {
        unchecked
        {
            uint state = (value * 747796405u) + 2891336453u;
            uint word = ((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u;
            return (word >> 22) ^ word;
        }
    }

    /// <summary>Zero-mean triangular film grain sample in <c>(-1, 1)</c> for pixel (<paramref name="x"/>, <paramref name="y"/>) and <paramref name="frameIndex"/>, matching <c>grainNoise</c> in <c>tonemap.slang</c>.</summary>
    public static float GrainNoise(uint x, uint y, uint frameIndex)
    {
        unchecked
        {
            uint h0 = Pcg(x + Pcg(y + Pcg((frameIndex * 2u) + 1u)));
            uint h1 = Pcg(h0 ^ 0x9E3779B9u);
            float u0 = (h0 >> 8) * (1f / 16777216f);
            float u1 = (h1 >> 8) * (1f / 16777216f);
            return u0 - u1;
        }
    }

    /// <summary>Applies the post-tonemap sRGB grading stages (LUT lookup and film grain), matching <c>applyDisplayGrading</c> in <c>tonemap.slang</c>.</summary>
    public static Vector3 ApplyDisplay(Vector3 srgb, uint pixelX, uint pixelY, uint gradeFlags, in GpuTonemapGrading grading, ColorLutData? lut)
    {
        if ((gradeFlags & GpuTonemapGradingFlags.DisplayMask) == 0)
        {
            return srgb;
        }

        if ((gradeFlags & GpuTonemapGradingFlags.Lut) != 0 && lut is not null)
        {
            Vector3 graded = SampleLut(lut, srgb);
            srgb = Vector3.Lerp(graded, srgb, grading.Gain.W);
        }

        if ((gradeFlags & GpuTonemapGradingFlags.Grain) != 0)
        {
            float luma = Vector3.Dot(srgb, Rec709Luma);
            float highlightWeight = 1f - (luma * luma);
            float shadowWeight = Math.Clamp(luma * 4f, 0f, 1f);
            float amplitude = 0.12f * grading.InvGamma.W * highlightWeight * shadowWeight;
            float noise = GrainNoise(pixelX, pixelY, grading.Lut.W);
            srgb = Vector3.Clamp(srgb + new Vector3(noise * amplitude), Vector3.Zero, Vector3.One);
        }

        return srgb;
    }

    /// <summary>Encodes a linear [0, 1] colour with the sRGB transfer function, matching <c>linearToSrgb</c> in <c>tonemap.slang</c>.</summary>
    public static Vector3 LinearToSrgb(Vector3 color) => new(EncodeSrgb(color.X), EncodeSrgb(color.Y), EncodeSrgb(color.Z));

    /// <summary>
    /// Runs the full CPU twin of <c>tonemapFs</c> in <c>tonemap.slang</c> on one exposed HDR pixel: sanitization, linear grading, tone mapping, sRGB encoding, LUT and film grain.
    /// </summary>
    public static Vector3 ToDisplay(Vector3 exposed, Vector2 uv, uint pixelX, uint pixelY, RenderSettings settings, uint frameIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Vector3 hdr = new(Sanitize(exposed.X), Sanitize(exposed.Y), Sanitize(exposed.Z));
        uint gradeFlags = Prepare(settings, settings.Lut is not null ? 1u : 0u, 0u, frameIndex, out GpuTonemapGrading grading);
        if ((gradeFlags & GpuTonemapGradingFlags.LinearMask) != 0)
        {
            hdr = ApplyLinear(hdr, uv, gradeFlags, in grading);
        }

        Vector3 display = settings.Tonemapper == Tonemapper.Gt7 ? Gt7ToneMapping.ToDisplay(hdr) : NeutralTonemap(hdr);
        Vector3 srgb = LinearToSrgb(display);
        if ((gradeFlags & GpuTonemapGradingFlags.DisplayMask) != 0)
        {
            srgb = ApplyDisplay(srgb, pixelX, pixelY, gradeFlags, in grading, settings.Lut);
        }

        return srgb;
    }

    private static Vector3 NeutralTonemap(Vector3 color)
    {
        float x = MathF.Min(color.X, MathF.Min(color.Y, color.Z));
        float offset = x < 0.08f ? x - (6.25f * x * x) : 0.04f;
        color -= new Vector3(offset);

        float peak = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        const float startCompression = 0.8f - 0.04f;
        if (peak >= startCompression)
        {
            const float d = 1f - startCompression;
            float newPeak = 1f - (d * d / (peak + d - startCompression));
            color *= newPeak / peak;
            float g = 1f - (1f / ((0.15f * (peak - newPeak)) + 1f));
            color = Vector3.Lerp(color, new Vector3(newPeak), g);
        }

        return Vector3.Clamp(color, Vector3.Zero, Vector3.One);
    }

    private static float EncodeSrgb(float c) => c <= 0.0031308f ? c * 12.92f : (1.055f * MathF.Pow(c, 1f / 2.4f)) - 0.055f;

    private static float SafePow(float x, float exponent) => x > 0f ? MathF.Pow(x, exponent) : 0f;

    private static float Sanitize(float v) => float.IsNaN(v) ? 0f : Math.Clamp(v, 0f, 65504f);

    private static float ClampFinite(float value, float min, float max, float fallback = 0f) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static Vector3 ClampFinite(Vector3 value, float min, float max) => new(
        ClampFinite(value.X, min, max),
        ClampFinite(value.Y, min, max),
        ClampFinite(value.Z, min, max));

    private static Vector3 Texel(ReadOnlySpan<byte> pixels, int width, int size, int slice, int r, int g)
    {
        int offset = ((g * width) + (slice * size) + r) * 4;
        return new Vector3(pixels[offset] / 255f, pixels[offset + 1] / 255f, pixels[offset + 2] / 255f);
    }

    private static (double X, double Y) ComputeD65Chromaticity()
    {
        (double x, double y, double z) = Mul3(s_rec709ToXyz, 1.0, 1.0, 1.0);
        double sum = x + y + z;
        return (x / sum, y / sum);
    }

    private static (double A, double B, double C) Mul3(double[] m, double x, double y, double z) => (
        (m[0] * x) + (m[1] * y) + (m[2] * z),
        (m[3] * x) + (m[4] * y) + (m[5] * z),
        (m[6] * x) + (m[7] * y) + (m[8] * z));

    private static double[] Multiply3x3(double[] a, double[] b)
    {
        double[] c = new double[9];
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                c[(row * 3) + col] = (a[(row * 3) + 0] * b[col])
                    + (a[(row * 3) + 1] * b[3 + col])
                    + (a[(row * 3) + 2] * b[6 + col]);
            }
        }

        return c;
    }

    private static double[] Invert3x3(double[] m)
    {
        double c00 = (m[4] * m[8]) - (m[5] * m[7]);
        double c01 = (m[5] * m[6]) - (m[3] * m[8]);
        double c02 = (m[3] * m[7]) - (m[4] * m[6]);
        double c10 = (m[2] * m[7]) - (m[1] * m[8]);
        double c11 = (m[0] * m[8]) - (m[2] * m[6]);
        double c12 = (m[1] * m[6]) - (m[0] * m[7]);
        double c20 = (m[1] * m[5]) - (m[2] * m[4]);
        double c21 = (m[2] * m[3]) - (m[0] * m[5]);
        double c22 = (m[0] * m[4]) - (m[1] * m[3]);
        double invDet = 1.0 / ((m[0] * c00) + (m[1] * c01) + (m[2] * c02));
        return
        [
            c00 * invDet, c10 * invDet, c20 * invDet,
            c01 * invDet, c11 * invDet, c21 * invDet,
            c02 * invDet, c12 * invDet, c22 * invDet,
        ];
    }
}
