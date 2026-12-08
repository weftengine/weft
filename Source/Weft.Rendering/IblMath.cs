using System;
using System.Numerics;
using Weft.Content.Environments;

namespace Weft.Rendering;

/// <summary>
/// The CPU twin of the image-based lighting shaders (<c>ibl.slang</c>, <c>environment.slang</c>): which mip of the prefiltered environment holds which roughness, and the irradiance as nine spherical
/// harmonic coefficients. <c>Docs/manual/graphics/sky-and-ibl.md</c> has the maths.
/// </summary>
public static class IblMath
{
    /// <summary>The number of spherical harmonic coefficients of bands 0 to 2.</summary>
    public const int ShCount = 9;

    /// <summary>The smallest face of the last mip of a prefiltered environment.</summary>
    public const int SmallestPrefilteredSize = 8;

    /// <summary>The side of the faces of the prefiltered environment made from an environment map of <paramref name="sourceSize"/> texels a side: the source's, between 64 and 256.</summary>
    public static int PrefilteredSize(int sourceSize) => (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(sourceSize, 64, 256));

    /// <summary>How many mip levels a prefiltered environment of faces of <paramref name="size"/> texels has: down to <see cref="SmallestPrefilteredSize"/>.</summary>
    public static int PrefilterMipCount(int size) => Math.Max(1, BitOperations.Log2((uint)Math.Max(size, 1)) - BitOperations.Log2(SmallestPrefilteredSize) + 1);

    /// <summary>The perceptual roughness mip <paramref name="mip"/> of <paramref name="mipCount"/> is filtered for: 0 for the first, 1 for the last, evenly between.</summary>
    public static float RoughnessForMip(int mip, int mipCount) => mipCount <= 1 ? 0f : Math.Clamp(mip / (float)(mipCount - 1), 0f, 1f);

    /// <summary>The mip level a surface of a perceptual roughness reads (<c>environmentMip</c>): the inverse of <see cref="RoughnessForMip"/>, between levels for what is between them.</summary>
    public static float MipForRoughness(float roughness, int mipCount) => Math.Clamp(roughness, 0f, 1f) * Math.Max(0, mipCount - 1);

    /// <summary>The nine basis functions of bands 0 to 2 in a direction (<c>shBasis</c>).</summary>
    public static void ShBasis(Vector3 n, Span<float> basis)
    {
        basis[0] = 0.282095f;
        basis[1] = 0.488603f * n.Y;
        basis[2] = 0.488603f * n.Z;
        basis[3] = 0.488603f * n.X;
        basis[4] = 1.092548f * n.X * n.Y;
        basis[5] = 1.092548f * n.Y * n.Z;
        basis[6] = 0.315392f * ((3f * n.Z * n.Z) - 1f);
        basis[7] = 1.092548f * n.X * n.Z;
        basis[8] = 0.546274f * ((n.X * n.X) - (n.Y * n.Y));
    }

    /// <summary>What the coefficient of a band is multiplied by to turn radiance into irradiance over pi: the cosine lobe's 1, 2/3 and 1/4 (Ramamoorthi and Hanrahan).</summary>
    public static float ShCosineFactor(int coefficient) => coefficient == 0 ? 1f : coefficient < 4 ? 2f / 3f : 0.25f;

    /// <summary>
    /// The irradiance over pi of an environment as nine coefficients (<c>projectSh</c>): the environment is projected on the basis, each texel weighted by its solid angle, and convolved with the cosine lobe. So
    /// <see cref="EvaluateSh"/> of a uniform environment is its radiance, which is what a white diffuse surface shows of it.
    /// </summary>
    /// <param name="size">The side of the faces to sum over.</param>
    /// <param name="radiance">The radiance of a texel: face, x, y.</param>
    public static Vector3[] ProjectSh(int size, Func<int, int, int, Vector3> radiance)
    {
        ArgumentNullException.ThrowIfNull(radiance);
        var result = new Vector3[ShCount];
        Span<float> basis = stackalloc float[ShCount];
        for (int face = 0; face < CubeMap.Faces; face++)
        {
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    ShBasis(CubeMap.TexelDirection(face, x, y, size), basis);
                    Vector3 light = radiance(face, x, y) * CubeMap.TexelSolidAngle(x, y, size);
                    for (int i = 0; i < ShCount; i++)
                    {
                        result[i] += light * basis[i];
                    }
                }
            }
        }

        for (int i = 0; i < ShCount; i++)
        {
            result[i] *= ShCosineFactor(i);
        }

        return result;
    }

    /// <summary>The irradiance over pi that a surface facing <paramref name="n"/> receives, from the coefficients of <see cref="ProjectSh"/>; never negative (<c>environmentIrradiance</c>).</summary>
    public static Vector3 EvaluateSh(ReadOnlySpan<Vector3> coefficients, Vector3 n)
    {
        Span<float> basis = stackalloc float[ShCount];
        ShBasis(n, basis);
        Vector3 sum = Vector3.Zero;
        for (int i = 0; i < ShCount; i++)
        {
            sum += coefficients[i] * basis[i];
        }

        return Vector3.Max(sum, Vector3.Zero);
    }

    /// <summary>
    /// The mip of the source a prefilter sample reads (<c>prefilterFace</c>; Colbert and Krivanek's filtered importance sampling): the level whose texels cover about the solid angle the sample stands for, one up.
    /// </summary>
    /// <param name="pdf">The density, per steradian, with which the sample's direction was chosen.</param>
    /// <param name="sampleCount">How many samples are taken.</param>
    /// <param name="sourceSize">The side of the faces of the source's first level.</param>
    public static float SampleLod(float pdf, int sampleCount, int sourceSize)
    {
        float sampleSolidAngle = 1f / (sampleCount * MathF.Max(pdf, 1e-6f));
        float texelSolidAngle = 4f * MathF.PI / (CubeMap.Faces * (float)sourceSize * sourceSize);
        return MathF.Max((0.5f * MathF.Log2(sampleSolidAngle / texelSolidAngle)) + 1f, 0f);
    }
}
