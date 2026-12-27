using System;
using System.Globalization;

namespace Weft.Content.Localization;

/// <summary>
/// Selects the CLDR <see cref="PluralCategory"/> of a number in a language: the cardinal rules of every language that has forms of its own; a language not listed has <c>one</c> for 1 and <c>other</c> for the rest,
/// which is also what most of the listed ones without a case below do. The sign of a number does not matter, and a fraction counts with the decimals it is written with (1.5, not 1.50).
/// </summary>
public static class PluralRules
{
    /// <summary>Returns the <see cref="PluralCategory"/> for <paramref name="count"/> in <paramref name="language"/> (<c>pt-BR</c>, <c>pt_BR</c>; case does not matter).</summary>
    public static PluralCategory Select(string language, double count)
    {
        if (string.IsNullOrWhiteSpace(language) || !double.IsFinite(count))
        {
            return PluralCategory.Other;
        }

        // The operands of CLDR: the number, its integer part, how many decimals it is written with, and those as a number.
        double n = Math.Abs(count);
        double i = Math.Truncate(n);
        (int v, long f) = Decimals(n);
        double n10 = n % 10, n100 = n % 100, i10 = i % 10, i100 = i % 100;
        long f10 = f % 10, f100 = f % 100;
        bool whole = v == 0;

        ReadOnlySpan<char> tag = language.AsSpan().Trim();
        int end = tag.IndexOfAny('-', '_');
        ReadOnlySpan<char> primary = end >= 0 ? tag[..end] : tag;
        bool portugal = tag.Equals("pt-PT", StringComparison.OrdinalIgnoreCase) || tag.Equals("pt_PT", StringComparison.OrdinalIgnoreCase);
        switch (primary.Length <= 3 ? primary.ToString().ToLowerInvariant() : "")
        {
            // No forms at all.
            case "bm" or "bo" or "dz" or "hnj" or "id" or "ig" or "ii" or "ja" or "jbo" or "jv" or "kde" or "kea" or "km" or "ko" or "lkt" or "lo" or "ms" or "my" or "nqo" or "osa" or "sah" or "ses" or "sg" or "su"
                or "th" or "to" or "tpi" or "vi" or "wo" or "yo" or "yue" or "zh":
                return PluralCategory.Other;

            case "am" or "as" or "bn" or "doi" or "fa" or "gu" or "hi" or "kn" or "pcm" or "zu":
                return One(i == 0 || n == 1);

            case "ff" or "hy" or "kab":
                return One(i is 0 or 1);

            case "ak" or "bho" or "csw" or "guw" or "ln" or "mg" or "nso" or "pa" or "ti" or "wa":
                return One(n is 0 or 1);

            case "si":
                return One(n is 0 or 1 || (i == 0 && f == 1));

            case "tzm":
                return One(n is 0 or 1 || (whole && n is >= 11 and <= 99));

            case "da":
                return One(n == 1 || (f != 0 && i is 0 or 1));

            case "is":
                return One(whole ? i10 == 1 && i100 != 11 : f10 == 1 && f100 != 11);

            case "mk":
                return One((whole && i10 == 1 && i100 != 11) || (f10 == 1 && f100 != 11));

            case "ceb" or "fil" or "tl":
                return One(whole ? i is 1 or 2 or 3 || i10 is not (4 or 6 or 9) : f10 is not (4 or 6 or 9));

            // The languages that say "a million of".
            case "fr":
                return i is 0 or 1 ? PluralCategory.One : Millions();
            case "pt" when !portugal:
                return i is 0 or 1 ? PluralCategory.One : Millions();
            case "ca" or "es" or "it" or "lld" or "pt" or "scn" or "vec":
                return n == 1 ? PluralCategory.One : Millions();

            case "lv" or "prg":
                if (n10 == 0 || (whole && n100 is >= 11 and <= 19) || (v == 2 && f100 is >= 11 and <= 19))
                {
                    return PluralCategory.Zero;
                }

                return One((n10 == 1 && n100 != 11) || (v == 2 ? f10 == 1 && f100 != 11 : v != 0 && f10 == 1));

            case "lag":
                return n == 0 ? PluralCategory.Zero : One(i is 0 or 1);

            case "blo" or "ksh":
                return n == 0 ? PluralCategory.Zero : One(n == 1);

            case "he" or "iw":
                return whole && i == 2 ? PluralCategory.Two : One(n == 1 || (i == 0 && !whole));

            case "iu" or "naq" or "sat" or "se" or "sma" or "smi" or "smj" or "smn" or "sms":
                return n == 2 ? PluralCategory.Two : One(n == 1);

            case "shi":
                return i == 0 || n == 1 ? PluralCategory.One : whole && n <= 10 ? PluralCategory.Few : PluralCategory.Other;

            case "ro" or "mo":
                return n == 1 ? PluralCategory.One : !whole || n == 0 || n100 is >= 1 and <= 19 ? PluralCategory.Few : PluralCategory.Other;

            case "bs" or "hr" or "sh" or "sr":
                if ((whole && i10 == 1 && i100 != 11) || (f10 == 1 && f100 != 11))
                {
                    return PluralCategory.One;
                }

                return (whole && i10 is >= 2 and <= 4 && i100 is not (12 or 13 or 14)) || (f10 is >= 2 and <= 4 && f100 is not (12 or 13 or 14)) ? PluralCategory.Few : PluralCategory.Other;

            case "ru" or "uk" or "be":
                return !whole ? PluralCategory.Other
                    : i10 == 1 && i100 != 11 ? PluralCategory.One
                    : i10 is >= 2 and <= 4 && i100 is not (12 or 13 or 14) ? PluralCategory.Few
                    : PluralCategory.Many;

            case "pl":
                return !whole ? PluralCategory.Other
                    : i == 1 ? PluralCategory.One
                    : i10 is >= 2 and <= 4 && i100 is not (12 or 13 or 14) ? PluralCategory.Few
                    : PluralCategory.Many;

            case "cs" or "sk":
                return !whole ? PluralCategory.Many : i == 1 ? PluralCategory.One : i is 2 or 3 or 4 ? PluralCategory.Few : PluralCategory.Other;

            case "lt":
                return !whole ? PluralCategory.Many
                    : n100 is >= 11 and <= 19 || n10 == 0 ? PluralCategory.Other
                    : n10 == 1 ? PluralCategory.One : PluralCategory.Few;

            case "sl":
                return !whole ? PluralCategory.Few : i100 switch { 1 => PluralCategory.One, 2 => PluralCategory.Two, 3 or 4 => PluralCategory.Few, _ => PluralCategory.Other };

            case "dsb" or "hsb":
                return (whole ? i100 : f100) switch { 1 => PluralCategory.One, 2 => PluralCategory.Two, 3 or 4 => PluralCategory.Few, _ => PluralCategory.Other };

            case "ga":
                return !whole ? PluralCategory.Other : n switch { 1 => PluralCategory.One, 2 => PluralCategory.Two, >= 3 and <= 6 => PluralCategory.Few, >= 7 and <= 10 => PluralCategory.Many, _ => PluralCategory.Other };

            case "gd":
                return !whole ? PluralCategory.Other : n switch { 1 or 11 => PluralCategory.One, 2 or 12 => PluralCategory.Two, >= 3 and <= 19 => PluralCategory.Few, _ => PluralCategory.Other };

            case "gv":
                return !whole ? PluralCategory.Many
                    : i10 == 1 ? PluralCategory.One
                    : i10 == 2 ? PluralCategory.Two
                    : i % 20 == 0 ? PluralCategory.Few : PluralCategory.Other;

            case "br":
                return !whole ? PluralCategory.Other
                    : n10 == 1 && n100 is not (11 or 71 or 91) ? PluralCategory.One
                    : n10 == 2 && n100 is not (12 or 72 or 92) ? PluralCategory.Two
                    : n10 is 3 or 4 or 9 && n100 is not ((>= 10 and <= 19) or (>= 70 and <= 79) or (>= 90 and <= 99)) ? PluralCategory.Few
                    : n != 0 && n % 1_000_000 == 0 ? PluralCategory.Many : PluralCategory.Other;

            case "mt":
                return !whole ? PluralCategory.Other
                    : n == 1 ? PluralCategory.One
                    : n == 2 ? PluralCategory.Two
                    : n == 0 || n100 is >= 3 and <= 10 ? PluralCategory.Few
                    : n100 is >= 11 and <= 19 ? PluralCategory.Many : PluralCategory.Other;

            case "ar" or "ars":
                return !whole ? PluralCategory.Other
                    : n == 0 ? PluralCategory.Zero
                    : n == 1 ? PluralCategory.One
                    : n == 2 ? PluralCategory.Two
                    : n100 is >= 3 and <= 10 ? PluralCategory.Few
                    : n100 >= 11 ? PluralCategory.Many : PluralCategory.Other;

            case "cy":
                return n switch { 0 => PluralCategory.Zero, 1 => PluralCategory.One, 2 => PluralCategory.Two, 3 => PluralCategory.Few, 6 => PluralCategory.Many, _ => PluralCategory.Other };

            case "kw":
                return !whole ? PluralCategory.Other
                    : n == 0 ? PluralCategory.Zero
                    : n == 1 ? PluralCategory.One
                    : n100 is 2 or 22 or 42 or 62 or 82 || (n % 1000 == 0 && n % 100_000 is (>= 1000 and <= 20_000) or 40_000 or 60_000 or 80_000) || n % 1_000_000 == 100_000 ? PluralCategory.Two
                    : n100 is 3 or 23 or 43 or 63 or 83 ? PluralCategory.Few
                    : n100 is 1 or 21 or 41 or 61 or 81 ? PluralCategory.Many : PluralCategory.Other;

            default:
                return One(n == 1);
        }

        PluralCategory Millions() => whole && i != 0 && i % 1_000_000 == 0 ? PluralCategory.Many : PluralCategory.Other;
    }

    private static PluralCategory One(bool one) => one ? PluralCategory.One : PluralCategory.Other;

    // How many decimals the number is written with, and the decimals as a number: 1.05 has 2, and 5.
    private static (int Count, long Digits) Decimals(double n)
    {
        if (n == Math.Truncate(n))
        {
            return (0, 0);
        }

        Span<char> text = stackalloc char[400]; // a double has at most 309 digits before the point; the format writes 15 after it
        if (!n.TryFormat(text, out int length, "0.###############", CultureInfo.InvariantCulture) || text[..length].IndexOf('.') is not (>= 0 and int point))
        {
            return (0, 0);
        }

        ReadOnlySpan<char> decimals = text[(point + 1)..length];
        return (decimals.Length, long.Parse(decimals, NumberStyles.None, CultureInfo.InvariantCulture));
    }
}
