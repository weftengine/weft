using System;
using System.Buffers;
using System.Collections.Generic;
using Weft.Content.FileSystem;

namespace Weft.Content.Assets;

/// <summary>
/// The files that a script or a UI document names from where it is itself: <c>require("./util")</c>, <c>&lt;img src="icons/coin.png"/&gt;</c>, <c>decorator: image("frame.png")</c>. They are code and are never rewritten;
/// moving either of the two files is what breaks them, so a move reports them.
/// </summary>
internal static class RelativeNames
{
    private const int LongestName = 1024;

    private static readonly SearchValues<char> s_ends = SearchValues.Create("\"'`()<>[];,=\r\n");

    /// <summary>Whether a file of that name may name others by a relative path: a script, a UI document, a style sheet or a page's JavaScript.</summary>
    public static bool MayBeIn(string path) => IsScript(path) || AssetFormats.Html.Matches(path) || AssetFormats.Css.Matches(path) || AssetFormats.Js.Matches(path);

    private static bool IsScript(string path) => path.EndsWith(".luau", StringComparison.OrdinalIgnoreCase);

    /// <summary>What could be a relative name in the text, and where: the strings of a script that <c>require</c> takes, and in a UI document anything between quotes or brackets. Most are no file: <see cref="PathsOf"/> says what each would be.</summary>
    public static IEnumerable<(int Index, string Name)> In(string path, string text)
    {
        bool script = IsScript(path);
        for (int at = 0; at < text.Length;)
        {
            int length = text.AsSpan(at).IndexOfAny(s_ends);
            int end = length < 0 ? text.Length : at + length;
            if (IsCandidate(text.AsSpan(at, end - at).Trim(), script))
            {
                yield return (at, text[at..end].Trim());

                // Several words: image( frame.png stretch ).
                for (int word = at; !script && word < end;)
                {
                    int space = text.AsSpan(word, end - word).IndexOfAny(' ', '\t');
                    int stop = space < 0 ? end : word + space;
                    if (stop - word < end - at && IsCandidate(text.AsSpan(word, stop - word), script))
                    {
                        yield return (word, text[word..stop]);
                    }

                    word = stop + 1;
                }
            }

            at = end + 1;
        }
    }

    private static bool IsCandidate(ReadOnlySpan<char> name, bool script) =>
        name.Length is > 0 and <= LongestName && !name.Contains("://", StringComparison.Ordinal) && (!script || IsModule(name));

    private static bool IsModule(ReadOnlySpan<char> name) => name.StartsWith("./", StringComparison.Ordinal) || name.StartsWith("../", StringComparison.Ordinal) || name.StartsWith('@');

    /// <summary>The canonical paths <paramref name="name"/> may stand for in the document at <paramref name="document"/>: the file, and for a module <c>x.luau</c> and <c>x/init.luau</c>.</summary>
    public static IEnumerable<string> PathsOf(string document, string name)
    {
        string folder = VfsPath.DirectoryOf(document);
        string full = name.StartsWith("@self/", StringComparison.Ordinal) ? VfsPath.Combine(folder, name["@self/".Length..])
            : name.StartsWith('@') ? "mod://" + name[1..] // a package by its id
            : VfsPath.Combine(folder, name);
        if (!VfsPath.TryParse(VfsPath.Normalize(full), out string canonical, out _))
        {
            yield break;
        }

        if (!IsScript(document))
        {
            yield return canonical;
        }

        if (IsModule(name))
        {
            yield return canonical + ".luau";
            yield return canonical + "/init.luau";
        }
    }

    /// <summary>Whether <paramref name="name"/> in the document at <paramref name="document"/> stands for <paramref name="path"/>, by whichever of its addresses.</summary>
    public static bool Means(string document, string name, string path)
    {
        string wanted = Address(path);
        foreach (string named in PathsOf(document, name))
        {
            if (Address(named) == wanted)
            {
                return true;
            }
        }

        return false;
    }

    // One address for a file that has several: a package's file by its mod:// path.
    private static string Address(string canonical) => canonical.StartsWith("mod://", StringComparison.Ordinal) ? canonical : AssetDatabase.SpellingsOf(canonical)[^1];
}
