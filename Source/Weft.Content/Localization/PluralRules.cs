using System;

namespace Weft.Content.Localization;

/// <summary>
/// Selects the CLDR <see cref="PluralCategory"/> for a language tag and numeric count.
/// </summary>
public static class PluralRules
{
    /// <summary>Returns the <see cref="PluralCategory"/> for <paramref name="count"/> in <paramref name="language"/>.</summary>
    public static PluralCategory Select(string language, double count)
    {
        if (string.IsNullOrWhiteSpace(language) || !double.IsFinite(count))
        {
            return PluralCategory.Other;
        }

        string tag = language.Replace('_', '-').Trim().ToLowerInvariant();
        if (tag == "pt-br")
        {
            return count >= 0.0 && count < 2.0 ? PluralCategory.One : PluralCategory.Other;
        }

        int dash = tag.IndexOf('-');
        string primary = dash >= 0 ? tag[..dash] : tag;

        bool isInt = count == Math.Truncate(count);
        long i = isInt ? (long)Math.Abs(count) : 0;

        switch (primary)
        {
            case "ja" or "zh" or "ko" or "vi" or "th" or "id" or "ms":
                return PluralCategory.Other;

            case "fr":
                return count >= 0.0 && count < 2.0 ? PluralCategory.One : PluralCategory.Other;

            case "ru" or "uk" or "sr" or "hr" or "bs":
                if (!isInt)
                {
                    return PluralCategory.Other;
                }

                if (i % 10 == 1 && i % 100 != 11)
                {
                    return PluralCategory.One;
                }

                if (i % 10 >= 2 && i % 10 <= 4 && (i % 100 < 12 || i % 100 > 14))
                {
                    return PluralCategory.Few;
                }

                return PluralCategory.Many;

            case "pl":
                if (!isInt)
                {
                    return PluralCategory.Other;
                }

                if (i == 1)
                {
                    return PluralCategory.One;
                }

                if (i % 10 >= 2 && i % 10 <= 4 && (i % 100 < 12 || i % 100 > 14))
                {
                    return PluralCategory.Few;
                }

                return PluralCategory.Many;

            case "cs" or "sk":
                if (!isInt)
                {
                    return PluralCategory.Other;
                }

                if (i == 1)
                {
                    return PluralCategory.One;
                }

                return i >= 2 && i <= 4 ? PluralCategory.Few : PluralCategory.Other;

            case "ar":
                if (count == 0.0)
                {
                    return PluralCategory.Zero;
                }

                if (count == 1.0)
                {
                    return PluralCategory.One;
                }

                if (count == 2.0)
                {
                    return PluralCategory.Two;
                }

                if (!isInt)
                {
                    return PluralCategory.Other;
                }

                long mod100 = i % 100;
                if (mod100 >= 3 && mod100 <= 10)
                {
                    return PluralCategory.Few;
                }

                return mod100 >= 11 && mod100 <= 99 ? PluralCategory.Many : PluralCategory.Other;

            default:
                return count == 1.0 ? PluralCategory.One : PluralCategory.Other;
        }
    }
}
