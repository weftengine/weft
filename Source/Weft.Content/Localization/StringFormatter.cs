using System;
using System.Collections.Generic;
using System.Text;

namespace Weft.Content.Localization;

/// <summary>
/// Formats localized string templates containing <c>{name}</c> placeholders and <c>{{</c>/<c>}}</c> escaped braces.
/// </summary>
public static class StringFormatter
{
    /// <summary>Replaces <c>{name}</c> placeholders in <paramref name="template"/> using <paramref name="values"/>.</summary>
    public static string Format(string template, IReadOnlyDictionary<string, string>? values)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.IndexOfAny(['{', '}']) < 0)
        {
            return template;
        }

        var sb = new StringBuilder(template.Length);
        int i = 0;
        while (i < template.Length)
        {
            char c = template[i];
            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    sb.Append('{');
                    i += 2;
                    continue;
                }

                int close = template.IndexOf('}', i + 1);
                if (close > i + 1)
                {
                    string key = template.Substring(i + 1, close - i - 1);
                    if (values is not null && values.TryGetValue(key, out string? replacement))
                    {
                        sb.Append(replacement);
                    }
                    else
                    {
                        sb.Append('{').Append(key).Append('}');
                    }

                    i = close + 1;
                    continue;
                }
            }
            else if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                sb.Append('}');
                i += 2;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    /// <summary>Replaces a single <c>{key}</c> placeholder in <paramref name="template"/> without allocating a dictionary.</summary>
    public static string Format(string template, string key, string value)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        if (template.IndexOfAny(['{', '}']) < 0)
        {
            return template;
        }

        var sb = new StringBuilder(template.Length + value.Length);
        int i = 0;
        while (i < template.Length)
        {
            char c = template[i];
            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    sb.Append('{');
                    i += 2;
                    continue;
                }

                int close = template.IndexOf('}', i + 1);
                if (close > i + 1)
                {
                    ReadOnlySpan<char> span = template.AsSpan(i + 1, close - i - 1);
                    if (span.SequenceEqual(key.AsSpan()))
                    {
                        sb.Append(value);
                    }
                    else
                    {
                        sb.Append('{').Append(span).Append('}');
                    }

                    i = close + 1;
                    continue;
                }
            }
            else if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                sb.Append('}');
                i += 2;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }
}
