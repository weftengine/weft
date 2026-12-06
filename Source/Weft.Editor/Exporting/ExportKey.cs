using System;
using System.Globalization;
using Weft.Content.Packs;

namespace Weft.Editor.Exporting;

/// <summary>Where the key an export would use came from.</summary>
public enum ExportKeySource
{
    /// <summary>There is no key: the packs are not encrypted.</summary>
    None,

    /// <summary>The <c>WEFT_PACK_KEY</c> variable the editor was started with.</summary>
    Environment,

    /// <summary>A key typed into the Export dialog for this run of the editor.</summary>
    Entered,

    /// <summary>The variable is set but is not a key (the key was not read, and an export is refused until it is fixed or another key is entered).</summary>
    EnvironmentInvalid,
}

/// <summary>
/// The key that encrypts the packs of an export, and everything the editor may say about it. The key itself is never an output of this class: it is handed only to the exporter (<see cref="Key"/>); every text it
/// makes (<see cref="Status"/>, <see cref="Problem"/>) names where the key came from, never what it is, and <see cref="Redact"/> removes it from any text that is about to be shown or logged, as a last defence against
/// a message of a lower layer that quotes it.
/// <para>
/// <b>Where the key comes from.</b> The environment variable <c>WEFT_PACK_KEY</c> (read when the editor starts, and again by <see cref="Reread"/>; the <c>.env</c> file of a checkout is loaded by the build wrappers, not by the editor),
/// or a key typed into the dialog. A typed key <b>overrides</b> the variable for the rest of the run of the editor: the person did it on purpose, and it is shown. It lives only in memory: it is not written to the preferences
/// or anywhere else, and <see cref="ForgetEntered"/> drops it. The text a person typed is parsed at once and not kept; what is kept is the parsed key and, to be able to find the key in a text, its 64 digits (the secret is in
/// memory once more, which is the price of the last defence; it goes with the process).
/// </para>
/// </summary>
public sealed class ExportKey
{
    private readonly Func<string, string?> _environment;
    private PackKey? _fromEnvironment;
    private string? _environmentDigits;
    private string? _environmentProblem;
    private PackKey? _entered;
    private string? _enteredDigits;

    /// <summary>Reads the key of the environment (<paramref name="environment"/> returns a variable's value; null for the process's own).</summary>
    public ExportKey(Func<string, string?>? environment = null)
    {
        _environment = environment ?? Environment.GetEnvironmentVariable;
        Reread();
    }

    /// <summary>Where the key in use comes from.</summary>
    public ExportKeySource Source =>
        _entered is not null ? ExportKeySource.Entered
        : _fromEnvironment is not null ? ExportKeySource.Environment
        : _environmentProblem is not null ? ExportKeySource.EnvironmentInvalid
        : ExportKeySource.None;

    /// <summary>The key in use, for the exporter and for nothing else; null when there is none (or the variable is wrong).</summary>
    public PackKey? Key => _entered ?? _fromEnvironment;

    /// <summary>A key is available: the packs can be encrypted.</summary>
    public bool Available => Key is not null;

    /// <summary>What is wrong with the variable, when it is set and is not a key (it never quotes the value); null otherwise. A typed key makes it moot.</summary>
    public string? Problem => _entered is null ? _environmentProblem : null;

    /// <summary>A line for the dialog: where the key is from, or that there is none. Never the key.</summary>
    public string Status => Source switch
    {
        ExportKeySource.Environment => $"key set (from {PackKey.EnvironmentVariable})",
        ExportKeySource.Entered => "key set (entered for this session)",
        ExportKeySource.EnvironmentInvalid => _environmentProblem!,
        _ => "no key: packs will not be encrypted",
    };

    /// <summary>Reads the environment variable again.</summary>
    public void Reread()
    {
        _fromEnvironment = null;
        _environmentDigits = null;
        _environmentProblem = null;
        string? text = _environment(PackKey.EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (Check(text) is { } problem)
        {
            _environmentProblem = $"{PackKey.EnvironmentVariable} is set but {problem}: it is not used";
            return;
        }

        _fromEnvironment = PackKey.Parse(text);
        _environmentDigits = Digits(text);
    }

    /// <summary>
    /// Takes the key a person typed (64 hexadecimal digits) for the rest of this run, replacing the environment's. Returns null when it was taken, else what is wrong with the text (which never quotes it). The caller
    /// clears its own copy of the text.
    /// </summary>
    public string? Enter(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Check(text) is { } problem)
        {
            return $"A pack key {problem}.";
        }

        _entered = PackKey.Parse(text);
        _enteredDigits = Digits(text);
        return null;
    }

    /// <summary>Drops the key that was typed: the environment's, if any, is in use again.</summary>
    public void ForgetEntered()
    {
        _entered = null;
        _enteredDigits = null;
    }

    /// <summary><paramref name="text"/> with every occurrence of a key (its 64 digits, in either case) replaced by <c>(key)</c>: the one in use and the environment's.</summary>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length < 64)
        {
            return text;
        }

        foreach (string? digits in new[] { _enteredDigits, _environmentDigits })
        {
            if (digits is not null)
            {
                text = text.Replace(digits, "(key)", StringComparison.OrdinalIgnoreCase);
            }
        }

        return text;
    }

    /// <summary>
    /// How many characters at the end of <paramref name="text"/> are the beginning of a key (the longest end of the text that is the first characters of one of the keys, in either case, short of the whole key): a line
    /// that ends so may have the rest of the key at the start of the next, and is kept until that line is seen (see <see cref="ExportJob"/>). 0 when the text does not end with the start of a key, which is almost always.
    /// </summary>
    public int HoldBack(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int most = 0;
        foreach (string? digits in new[] { _enteredDigits, _environmentDigits })
        {
            if (digits is null)
            {
                continue;
            }

            for (int length = Math.Min(text.Length, digits.Length - 1); length > most; length--)
            {
                if (text.AsSpan(text.Length - length).Equals(digits.AsSpan(0, length), StringComparison.OrdinalIgnoreCase))
                {
                    most = length;
                    break;
                }
            }
        }

        return most;
    }

    /// <inheritdoc/>
    public override string ToString() => Status;

    private static string? Check(string text)
    {
        string hex = text.Trim();
        if (hex.Length != 64)
        {
            return "is not 64 hexadecimal digits (32 bytes)";
        }

        for (int i = 0; i < hex.Length; i++)
        {
            if (!char.IsAsciiHexDigit(hex[i]))
            {
                return "is not 64 hexadecimal digits (32 bytes)";
            }
        }

        return null;
    }

    private static string Digits(string text) => text.Trim().ToLower(CultureInfo.InvariantCulture);
}
