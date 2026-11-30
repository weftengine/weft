using System;
using System.Collections.Generic;
using System.Linq;

namespace Weft.Content.Localization;

/// <summary>
/// The plural categories of CLDR (<c>zero</c>, <c>one</c>, <c>two</c>, <c>few</c>, <c>many</c>, <c>other</c>). A language uses some of them: which number is in which category is the language's rule, and choosing
/// one is not the job of <see cref="StringTable"/>, which only stores the forms.
/// </summary>
public enum PluralCategory
{
    /// <summary>The category of zero, in the languages that have one (Arabic, Latvian).</summary>
    Zero,

    /// <summary>The singular, in most languages: 1, and in some languages also other numbers.</summary>
    One,

    /// <summary>The dual (Arabic, Slovenian).</summary>
    Two,

    /// <summary>A small number of things (Polish, Russian, Czech).</summary>
    Few,

    /// <summary>A large number of things (Arabic, Polish, Russian).</summary>
    Many,

    /// <summary>Everything else; every plural entry has it, and it is what a language with one form uses.</summary>
    Other,
}

/// <summary>One form of a plural entry: the text for a category.</summary>
/// <param name="Category">The plural category.</param>
/// <param name="Text">The text, with the same placeholders as the other forms of the entry.</param>
public readonly record struct PluralForm(PluralCategory Category, string Text);

/// <summary>
/// One entry of a <see cref="StringTable"/>: an id (the key the game asks for), a text, and the translator's note. An entry is either <b>simple</b> (one <see cref="Text"/>) or <b>plural</b> (a text for each
/// plural category the language uses, <see cref="Forms"/>, of which <see cref="PluralCategory.Other"/> is always one and is also the <see cref="Text"/>).
/// <para>
/// A text may hold placeholders, <c>{name}</c>, that the game fills in (a name starts with a letter or an underscore and goes on with letters, digits and underscores); <c>{{</c> and <c>}}</c> are a brace that is
/// not one. The braces must balance, and every form of a plural entry must use the same placeholders (<see cref="Placeholders"/>). The constructors refuse what breaks these rules and the limits of the format.
/// </para>
/// </summary>
public sealed class StringEntry
{
    /// <summary>The most characters an id has.</summary>
    public const int MaxIdLength = 128;

    /// <summary>The most characters a text (or one plural form) has.</summary>
    public const int MaxTextLength = 8192;

    /// <summary>The most characters a note has.</summary>
    public const int MaxNoteLength = 1024;

    /// <summary>The most characters a placeholder's name has.</summary>
    public const int MaxPlaceholderLength = 64;

    private readonly PluralForm[] _forms;

    /// <summary>An entry with one text.</summary>
    /// <param name="id">The key: letters, digits and <c>_ . : / -</c>, at most <see cref="MaxIdLength"/> characters, not starting with <c>.</c>, <c>:</c>, <c>/</c> or <c>-</c>.</param>
    /// <param name="text">The text, at most <see cref="MaxTextLength"/> characters, without control characters (a line break and a tab are fine) and without white space at either end (the file does not keep it).</param>
    /// <param name="note">A comment for the translator, at most <see cref="MaxNoteLength"/> characters.</param>
    /// <exception cref="ArgumentException">The id, the text or the note breaks a rule of the format (the message says which).</exception>
    public StringEntry(string id, string text, string note = "")
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(note);
        CheckId(id);
        CheckText(text, $"the text of '{id}'");
        CheckNote(note, id);
        Id = id;
        Text = text;
        Note = note;
        _forms = [];
        Placeholders = StringText.Placeholders(text, $"the text of '{id}'");
    }

    /// <summary>An entry with a text for each plural category.</summary>
    /// <param name="id">The key, as for a simple entry.</param>
    /// <param name="forms">The forms, each category once, <see cref="PluralCategory.Other"/> among them (at least one form, so a plural entry is never empty). They are kept in the order of the categories.</param>
    /// <param name="note">A comment for the translator.</param>
    /// <exception cref="ArgumentException">A rule is broken: a category twice, no <see cref="PluralCategory.Other"/>, forms that do not use the same placeholders, or what a simple entry's rules refuse.</exception>
    public StringEntry(string id, IEnumerable<PluralForm> forms, string note = "")
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(note);
        CheckId(id);
        CheckNote(note, id);
        PluralForm[] sorted = [.. forms.OrderBy(f => f.Category)];
        if (sorted.Length == 0)
        {
            throw new ArgumentException($"the plural entry '{id}' has no form: it needs at least {PluralCategory.Other.ToString().ToLowerInvariant()}.");
        }

        for (int i = 0; i < sorted.Length; i++)
        {
            if (!Enum.IsDefined(sorted[i].Category))
            {
                throw new ArgumentException($"the plural entry '{id}' has a form with a category that does not exist.");
            }

            string name = CategoryName(sorted[i].Category);
            if (i > 0 && sorted[i].Category == sorted[i - 1].Category)
            {
                throw new ArgumentException($"the plural entry '{id}' has the form '{name}' twice.");
            }

            ArgumentNullException.ThrowIfNull(sorted[i].Text);
            CheckText(sorted[i].Text, $"the '{name}' form of '{id}'");
        }

        if (sorted[^1].Category != PluralCategory.Other)
        {
            throw new ArgumentException($"the plural entry '{id}' has no 'other' form, which every plural entry needs.");
        }

        string[] expected = StringText.Placeholders(sorted[^1].Text, $"the 'other' form of '{id}'");
        foreach (PluralForm form in sorted)
        {
            string[] names = StringText.Placeholders(form.Text, $"the '{CategoryName(form.Category)}' form of '{id}'");
            if (!names.SequenceEqual(expected))
            {
                throw new ArgumentException($"the '{CategoryName(form.Category)}' form of '{id}' uses the placeholders {Describe(names)}, the 'other' form {Describe(expected)}: the forms of an entry use the same placeholders.");
            }
        }

        Id = id;
        Text = sorted[^1].Text;
        Note = note;
        _forms = sorted;
        Placeholders = expected;
    }

    /// <summary>The key the game asks for.</summary>
    public string Id { get; }

    /// <summary>The text of a simple entry; for a plural entry the <see cref="PluralCategory.Other"/> form, which is what a lookup without a number gives.</summary>
    public string Text { get; }

    /// <summary>The comment for the translator, or an empty string.</summary>
    public string Note { get; }

    /// <summary>Whether the entry has forms for plural categories (<see cref="Forms"/> is not empty).</summary>
    public bool IsPlural => _forms.Length > 0;

    /// <summary>The forms of a plural entry in the order of the categories, ending with <see cref="PluralCategory.Other"/>; empty for a simple entry.</summary>
    public IReadOnlyList<PluralForm> Forms => _forms;

    /// <summary>The names of the placeholders the text uses, each once, in alphabetical order (ordinal). A plural entry's forms all use these.</summary>
    public IReadOnlyList<string> Placeholders { get; }

    /// <summary>The text for <paramref name="category"/>: that form of a plural entry, or <see cref="PluralCategory.Other"/> when the entry has none for it; the text of a simple entry. Which category a number is in is not decided here.</summary>
    public string Form(PluralCategory category)
    {
        foreach (PluralForm form in _forms)
        {
            if (form.Category == category)
            {
                return form.Text;
            }
        }

        return Text;
    }

    /// <summary>The name of a category as the format writes it (<c>one</c>).</summary>
    public static string CategoryName(PluralCategory category) => category switch
    {
        PluralCategory.Zero => "zero",
        PluralCategory.One => "one",
        PluralCategory.Two => "two",
        PluralCategory.Few => "few",
        PluralCategory.Many => "many",
        PluralCategory.Other => "other",
        _ => category.ToString(),
    };

    /// <summary>The category a name of the format stands for, or false.</summary>
    public static bool TryParseCategory(string name, out PluralCategory category)
    {
        switch (name)
        {
            case "zero":
                category = PluralCategory.Zero;
                return true;
            case "one":
                category = PluralCategory.One;
                return true;
            case "two":
                category = PluralCategory.Two;
                return true;
            case "few":
                category = PluralCategory.Few;
                return true;
            case "many":
                category = PluralCategory.Many;
                return true;
            case "other":
                category = PluralCategory.Other;
                return true;
            default:
                category = default;
                return false;
        }
    }

    /// <summary>Whether <paramref name="id"/> is an id the format accepts.</summary>
    public static bool IsValidId(string id)
    {
        if (id.Length == 0 || id.Length > MaxIdLength || !IsAlphanumericOrUnderscore(id[0]))
        {
            return false;
        }

        foreach (char c in id)
        {
            if (!IsAlphanumericOrUnderscore(c) && c is not ('.' or ':' or '/' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAlphanumericOrUnderscore(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';

    private static void CheckId(string id)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"'{StringText.Shorten(id)}' is not a valid id: letters, digits and _ . : / - only, starting with a letter, a digit or an underscore, at most {MaxIdLength} characters.");
        }
    }

    private static void CheckText(string text, string what)
    {
        if (text.Length > MaxTextLength)
        {
            throw new ArgumentException($"{what} has {text.Length} characters, more than the {MaxTextLength} allowed.");
        }

        if (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])))
        {
            throw new ArgumentException($"{what} starts or ends with white space, which a string table does not keep.");
        }

        StringText.CheckCharacters(text, what);
    }

    private static void CheckNote(string note, string id)
    {
        if (note.Length > MaxNoteLength)
        {
            throw new ArgumentException($"the note of '{id}' has {note.Length} characters, more than the {MaxNoteLength} allowed.");
        }

        StringText.CheckCharacters(note, $"the note of '{id}'");
    }

    private static string Describe(string[] names) => names.Length == 0 ? "(none)" : string.Join(", ", names.Select(n => "{" + n + "}"));
}
