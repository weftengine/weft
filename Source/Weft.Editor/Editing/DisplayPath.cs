using System;

namespace Weft.Editor.Editing;

/// <summary>
/// How the editor writes a folder of this machine in its text: the project's own folder as <c>&lt;project&gt;</c>, the person's home folder as <c>~</c>. A path that is shown in a window, a tooltip or a hint is then
/// the same on every machine, and a picture of the editor does not carry the name of the person who took it. The paths the editor works with, and the ones it writes into files, are never changed: only what is drawn.
/// </summary>
public static class DisplayPath
{
    /// <summary>What stands for the project's folder.</summary>
    public const string Project = "<project>";

    /// <summary>What stands for the home folder.</summary>
    public const string Home = "~";

    private static StringComparison Comparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>The person's home folder, or empty when it is not known.</summary>
    public static string HomeFolder { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// <paramref name="text"/> with every folder that is the project's or the home folder (as a whole name: <c>/home/me</c> in <c>/home/me/x</c>, not in <c>/home/mel</c>) written as <see cref="Project"/> or <see cref="Home"/>.
    /// The project's folder is tried first, since it is usually inside the home folder. Separators are kept as they are written.
    /// </summary>
    /// <param name="text">A path or a sentence that holds paths.</param>
    /// <param name="projectFolder">The project's folder, or null.</param>
    public static string Of(string text, string? projectFolder = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Replace(text, projectFolder, Project);
        return Replace(text, HomeFolder, Home);
    }

    // The folder as written with either separator: a path on Windows has both in it.
    private static string Replace(string text, string? folder, string with)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return text;
        }

        text = ReplaceOne(text, folder, with);
        string slashes = folder.Replace('\\', '/');
        string backslashes = folder.Replace('/', '\\');
        text = slashes != folder ? ReplaceOne(text, slashes, with) : text;
        return backslashes != folder ? ReplaceOne(text, backslashes, with) : text;
    }

    private static string ReplaceOne(string text, string folder, string with)
    {
        string root = folder.Length > 1 ? folder.TrimEnd('/', '\\') : folder;
        if (root.Length < 2)
        {
            return text;   // "/" or a bare drive letter is not a folder worth hiding
        }

        int from = 0;
        var result = new System.Text.StringBuilder();
        while (true)
        {
            int at = text.IndexOf(root, from, Comparison);
            if (at < 0)
            {
                _ = result.Append(text, from, text.Length - from);
                return result.ToString();
            }

            int end = at + root.Length;
            bool starts = at == 0 || !IsNameChar(text[at - 1]);
            bool ends = end == text.Length || text[end] is '/' or '\\' || !IsNameChar(text[end]) || (text[end] == '.' && (end + 1 == text.Length || !IsNameChar(text[end + 1])));
            _ = result.Append(text, from, at - from);
            _ = result.Append(starts && ends ? with : text.Substring(at, root.Length));
            from = end;
        }
    }

    // A character that goes on a folder's name: a path that continues in the same name is another folder.
    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.';
}
