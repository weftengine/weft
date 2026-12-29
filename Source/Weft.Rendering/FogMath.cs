using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>
/// The maths of <see cref="Fog"/> on the CPU: what the frame's record holds of it, and the twin of <c>fog.slang</c>, which the tests compare it with. The density of the fog is the same below a height and thins out by a factor
/// of e over each <see cref="Fog.Thickness"/> above it, and so is that of the air (above sea level): along a straight way both have an exact integral.
/// </summary>
public static class FogMath
{
    /// <summary>The distance that stands for the sky's, in metres.</summary>
    public const float Far = 1e7f;

    /// <summary>What a distance is called visible by: a black thing against the sky keeps 2 % of its contrast there (Koschmieder), which is a thickness of ln 50.</summary>
    public const float VisibilityThickness = 3.912f;

    /// <summary>The colour of a fog that says none (0, 0, 0): water droplets take almost nothing from the light.</summary>
    public static readonly Vector3 DefaultColor = new(0.95f, 0.95f, 0.95f);

    // The heights are used as floats, relative to the camera: past this the density is 0 (or the same everywhere) in any case.
    private const double HeightLimit = 1e6;

    /// <summary>What the shaders read of a fog (<c>FrameData::fog0</c> to <c>fog2</c>), for a camera at the height <paramref name="cameraHeight"/>. All zeros when there is nothing to draw; no value is ever NaN or infinite.</summary>
    /// <param name="fog">The scene's fog, or null.</param>
    /// <param name="cameraHeight">The camera's y in the world, in metres.</param>
    public static (Vector4 Density, Vector4 Color, Vector4 Air) Pack(Fog? fog, double cameraHeight)
    {
        if (fog is not { } f)
        {
            return default;
        }

        float density = float.IsFinite(f.Visibility) && f.Visibility > 0f ? VisibilityThickness / MathF.Max(f.Visibility, 0.01f) : 0f;
        float hidden = 1f - Unit(f.AlwaysVisible);
        float haze = float.IsFinite(f.Haze) ? Math.Clamp(f.Haze, 0f, 1000f) : 0f;
        if (hidden <= 0f)
        {
            density = 0f;
        }

        if (density <= 0f && haze <= 0f)
        {
            return default;
        }

        float falloff = float.IsFinite(f.Thickness) && f.Thickness > 0f ? 1f / MathF.Max(f.Thickness, 0.01f) : 0f;
        float above = Height(cameraHeight - (float.IsFinite(f.Height) ? f.Height : 0f));
        float start = float.IsFinite(f.StartDistance) ? Math.Clamp(f.StartDistance, 0f, Far) : 0f;
        Vector3 color = new(Unit(f.Color.X), Unit(f.Color.Y), Unit(f.Color.Z));
        if (color == Vector3.Zero)
        {
            color = DefaultColor;
        }

        float glow = float.IsFinite(f.SunGlow) ? Math.Clamp(f.SunGlow, 0f, 0.95f) : 0f;
        return (new Vector4(density, falloff, above, start), new Vector4(color, hidden), new Vector4(glow, haze, Height(cameraHeight), 1f));
    }

    /// <summary>The mean relative density along a way that starts <paramref name="height"/> metres above where the air begins to thin out and ends <paramref name="rise"/> metres higher (<c>fogMeanDensity</c>).</summary>
    public static float MeanDensity(float height, float rise, float falloff)
    {
        if (MathF.Abs(falloff * rise) < 1e-2f)
        {
            return DensityAt(height + (0.5f * rise), falloff);
        }

        float low = MathF.Min(height, height + rise);
        float high = MathF.Max(height, height + rise);
        float below = MathF.Min(high, 0f) - MathF.Min(low, 0f);
        float above = MathF.Max(high, 0f) - MathF.Max(low, 0f);
        return (below + (DensityAt(low, falloff) * (1f - MathF.Exp(-falloff * above)) / falloff)) / (high - low);
    }

    /// <summary>Henyey and Greenstein's phase function (<c>fogPhase</c>): the share of the light, per steradian, sent on at an angle whose cosine is <paramref name="cosine"/>.</summary>
    public static float Phase(float cosine, float g)
    {
        float d = MathF.Max(1f + (g * g) - (2f * g * cosine), 1e-4f);
        return (1f - (g * g)) / (4f * MathF.PI * d * MathF.Sqrt(d));
    }

    /// <summary>The share of the light that crosses <paramref name="distance"/> metres of a fog (without the haze) from the camera in a direction that rises by <paramref name="slope"/> for each metre (<c>fogBetween</c>).</summary>
    public static float Transmittance(in Fog fog, double cameraHeight, float slope, float distance)
    {
        (Vector4 density, Vector4 color, _) = Pack(fog, cameraHeight);
        if (density.X <= 0f)
        {
            return 1f;
        }

        float skipped = MathF.Min(density.W, distance);
        float length = distance - skipped;
        float thickness = density.X * length * MeanDensity(density.Z + (slope * skipped), slope * length, density.Y);
        return 1f - MathF.Min(color.W * (1f - MathF.Exp(-thickness)), 0.999999f);
    }

    private static float DensityAt(float h, float k) => h <= 0f ? 1f : MathF.Exp(-k * h);

    private static float Unit(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    private static float Height(double value) => (float)Math.Clamp(value, -HeightLimit, HeightLimit);
}
