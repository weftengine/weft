using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>
/// The Earth's atmosphere as the sky shaders have it (<c>atmosphere_common.slang</c>, whose CPU twin this is), after Hillaire, <i>A Scalable and Production Ready Sky and Atmosphere Rendering Technique</i>
/// (2020): air that scatters by Rayleigh's law, haze that scatters forward and absorbs a little, and a layer of ozone that only absorbs. Lengths are in kilometres, altitudes above the ground.
/// The renderer uses <see cref="SunlightAt"/> to colour the sun's light by the air it came through.
/// </summary>
public static class AtmosphereMath
{
    /// <summary>The radius of the planet, km.</summary>
    public const float GroundRadius = 6360f;

    /// <summary>The altitude above which there is no air, km.</summary>
    public const float Height = 100f;

    /// <summary>The scattering of the air at sea level, per km (red, green, blue).</summary>
    public static readonly Vector3 RayleighScattering = new(5.802e-3f, 13.558e-3f, 33.1e-3f);

    /// <summary>The altitude over which the air thins by a factor of e, km.</summary>
    public const float RayleighScaleHeight = 8f;

    /// <summary>The scattering of the haze at sea level, per km.</summary>
    public const float MieScattering = 3.996e-3f;

    /// <summary>The absorption of the haze at sea level, per km.</summary>
    public const float MieAbsorption = 4.40e-3f;

    /// <summary>The altitude over which the haze thins by a factor of e, km.</summary>
    public const float MieScaleHeight = 1.2f;

    /// <summary>The absorption of ozone where there is most of it, per km.</summary>
    public static readonly Vector3 OzoneAbsorption = new(0.650e-3f, 1.881e-3f, 0.085e-3f);

    /// <summary>The altitude of the middle of the ozone layer, km.</summary>
    public const float OzoneCentre = 25f;

    /// <summary>How far above and below its middle the ozone layer reaches, km.</summary>
    public const float OzoneHalfWidth = 15f;

    /// <summary>The angle the sun's radius subtends, in radians.</summary>
    public const float SunAngularRadius = 0.004675f;

    /// <summary>The steps of the integration of the transmittance.</summary>
    public const int TransmittanceSteps = 40;

    /// <summary>The altitude, in km, the sky is seen from at a height of <paramref name="worldY"/> metres: the world's y = 0 is the ground, kept a metre above it and a metre under the top of the air.</summary>
    public static float AltitudeKm(double worldY) => (float)Math.Clamp(worldY / 1000.0, 0.001, Height - 0.001);

    /// <summary>What the air takes from a ray at an altitude, per km: scattered and absorbed.</summary>
    public static Vector3 Extinction(float altitude)
    {
        float rayleigh = MathF.Exp(-altitude / RayleighScaleHeight);
        float mie = MathF.Exp(-altitude / MieScaleHeight);
        float ozone = MathF.Max(0f, 1f - (MathF.Abs(altitude - OzoneCentre) / OzoneHalfWidth));
        return (RayleighScattering * rayleigh) + new Vector3((MieScattering + MieAbsorption) * mie) + (OzoneAbsorption * ozone);
    }

    // r^2 - R^2 for an altitude, without subtracting two large numbers.
    private static float HorizonTerm(float altitude) => altitude * ((2f * GroundRadius) + altitude);

    /// <summary>The cosine of the angle from straight up to the horizon, seen from an altitude: 0 on the ground, negative above it.</summary>
    public static float HorizonCosine(float altitude) => -MathF.Sqrt(HorizonTerm(altitude)) / (GroundRadius + altitude);

    /// <summary>Whether a ray that leaves an altitude at an angle (the cosine from straight up) hits the ground.</summary>
    public static bool HitsGround(float altitude, float mu)
    {
        float r = GroundRadius + altitude;
        return mu < 0f && (r * r * mu * mu) - HorizonTerm(altitude) >= 0f;
    }

    /// <summary>How far a ray goes before it leaves the air.</summary>
    public static float DistanceToTop(float altitude, float mu)
    {
        float r = GroundRadius + altitude;
        float discriminant = (r * r * mu * mu) + ((Height - altitude) * ((2f * GroundRadius) + Height + altitude));
        return MathF.Max(0f, (-r * mu) + MathF.Sqrt(MathF.Max(discriminant, 0f)));
    }

    /// <summary>The altitude a distance along a ray.</summary>
    public static float AltitudeAlong(float altitude, float mu, float distance)
    {
        float r = GroundRadius + altitude;
        float squared = HorizonTerm(altitude) + (distance * distance) + (2f * r * mu * distance); // the new r^2 - R^2
        return squared / (MathF.Sqrt((GroundRadius * GroundRadius) + squared) + GroundRadius);
    }

    /// <summary>
    /// The part of the light that gets through the air from an altitude to space, along a ray at <paramref name="mu"/> from straight up (<c>integrateTransmittance</c>); nothing for a ray that hits the ground. The
    /// steps are shorter near the start, where a ray that goes up has the most haze.
    /// </summary>
    public static Vector3 Transmittance(float altitude, float mu)
    {
        if (HitsGround(altitude, mu))
        {
            return Vector3.Zero;
        }

        float length = DistanceToTop(altitude, mu);
        Vector3 depth = Vector3.Zero;
        float from = 0f;
        for (int i = 0; i < TransmittanceSteps; i++)
        {
            float t = (i + 1) / (float)TransmittanceSteps;
            float to = length * t * t;
            depth += Extinction(AltitudeAlong(altitude, mu, 0.5f * (from + to))) * (to - from);
            from = to;
        }

        return new Vector3(MathF.Exp(-depth.X), MathF.Exp(-depth.Y), MathF.Exp(-depth.Z));
    }

    /// <summary>
    /// The part of the sun's light, as it is above the air, that reaches an altitude when the sun is at <paramref name="mu"/> from straight up (<c>sunTransmittance</c>): what the air lets through, times the part of
    /// the sun's disk above the horizon.
    /// </summary>
    public static Vector3 SunlightAt(float altitude, float mu)
    {
        float horizon = HorizonCosine(altitude);
        float sine = MathF.Sin(SunAngularRadius);
        float t = Math.Clamp((mu - horizon + sine) / (2f * sine), 0f, 1f);
        float visible = t * t * (3f - (2f * t));
        return visible <= 0f ? Vector3.Zero : Transmittance(altitude, MathF.Max(mu, horizon + 1e-4f)) * visible;
    }

    /// <summary>Where in the transmittance table (0 to 1 each) the ray from an altitude at <paramref name="mu"/> is: Bruneton's mapping, for rays that do not hit the ground.</summary>
    public static Vector2 TransmittanceUv(float altitude, float mu)
    {
        float horizon = MathF.Sqrt(HorizonTerm(Height));
        float rho = MathF.Sqrt(HorizonTerm(altitude));
        float shortest = Height - altitude;
        float longest = rho + horizon;
        float u = (DistanceToTop(altitude, mu) - shortest) / (longest - shortest);
        return new Vector2(Math.Clamp(u, 0f, 1f), Math.Clamp(rho / horizon, 0f, 1f));
    }

    /// <summary>The altitude and the angle's cosine of a place in the transmittance table (the inverse of <see cref="TransmittanceUv"/>).</summary>
    public static (float Altitude, float Mu) TransmittanceRay(Vector2 uv)
    {
        float horizon = MathF.Sqrt(HorizonTerm(Height));
        float rho = horizon * uv.Y;
        float altitude = rho * rho / (MathF.Sqrt((rho * rho) + (GroundRadius * GroundRadius)) + GroundRadius);
        float shortest = Height - altitude;
        float longest = rho + horizon;
        float distance = shortest + (uv.X * (longest - shortest));
        float mu = distance <= 0f ? 1f : ((horizon * horizon) - (rho * rho) - (distance * distance)) / (2f * (GroundRadius + altitude) * distance);
        return (altitude, Math.Clamp(mu, -1f, 1f));
    }

    /// <summary>
    /// Where in the sky-view table a direction is (<c>skyViewUv</c>): <c>u</c> by the angle around from the sun (dense near it), <c>v</c> by the angle from straight up, with the horizon in the middle and most texels
    /// near it.
    /// </summary>
    /// <param name="altitude">The altitude the sky is seen from.</param>
    /// <param name="zenithAngle">The angle from straight up, in radians.</param>
    /// <param name="azimuth">The angle around from the sun, 0 to pi.</param>
    public static Vector2 SkyViewUv(float altitude, float zenithAngle, float azimuth)
    {
        float horizon = MathF.Acos(HorizonCosine(altitude));
        float v;
        if (zenithAngle <= horizon)
        {
            v = 0.5f * (1f - MathF.Sqrt(MathF.Max(0f, 1f - (zenithAngle / horizon))));
        }
        else
        {
            v = 0.5f + (0.5f * MathF.Sqrt(Math.Clamp((zenithAngle - horizon) / (MathF.PI - horizon), 0f, 1f)));
        }

        return new Vector2(MathF.Sqrt(Math.Clamp(azimuth / MathF.PI, 0f, 1f)), v);
    }

    /// <summary>The angle from straight up and the angle around from the sun of a place in the sky-view table (the inverse of <see cref="SkyViewUv"/>).</summary>
    public static (float ZenithAngle, float Azimuth) SkyViewDirection(float altitude, Vector2 uv)
    {
        float horizon = MathF.Acos(HorizonCosine(altitude));
        float zenith;
        if (uv.Y <= 0.5f)
        {
            float s = 1f - (2f * uv.Y);
            zenith = horizon * (1f - (s * s));
        }
        else
        {
            float s = (2f * uv.Y) - 1f;
            zenith = horizon + (s * s * (MathF.PI - horizon));
        }

        return (zenith, uv.X * uv.X * MathF.PI);
    }
}
