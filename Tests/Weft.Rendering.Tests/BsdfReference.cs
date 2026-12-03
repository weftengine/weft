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

    /// <summary>
    /// Smith's Lambda for the anisotropic GGX (Heitz 2014): <c>(-1 + sqrt(1 + (alphaT^2 x^2 + alphaB^2 y^2) / z^2)) / 2</c> for the direction (x, y, z) in the frame of the tangent, the bitangent and the
    /// normal.
    /// </summary>
    private static double LambdaAniso(double x, double y, double z, double alphaT, double alphaB) =>
        (-1.0 + Math.Sqrt(1.0 + (((alphaT * alphaT * x * x) + (alphaB * alphaB * y * y)) / (z * z)))) / 2.0;

    /// <summary>The anisotropic visibility, <c>G2 / (4 NoL NoV)</c> with the height-correlated <c>G2 = 1 / (1 + Lambda(v) + Lambda(l))</c>; the directions are in the surface's frame.</summary>
    public static double VAniso(double[] v, double[] l, double alphaT, double alphaB) =>
        1.0 / (1.0 + LambdaAniso(v[0], v[1], v[2], alphaT, alphaB) + LambdaAniso(l[0], l[1], l[2], alphaT, alphaB)) / (4.0 * l[2] * v[2]);

    /// <summary>
    /// The anisotropic GGX distribution in its tangent form: for the half vector at the angle theta from the normal and the azimuth phi from the tangent,
    /// <c>1 / (pi alphaT alphaB cos^4 theta (1 + tan^2 theta (cos^2 phi / alphaT^2 + sin^2 phi / alphaB^2))^2)</c>.
    /// </summary>
    public static double DAniso(double theta, double phi, double alphaT, double alphaB)
    {
        double cos = Math.Cos(theta);
        double tan2 = Math.Tan(theta) * Math.Tan(theta);
        double q = 1.0 + (tan2 * (((Math.Cos(phi) * Math.Cos(phi)) / (alphaT * alphaT)) + ((Math.Sin(phi) * Math.Sin(phi)) / (alphaB * alphaB))));
        return 1.0 / (Math.PI * alphaT * alphaB * Math.Pow(cos, 4.0) * q * q);
    }

    /// <summary>
    /// The albedo of an anisotropic lobe whose Fresnel is 1, seen from <paramref name="nov"/> at the azimuth <paramref name="viewAzimuth"/> from the tangent: <c>integral of D * V * NoL dL</c> with
    /// <c>dL = 4 VoH dH</c>, integrated over the half vector in the coordinates in which the distribution is round: the slopes of the half vector are <c>(alphaT rho cos psi, alphaB rho sin psi)</c>, so
    /// <c>D dH = rho / (pi (1 + rho^2)^2) sqrt(1 + tan^2 theta) drho dpsi</c>, with <c>rho = tan u</c> and <c>u</c> and <c>psi</c> on a midpoint grid. (A grid in the azimuth of the half vector itself
    /// misses the blade of a very stretched lobe, whose width in the azimuth is about alphaB / alphaT.)
    /// </summary>
    public static double AnisotropicEss(double nov, double viewAzimuth, double alphaT, double alphaB, int uSteps = 600, int phiSteps = 360)
    {
        double sinV = Math.Sqrt(1.0 - (nov * nov));
        double[] v = [sinV * Math.Cos(viewAzimuth), sinV * Math.Sin(viewAzimuth), nov];
        double sum = 0;
        for (int j = 0; j < phiSteps; j++)
        {
            double psi = (j + 0.5) / phiSteps * (2.0 * Math.PI);
            for (int i = 0; i < uSteps; i++)
            {
                double u = (i + 0.5) / uSteps * (Math.PI / 2.0);
                double rho = Math.Tan(u);
                double drho = (Math.PI / 2.0 / uSteps) / (Math.Cos(u) * Math.Cos(u));
                double sx = alphaT * rho * Math.Cos(psi);
                double sy = alphaB * rho * Math.Sin(psi);
                double length = Math.Sqrt((sx * sx) + (sy * sy) + 1.0);
                double[] h = [sx / length, sy / length, 1.0 / length];
                double voh = (v[0] * h[0]) + (v[1] * h[1]) + (v[2] * h[2]);
                double[] l = [(2.0 * voh * h[0]) - v[0], (2.0 * voh * h[1]) - v[1], (2.0 * voh * h[2]) - v[2]];
                if (voh <= 0.0 || l[2] <= 0.0)
                {
                    continue;
                }

                double densityOverCos = rho / (Math.PI * Math.Pow(1.0 + (rho * rho), 2.0)) * length;      // D dH per drho dpsi: the 1 / cos(theta) is the length
                sum += densityOverCos * drho * (2.0 * Math.PI / phiSteps) * VAniso(v, l, alphaT, alphaB) * l[2] * 4.0 * voh;
            }
        }

        return sum;
    }

    /// <summary>The sheen distribution "Charlie" as Estevez and Kulla write it: <c>(2 + 1 / alpha) sin(theta)^(1 / alpha) / (2 pi)</c> with theta the angle between the normal and the half vector.</summary>
    public static double CharlieD(double theta, double alpha) => (2.0 + (1.0 / alpha)) * Math.Exp(Math.Log(Math.Sin(theta)) / alpha) / (2.0 * Math.PI);

    /// <summary>The sheen visibility of Neubelt and Pettineo, <c>1 / (4 (NoL + NoV - NoL NoV))</c>, at most 1.</summary>
    public static double NeubeltV(double nov, double nol) => Math.Min(1.0, 1.0 / (4.0 * (nol + nov - (nol * nov))));

    /// <summary>
    /// The albedo of the sheen lobe without its colour: <c>integral of D * V * NoL dL</c> over the hemisphere of light directions, on a midpoint grid in the angle from the normal and the azimuth (a plain
    /// quadrature, not the Monte-Carlo integration the table is made with).
    /// </summary>
    public static double SheenAlbedo(double nov, double alpha, int thetaSteps = 1000, int phiSteps = 720)
    {
        double sinV = Math.Sqrt(1.0 - (nov * nov));
        double sum = 0;
        for (int i = 0; i < thetaSteps; i++)
        {
            double theta = (i + 0.5) / thetaSteps * (Math.PI / 2.0);
            double nol = Math.Cos(theta);
            for (int j = 0; j < phiSteps; j++)
            {
                double phi = (j + 0.5) / phiSteps * (2.0 * Math.PI);
                double lx = Math.Sin(theta) * Math.Cos(phi);
                double ly = Math.Sin(theta) * Math.Sin(phi);
                double hx = lx + sinV;
                double hz = nol + nov;
                double length = Math.Sqrt((hx * hx) + (ly * ly) + (hz * hz));
                double thetaH = Math.Acos(Math.Min(1.0, hz / length));
                sum += CharlieD(thetaH, alpha) * NeubeltV(nov, nol) * nol * Math.Sin(theta) * (Math.PI / 2.0 / thetaSteps) * (2.0 * Math.PI / phiSteps);
            }
        }

        return sum;
    }
}
