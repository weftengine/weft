using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.FileSystem;
using Weft.Content.Packages;
using Weft.Core.Logging;

namespace Weft.Content.Localization;

/// <summary>An id that a table replaced: the entry of <see cref="Id"/> in <see cref="Language"/> that <see cref="PreviousSource"/> gave is now the one <see cref="Source"/> gives.</summary>
/// <param name="Language">The language of the tables.</param>
/// <param name="Id">The id of the entry.</param>
/// <param name="PreviousSource">What the table that was replaced was added as (a package id).</param>
/// <param name="Source">What the table that replaced it was added as.</param>
public readonly record struct StringOverride(string Language, string Id, string PreviousSource, string Source);

/// <summary>
/// The strings of a game: the tables of every package, merged. Tables of one language are added in the order the packages load, and a later table's entry replaces an earlier one of the same id (the whole
/// entry: its plural forms and its note go with it), so a mod or a patch package changes a string by naming its id again; what a table replaces is reported (<see cref="Overrides"/>, and in the log at
/// the debug level for each id and at the information level for each table). Entries of other ids are kept, so a table may hold only what it changes.
/// <para>
/// A lookup goes along a fallback chain (<see cref="Chain"/>): the language asked for, the language it is a kind of (<c>pt-BR</c>, then <c>pt</c>), then the game's default language
/// (<see cref="DefaultLanguage"/>, and the language it is a kind of), which is <c>en</c> when the game does not name one. This is the data structure and the merge only: choosing the language of the player and
/// filling placeholders in are done by the code that shows text. Adding tables is for one thread at a time; reading is safe from several once the adding is done.
/// </para>
/// </summary>
public sealed class StringTables
{
    /// <summary>The language a game that names none falls back to.</summary>
    public const string FallbackLanguage = "en";

    private const string LogCategory = "Strings";

    private readonly Dictionary<string, Language> _languages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<StringOverride> _overrides = [];
    private readonly List<string> _problems = [];

    /// <summary>The tables of a game whose default language is <paramref name="defaultLanguage"/>.</summary>
    /// <param name="defaultLanguage">The language the texts fall back to last (the game manifest's default language), or null for <see cref="FallbackLanguage"/>.</param>
    /// <exception cref="ArgumentException">The language is not a valid tag (<see cref="StringTable.IsValidLanguage"/>).</exception>
    public StringTables(string? defaultLanguage = null)
    {
        if (defaultLanguage is not null && !StringTable.IsValidLanguage(defaultLanguage))
        {
            throw new ArgumentException($"'{StringText.Shorten(defaultLanguage)}' is not a language tag.", nameof(defaultLanguage));
        }

        DefaultLanguage = defaultLanguage ?? FallbackLanguage;
    }

    private sealed class Language(string tag)
    {
        public string Tag { get; } = tag;

        public Dictionary<string, (StringEntry Entry, string Source)> Entries { get; } = new(StringComparer.Ordinal);

        public List<string> Order { get; } = [];
    }

    /// <summary>The language a text falls back to when neither the language asked for nor the one it is a kind of has it.</summary>
    public string DefaultLanguage { get; }

    /// <summary>The languages that have a table, in alphabetical order.</summary>
    public IReadOnlyList<string> Languages => [.. _languages.Values.Select(l => l.Tag).Order(StringComparer.Ordinal)];

    /// <summary>Everything a table replaced, in the order of the adding.</summary>
    public IReadOnlyList<StringOverride> Overrides => _overrides;

    /// <summary>What <see cref="Load(VirtualFileSystem, IEnumerable{ValueTuple{string, string}}, string?)"/> could not read, each as a message that names the file; the tables that were fine are in.</summary>
    public IReadOnlyList<string> Problems => _problems;

    // ---- Merging ------------------------------------------------------------------------------------------------------------------

    /// <summary>Adds <paramref name="table"/> after the tables added before it: its entries replace those of the same language and id.</summary>
    /// <param name="source">What the table comes from, for the report (a package id, a path).</param>
    /// <param name="table">The table.</param>
    /// <returns>The entries that replaced earlier ones, in the order of the table.</returns>
    public IReadOnlyList<StringOverride> Add(string source, StringTable table)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(table);
        if (!_languages.TryGetValue(table.Language, out Language? language))
        {
            language = new Language(table.Language);
            _languages.Add(table.Language, language);
        }

        var replaced = new List<StringOverride>();
        foreach (StringEntry entry in table.Entries)
        {
            if (language.Entries.TryGetValue(entry.Id, out (StringEntry Entry, string Source) before))
            {
                replaced.Add(new StringOverride(language.Tag, entry.Id, before.Source, source));
            }
            else
            {
                language.Order.Add(entry.Id);
            }

            language.Entries[entry.Id] = (entry, source);
        }

        _overrides.AddRange(replaced);
        foreach (StringOverride item in replaced)
        {
            Log.Debug(LogCategory, $"'{item.Id}' of {item.Language} from {item.Source} replaces the one from {item.PreviousSource}.");
        }

        if (replaced.Count > 0)
        {
            Log.Info(LogCategory, $"{source} replaces {replaced.Count} string{(replaced.Count == 1 ? "" : "s")} of {table.Language}.");
        }

        return replaced;
    }

    /// <summary>
    /// Reads the <c>.wloc</c> files under each folder (in subfolders too, in the order of their paths) and adds them folder after folder: <paramref name="folders"/> is in the order the packages load. A file that
    /// cannot be read is left out and named in <see cref="Problems"/> and in the log; it does not stop the others.
    /// </summary>
    /// <param name="files">Where the folders are.</param>
    /// <param name="folders">Each source (a package id, for the report) with its folder (<c>mod://core/</c>).</param>
    /// <param name="defaultLanguage">The game's default language, or null for <see cref="FallbackLanguage"/>.</param>
    public static StringTables Load(VirtualFileSystem files, IEnumerable<(string Source, string Folder)> folders, string? defaultLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(folders);
        var tables = new StringTables(defaultLanguage);
        foreach ((string source, string folder) in folders)
        {
            if (!files.DirectoryExists(folder))
            {
                continue;
            }

            List<string> found;
            try
            {
                found = files.EnumerateFiles(folder, "*", recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                tables._problems.Add($"{folder}: {e.Message}");
                Log.Warn(LogCategory, $"the strings of {source} are left out: {e.Message}");
                continue;
            }

            foreach (string path in found.Where(Assets.AssetFormats.Strings.Matches).Order(StringComparer.Ordinal))
            {
                try
                {
                    tables.Add(source, StringTable.Load(files, path));
                }
                catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
                {
                    tables._problems.Add(e.Message);
                    Log.Warn(LogCategory, $"{path} is left out: {e.Message}");
                }
            }
        }

        return tables;
    }

    /// <summary>The tables of the packages in <paramref name="packages"/>, each package's <c>.wloc</c> files in the order the packages load (a package that loads later replaces what an earlier one says).</summary>
    /// <param name="files">The file system the packages are mounted in.</param>
    /// <param name="packages">The packages that loaded.</param>
    /// <param name="defaultLanguage">The game's default language, or null for <see cref="FallbackLanguage"/>.</param>
    public static StringTables Load(VirtualFileSystem files, PackageSet packages, string? defaultLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(packages);
        return Load(files, packages.LoadOrder.Select(p => (p.Id, PackageSet.Address(p, ""))), defaultLanguage);
    }

    // ---- Lookup -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The languages a lookup for <paramref name="language"/> tries, in order: the language itself, the language it is a kind of and so on (<c>zh-Hans-CN</c>, <c>zh-Hans</c>, <c>zh</c>), then the same for
    /// <see cref="DefaultLanguage"/>, each once. Of a tag with more than a language, a script and a region only those three parts are looked at. An underscore in the tag counts as a hyphen (<c>pt_BR</c>, as a system writes it), and case does not matter.
    /// </summary>
    public IReadOnlyList<string> Chain(string language)
    {
        ArgumentNullException.ThrowIfNull(language);
        var chain = new List<string>(4);

        // A table's language has three parts at most: what comes after them can only be cut off, however long it is.
        ReadOnlySpan<char> tag = language;
        for (int at = 0, parts = 0; at < tag.Length; at++)
        {
            if (tag[at] is '-' or '_' && ++parts == 3)
            {
                tag = tag[..at];
            }
        }

        Extend(chain, tag.ToString().Replace('_', '-'));
        Extend(chain, DefaultLanguage);
        return chain;
    }

    private static void Extend(List<string> chain, string tag)
    {
        for (string? current = tag; current is not null; current = StringTable.BaseLanguage(current))
        {
            if (!chain.Contains(current, StringComparer.OrdinalIgnoreCase))
            {
                chain.Add(current);
            }
        }
    }

    /// <summary>The entry for <paramref name="id"/> in the first language of <see cref="Chain"/> that has it, or null.</summary>
    public StringEntry? Find(string language, string id) => Find(language, id, out _);

    private StringEntry? Find(string language, string id, out string foundIn)
    {
        ArgumentNullException.ThrowIfNull(id);
        foreach (string tag in Chain(language))
        {
            if (_languages.TryGetValue(tag, out Language? table) && table.Entries.TryGetValue(id, out (StringEntry Entry, string Source) found))
            {
                foundIn = tag;
                return found.Entry;
            }
        }

        foundIn = "";
        return null;
    }

    /// <summary>The text of <paramref name="id"/> for <paramref name="language"/> (the <c>other</c> form of a plural entry), by <see cref="Chain"/>, or null when no language of it has the id.</summary>
    public string? Get(string language, string id) => Find(language, id)?.Text;

    /// <summary>The text of <paramref name="id"/> for the plural <paramref name="category"/>, by <see cref="Chain"/>: the form of that category, or <c>other</c> when the entry has none for it. Which category a number has is not decided here.</summary>
    public string? Get(string language, string id, PluralCategory category) => Find(language, id)?.Form(category);

    /// <summary>The text of <paramref name="id"/> for the number <paramref name="count"/>, by <see cref="Chain"/>: the form that the language the text is in uses for it (<see cref="PluralRules"/>), which is not the language asked for when that one has no text for the id.</summary>
    public string? Get(string language, string id, double count) => Find(language, id, out string foundIn) is { } entry ? entry.Form(PluralRules.Select(foundIn, count)) : null;

    /// <summary>The ids of <paramref name="language"/> itself (no fallback), in the order they were first added.</summary>
    public IReadOnlyList<string> Ids(string language) => _languages.TryGetValue(language, out Language? table) ? table.Order : [];

    /// <summary>Which source gave the entry of <paramref name="id"/> in <paramref name="language"/> itself (no fallback), or null when it has none.</summary>
    public string? SourceOf(string language, string id) =>
        _languages.TryGetValue(language, out Language? table) && table.Entries.TryGetValue(id, out (StringEntry Entry, string Source) found) ? found.Source : null;
}
