using System;

namespace Weft.Rendering.Tests;

/// <summary>
/// The GGX specular lobe written a second way, in double precision, for tests that must not share a formula with <see cref="BsdfMath"/> or the shader: the distribution in its tangent form
/// (Walter et al. 2007), the masking-shadowing from Smith's Lambda function (Heitz 2014) instead of the closed visibility term, and an albedo integrated by quadrature over the half vector. Nothing
/// here calls the engine's code.
/// </summary>
internal static class BsdfReference
{
    /// <summary>GGX's distribution, <c>alpha^2 / (pi cos^4 (alpha^2 + tan^2)^2)</c> with the angle between the normal and the half vector.</summary>
    public static double D(double noh, double alpha)
    {
        double a2 = alpha * alpha;
        double cos2 = noh * noh;
        double tan2 = (1.0 - cos2) / cos2;
        double d = a2 + tan2;
        return a2 / (Math.PI * cos2 * cos2 * d * d);
    }

    /// <summary>Smith's auxiliary function for GGX: <c>(-1 + sqrt(1 + alpha^2 tan^2)) / 2</c>.</summary>
    private static double Lambda(double cos, double alpha)
    {
        double tan2 = (1.0 - (cos * cos)) / (cos * cos);
        return (-1.0 + Math.Sqrt(1.0 + (alpha * alpha * tan2))) / 2.0;
    }

    /// <summary>The visibility, <c>G2 / (4 NoL NoV)</c> with the height-correlated <c>G2 = 1 / (1 + Lambda(v) + Lambda(l))</c>.</summary>
    public static double V(double nov, double nol, double alpha) => 1.0 / (1.0 + Lambda(nov, alpha) + Lambda(nol, alpha)) / (4.0 * nol * nov);

    /// <summary>Schlick's approximation of the Fresnel reflectance.</summary>
    public static double Schlick(double f0, double f90, double voh) => f0 + ((f90 - f0) * Math.Pow(1.0 - voh, 5.0));

    /// <summary>
    /// What the specular lobe reflects of a white environment seen at <paramref name="nov"/>: the integral of <c>F * D * V * NoL</c> over the directions of light. It is integrated over the half
    /// vector instead, where the lobe is narrow around the normal for a smooth surface: <c>dL = 4 VoH dH</c>, with <c>tan(theta_h) = alpha tan(u)</c> and <c>u</c> and the azimuth on a midpoint grid.
    /// </summary>
    public static double SpecularAlbedo(double f0, double f90, double nov, double alpha, int uSteps = 800, int phiSteps = 240)
    {
        double vx = Math.Sqrt(1.0 - (nov * nov));
        double sum = 0;
        for (int i = 0; i < uSteps; i++)
        {
            double u = (i + 0.5) / uSteps * (Math.PI / 2.0);
            double tan = alpha * Math.Tan(u);
            double theta = Math.Atan(tan);
            double cosTheta = Math.Cos(theta);
            double sinTheta = Math.Sin(theta);
            // d theta / d u for tan(theta) = alpha tan(u).
            double dTheta = alpha / (Math.Cos(u) * Math.Cos(u)) / (1.0 + (tan * tan));
            for (int j = 0; j < phiSteps; j++)
            {
                double phi = (j + 0.5) / phiSteps * (2.0 * Math.PI);
                double hx = sinTheta * Math.Cos(phi);
                double voh = (vx * hx) + (nov * cosTheta);
                double nol = (2.0 * voh * cosTheta) - nov;
                if (voh <= 0.0 || nol <= 0.0)
                {
                    continue;
                }

                double f = Schlick(f0, f90, voh);
                sum += f * D(cosTheta, alpha) * V(nov, nol, alpha) * nol * 4.0 * voh * sinTheta * dTheta * (Math.PI / 2.0 / uSteps) * (2.0 * Math.PI / phiSteps);
            }
        }

        return sum;
    }

    /// <summary>The albedo of a lobe whose Fresnel is 1: the integral of <c>D * V * NoL</c>.</summary>
    public static double Ess(double nov, double alpha) => SpecularAlbedo(1.0, 1.0, nov, alpha);
}
