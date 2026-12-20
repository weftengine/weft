using System;
using System.Globalization;
using Weft.Native.CImGui;

namespace Weft.Editor.Themes;

/// <summary>
/// A colour of the editor's palette: red, green, blue and alpha, each from 0 to 1, not premultiplied. It is plain data (nothing here needs a Dear ImGui context), so that a palette can be checked in a test:
/// <see cref="Contrast"/> measures how well one colour reads on another, <see cref="Over"/> flattens a see-through colour onto its ground.
/// </summary>
/// <param name="R">Red, 0 to 1.</param>
/// <param name="G">Green, 0 to 1.</param>
/// <param name="B">Blue, 0 to 1.</param>
/// <param name="A">Opacity, 0 (clear) to 1 (solid).</param>
public readonly record struct ThemeColor(float R, float G, float B, float A = 1f)
{
    /// <summary>A solid colour from <c>0xRRGGBB</c>.</summary>
    public static ThemeColor Hex(uint rgb) => Hex(rgb, 1f);

    /// <summary>A colour from <c>0xRRGGBB</c> and an opacity.</summary>
    public static ThemeColor Hex(uint rgb, float alpha) => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);

    /// <summary>A colour from components that may lie outside 0 to 1 (a colour picker, a typed value): each one is clamped, and NaN becomes 0.</summary>
    public static ThemeColor Clamped(float r, float g, float b, float a = 1f) => new(Clamp01(r), Clamp01(g), Clamp01(b), Clamp01(a));

    /// <summary>
    /// Reads <c>#RRGGBB</c> or <c>#RGB</c> (the <c>#</c> is optional, case does not matter) as a solid colour. False, with <paramref name="color"/> left at black, for anything else: that is how a hand-edited preferences file with a
    /// broken accent falls back to the default.
    /// </summary>
    public static bool TryParse(string? text, out ThemeColor color)
    {
        color = default;
        if (text is null)
        {
            return false;
        }

        ReadOnlySpan<char> digits = text.AsSpan().Trim();
        if (digits.Length > 0 && digits[0] == '#')
        {
            digits = digits[1..];
        }

        if (digits.Length == 3)
        {
            Span<char> wide = stackalloc char[6] { digits[0], digits[0], digits[1], digits[1], digits[2], digits[2] };
            return TryParseSix(wide, out color);
        }

        return digits.Length == 6 && TryParseSix(digits, out color);
    }

    private static bool TryParseSix(ReadOnlySpan<char> digits, out ThemeColor color)
    {
        color = default;
        if (!uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
        {
            return false;
        }

        color = Hex(rgb);
        return true;
    }

    /// <summary>The colour as <c>#RRGGBB</c> (the opacity is not written).</summary>
    public string ToHex() => string.Create(CultureInfo.InvariantCulture, $"#{Byte(R):X2}{Byte(G):X2}{Byte(B):X2}");

    /// <summary>The same colour with another opacity.</summary>
    public ThemeColor WithAlpha(float alpha) => this with { A = Clamp01(alpha) };

    /// <summary>The colour as <see cref="ImVec4"/>, for the widgets and style colours that take one.</summary>
    public ImVec4 ToImVec4() => new() { X = R, Y = G, Z = B, W = A };

    /// <summary>The colour as <see cref="System.Numerics.Vector4"/>, for <c>Ui.TextColored</c>.</summary>
    public System.Numerics.Vector4 ToVector4() => new(R, G, B, A);

    /// <summary>The colour as <c>0xAABBGGRR</c>, what the draw lists and the node editor take.</summary>
    public uint ToAbgr() => ((uint)Byte(A) << 24) | ((uint)Byte(B) << 16) | ((uint)Byte(G) << 8) | Byte(R);

    private static byte Byte(float channel) => (byte)Math.Round(Clamp01(channel) * 255f);

    /// <summary>What this colour looks like drawn on <paramref name="ground"/> (the ground's own opacity is ignored: it is taken as solid). A solid colour is itself.</summary>
    public ThemeColor Over(ThemeColor ground) => new(
        (R * A) + (ground.R * (1f - A)),
        (G * A) + (ground.G * (1f - A)),
        (B * A) + (ground.B * (1f - A)),
        1f);

    /// <summary>The colour a fraction of the way (0 to 1) to <paramref name="other"/>, in each channel, opacity included.</summary>
    public ThemeColor Mix(ThemeColor other, float amount)
    {
        float t = Clamp01(amount);
        return new(R + ((other.R - R) * t), G + ((other.G - G) * t), B + ((other.B - B) * t), A + ((other.A - A) * t));
    }

    /// <summary>The relative luminance (WCAG): 0 for black, 1 for white. The opacity is ignored.</summary>
    public double Luminance => (0.2126 * Linear(R)) + (0.7152 * Linear(G)) + (0.0722 * Linear(B));

    private static double Linear(float channel)
    {
        double c = Clamp01(channel);
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>
    /// The contrast ratio (WCAG) between two solid colours, from 1 (the same) to 21 (black on white). Text should have 4.5 or more against its ground, large or disabled text and the lines of a control 3 or more. A see-through
    /// colour has to be flattened with <see cref="Over"/> first.
    /// </summary>
    public static double Contrast(ThemeColor a, ThemeColor b)
    {
        double high = Math.Max(a.Luminance, b.Luminance);
        double low = Math.Min(a.Luminance, b.Luminance);
        return (high + 0.05) / (low + 0.05);
    }

    /// <summary>The colour in hue, saturation and lightness (0 to 1 each; the hue in turns).</summary>
    public (float H, float S, float L) ToHsl()
    {
        float max = Math.Max(R, Math.Max(G, B));
        float min = Math.Min(R, Math.Min(G, B));
        float l = (max + min) * 0.5f;
        float d = max - min;
        if (d < 1e-6f)
        {
            return (0f, 0f, l);
        }

        float s = d / (1f - Math.Abs((2f * l) - 1f));
        float h;
        if (max == R)
        {
            h = ((G - B) / d) % 6f;
        }
        else if (max == G)
        {
            h = ((B - R) / d) + 2f;
        }
        else
        {
            h = ((R - G) / d) + 4f;
        }

        h /= 6f;
        return (h < 0f ? h + 1f : h, Clamp01(s), l);
    }

    /// <summary>A solid colour from hue, saturation and lightness (see <see cref="ToHsl"/>); each is clamped.</summary>
    public static ThemeColor FromHsl(float h, float s, float l, float alpha = 1f)
    {
        h -= MathF.Floor(h);
        s = Clamp01(s);
        l = Clamp01(l);
        float c = (1f - Math.Abs((2f * l) - 1f)) * s;
        float x = c * (1f - Math.Abs((h * 6f % 2f) - 1f));
        float m = l - (c * 0.5f);
        (float r, float g, float b) = (int)(h * 6f) switch
        {
            0 => (c, x, 0f),
            1 => (x, c, 0f),
            2 => (0f, c, x),
            3 => (0f, x, c),
            4 => (x, 0f, c),
            _ => (c, 0f, x),
        };
        return Clamped(r + m, g + m, b + m, alpha);
    }

    /// <summary>The colour with its lightness moved by <paramref name="lightness"/> (negative: darker) and its saturation scaled by <paramref name="saturation"/>.</summary>
    public ThemeColor Shift(float lightness, float saturation = 1f)
    {
        (float h, float s, float l) = ToHsl();
        return FromHsl(h, s * saturation, l + lightness, A);
    }

    /// <summary>
    /// The colour, moved towards black or white (whichever is further from <paramref name="ground"/>) in small steps until it has at least <paramref name="ratio"/> contrast against <paramref name="ground"/>; a colour that
    /// already has it is returned as it is. This keeps a custom accent visible in every theme.
    /// </summary>
    public ThemeColor EnsureContrast(ThemeColor ground, double ratio)
    {
        ThemeColor solid = this with { A = 1f };
        if (Contrast(solid, ground) >= ratio)
        {
            return this;
        }

        ThemeColor extreme = ground.Luminance > 0.18 ? new ThemeColor(0f, 0f, 0f) : new ThemeColor(1f, 1f, 1f);
        for (int step = 1; step <= 40; step++)
        {
            ThemeColor candidate = solid.Mix(extreme, step / 40f);
            if (Contrast(candidate, ground) >= ratio)
            {
                return candidate.WithAlpha(A);
            }
        }

        return extreme.WithAlpha(A);
    }

    private static float Clamp01(float value) => float.IsNaN(value) ? 0f : Math.Clamp(value, 0f, 1f);
}
