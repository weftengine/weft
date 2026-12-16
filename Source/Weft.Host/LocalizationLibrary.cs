using System;
using System.Globalization;
using Weft.Content.Localization;
using Weft.Reflection;

namespace Weft.Host;

/// <summary>
/// Runtime localization and string-table lookup, exposed to Luau scripts as the <c>loc</c> global.
/// </summary>
[WeftClass]
public sealed partial class LocalizationLibrary : EngineObject
{
    private readonly StringTables _tables;
    private string _language;

    /// <summary>Creates a localization library backed by <paramref name="tables"/>.</summary>
    public LocalizationLibrary(StringTables tables, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(tables);
        _tables = tables;
        _language = !string.IsNullOrWhiteSpace(language) ? language : tables.DefaultLanguage;
    }

    /// <summary>Active language tag (e.g. <c>"en"</c>, <c>"fr-CA"</c>). Setting it emits <see cref="LanguageChanged"/>.</summary>
    [Property]
    public string Language
    {
        get => _language;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            string trimmed = value.Trim();
            if (!string.Equals(_language, trimmed, StringComparison.Ordinal))
            {
                _language = trimmed;
                LanguageChanged.Emit(_language);
            }
        }
    }

    /// <summary>Emitted when <see cref="Language"/> changes.</summary>
    [Signal]
    public Signal<string> LanguageChanged { get; } = new();

    /// <summary>Returns the localized string for <paramref name="id"/>, or <paramref name="id"/> if missing.</summary>
    [Method]
    public string Tr(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return string.Empty;
        }

        return _tables.Get(_language, id) is { } text
            ? StringFormatter.Format(text, null)
            : id;
    }

    /// <summary>Returns the pluralized string for <paramref name="id"/> and <paramref name="count"/>, formatting <c>{count}</c>.</summary>
    [Method]
    public string TrPlural(string id, double count)
    {
        if (string.IsNullOrEmpty(id))
        {
            return string.Empty;
        }

        PluralCategory category = PluralRules.Select(_language, count);
        return _tables.Get(_language, id, category) is { } text
            ? StringFormatter.Format(text, "count", count.ToString(CultureInfo.InvariantCulture))
            : id;
    }

    /// <summary>Returns the localized string for <paramref name="id"/> with <c>{key}</c> replaced by <paramref name="value"/>.</summary>
    [Method]
    public string TrFormat(string id, string key, string value)
    {
        if (string.IsNullOrEmpty(id))
        {
            return string.Empty;
        }

        return _tables.Get(_language, id) is { } text
            ? StringFormatter.Format(text, key ?? string.Empty, value ?? string.Empty)
            : id;
    }

    /// <summary>Returns whether <paramref name="id"/> exists in the active language fallback chain.</summary>
    [Method]
    public bool Has(string id) => !string.IsNullOrEmpty(id) && _tables.Find(_language, id) is not null;

    /// <summary>Returns the number of loaded languages.</summary>
    [Method]
    public int LanguageCount() => _tables.Languages.Count;

    /// <summary>Returns the language tag at <paramref name="index"/>, or empty string.</summary>
    [Method]
    public string LanguageAt(int index) =>
        index >= 0 && index < _tables.Languages.Count ? _tables.Languages[index] : string.Empty;
}
