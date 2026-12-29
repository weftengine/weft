using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Logging;

namespace Weft.Editor.Recovery;

/// <summary>What a copy of unsaved work is of.</summary>
public enum RecoveryKind
{
    /// <summary>The scene.</summary>
    Scene,

    /// <summary>A prefab open in prefab mode.</summary>
    Prefab,

    /// <summary>A graph open in a graph editor.</summary>
    Graph,
}

/// <summary>One copy of a document that had unsaved changes.</summary>
/// <param name="Kind">What it is of.</param>
/// <param name="Path">The virtual path of the document, or null for a scene that was never saved.</param>
/// <param name="Time">When the copy was made.</param>
/// <param name="File">The name of the file with its text, in the session's folder.</param>
public sealed record RecoveryCopy(RecoveryKind Kind, string? Path, DateTimeOffset Time, string File);

/// <summary>
/// The copies that one run of the editor keeps of one project: a folder with a file for each, an index, and a lock file that is held open while the editor that made it lives. So a folder whose lock can be taken
/// is one of an editor that ended without closing the project. Every file is written whole or not at all (see <see cref="DirectorySource"/>).
/// </summary>
public sealed class RecoverySession : IDisposable
{
    internal const string IndexName = "index.xml";
    private const string LockName = "lock";

    private readonly DirectorySource _files;
    private FileStream? _lock;
    private List<RecoveryCopy> _copies = [];

    private RecoverySession(string folder, FileStream held)
    {
        Folder = folder;
        _files = new DirectorySource(folder, writable: true);
        _lock = held;
    }

    /// <summary>The session's folder.</summary>
    public string Folder { get; }

    /// <summary>The copies in it.</summary>
    public IReadOnlyList<RecoveryCopy> Copies => _copies;

    /// <summary>A new, empty session in <paramref name="folder"/>, held by this run.</summary>
    internal static RecoverySession Create(string folder)
    {
        Directory.CreateDirectory(folder);
        return new RecoverySession(folder, Lock(folder));
    }

    /// <summary>
    /// The session an editor left in <paramref name="folder"/>, held by this run from now on; null when the editor that made it still runs, when there is nothing in it, or when its index does not read (which is
    /// said, and the files are left).
    /// </summary>
    internal static RecoverySession? TryTake(string folder)
    {
        string index = Path.Combine(folder, IndexName);
        if (!System.IO.File.Exists(index))
        {
            return null;
        }

        FileStream held;
        try
        {
            held = Lock(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var session = new RecoverySession(folder, held);
        try
        {
            session._copies = Read(XmlNode.Parse(System.IO.File.ReadAllText(index), index));
            if (session._copies.Count > 0)
            {
                return session;
            }
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or FormatException)
        {
            Log.Warn("Editor", $"A list of unsaved work that was kept does not read, so it is not offered. The copies are in {folder}: {e.Message}");
            try
            {
                System.IO.File.Move(index, Path.Combine(folder, "index.bad.xml"), overwrite: true);
            }
            catch (Exception moved) when (moved is IOException or UnauthorizedAccessException)
            {
                // It is said again the next time.
            }
        }

        session.Dispose();
        return null;
    }

    /// <summary>Keeps <paramref name="text"/> as a copy, in the place of <paramref name="replaces"/> when there is one. When this throws, what was there before is still there.</summary>
    /// <exception cref="IOException">The copy could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be written.</exception>
    internal RecoveryCopy Put(RecoveryKind kind, string? path, string extension, string text, DateTimeOffset time, RecoveryCopy? replaces)
    {
        var copy = new RecoveryCopy(kind, path, time, Guid.NewGuid().ToString("N") + extension);
        _files.WriteAllBytes(copy.File, Encoding.UTF8.GetBytes(text));
        List<RecoveryCopy> next = [.. _copies];
        int at = replaces is null ? -1 : next.IndexOf(replaces);
        if (at < 0)
        {
            next.Add(copy);
        }
        else
        {
            next[at] = copy;
        }

        try
        {
            WriteIndex(next);
        }
        catch
        {
            DeleteFile(copy.File);
            throw;
        }

        _copies = next;
        if (at >= 0)
        {
            DeleteFile(replaces!.File);
        }

        return copy;
    }

    /// <summary>The text of a copy.</summary>
    /// <exception cref="IOException">It cannot be read.</exception>
    internal string Text(RecoveryCopy copy) => Encoding.UTF8.GetString(_files.ReadAllBytes(copy.File));

    /// <summary>Forgets a copy; with the last one the session's folder goes. Nothing is thrown: a copy that cannot be removed is offered again.</summary>
    internal void Remove(RecoveryCopy copy)
    {
        if (!_copies.Remove(copy))
        {
            return;
        }

        if (_copies.Count == 0)
        {
            Delete();
            return;
        }

        try
        {
            WriteIndex(_copies);
            DeleteFile(copy.File);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Editor", $"A copy of unsaved work could not be removed from {Folder}: {e.Message}");
        }
    }

    /// <summary>Removes the session with everything in it.</summary>
    internal void Delete()
    {
        _copies = [];
        try
        {
            System.IO.File.Delete(Path.Combine(Folder, IndexName));   // first: a folder without one is not offered
            Dispose();                                                 // Windows does not delete a file that is open
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Editor", $"The copies of unsaved work in {Folder} could not be removed: {e.Message}");
        }

        Dispose();
    }

    /// <summary>Lets go of the lock; the copies stay, and the next editor that opens the project offers them.</summary>
    public void Dispose()
    {
        _lock?.Dispose();
        _lock = null;
    }

    private static FileStream Lock(string folder) => new(Path.Combine(folder, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private void DeleteFile(string name)
    {
        try
        {
            System.IO.File.Delete(Path.Combine(Folder, name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file the index does not name is never read; it goes with the folder.
        }
    }

    private void WriteIndex(List<RecoveryCopy> copies)
    {
        var root = new XmlNode("Recovery");
        foreach (RecoveryCopy copy in copies)
        {
            var node = new XmlNode("Copy");
            node.SetAttribute("kind", copy.Kind.ToString());
            if (copy.Path is not null)
            {
                node.SetAttribute("path", copy.Path);
            }

            node.SetAttribute("time", copy.Time.ToString("O", CultureInfo.InvariantCulture));
            node.SetAttribute("file", copy.File);
            root.Children.Add(node);
        }

        _files.WriteAllBytes(IndexName, Encoding.UTF8.GetBytes(root.ToXml()));
    }

    // The entries that make sense; one that does not is said and left out.
    private static List<RecoveryCopy> Read(XmlNode root)
    {
        if (root.Name != "Recovery")
        {
            throw new FormatException($"the root element is <{root.Name}>, not <Recovery>");
        }

        var copies = new List<RecoveryCopy>();
        foreach (XmlNode node in root.Children)
        {
            string? path = node.Attribute("path");
            string? file = node.Attribute("file");
            if (Enum.TryParse(node.Attribute("kind"), out RecoveryKind kind) && Enum.IsDefined(kind)
                && DateTimeOffset.TryParse(node.Attribute("time"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset time)
                && !string.IsNullOrEmpty(file) && file == Path.GetFileName(file) && (kind == RecoveryKind.Scene || !string.IsNullOrEmpty(path)))
            {
                copies.Add(new RecoveryCopy(kind, path, time, file));
            }
            else
            {
                Log.Warn("Editor", $"{root.Origin}:{node.Line}: a copy of unsaved work is listed wrong, and is left out.");
            }
        }

        return copies;
    }
}

/// <summary>Where the copies of one project's unsaved work are: <c>&lt;editor folder&gt;/recovery/&lt;key of the project&gt;/&lt;session&gt;/</c>.</summary>
public sealed class RecoveryStore
{
    /// <summary>The store of the game in <paramref name="gameFolder"/> under <paramref name="recoveryFolder"/>. Nothing is made until something is written.</summary>
    public RecoveryStore(string recoveryFolder, string gameFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(recoveryFolder);
        ArgumentException.ThrowIfNullOrEmpty(gameFolder);
        Folder = Path.Combine(Path.GetFullPath(recoveryFolder), EditorPreferences.ProjectKey(gameFolder));
    }

    /// <summary>The project's folder.</summary>
    public string Folder { get; }

    /// <summary>A new session for this run.</summary>
    /// <exception cref="IOException">It cannot be made.</exception>
    /// <exception cref="UnauthorizedAccessException">The editor's folder cannot be written.</exception>
    public RecoverySession NewSession(DateTimeOffset now) =>
        RecoverySession.Create(Path.Combine(Folder, now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]));

    /// <summary>The sessions of editors that ended without closing the project, held by the caller from now on (dispose them to let go).</summary>
    public List<RecoverySession> TakeLeftBehind()
    {
        try
        {
            return Directory.Exists(Folder) ? [.. Directory.GetDirectories(Folder).Order(StringComparer.Ordinal).Select(RecoverySession.TryTake).OfType<RecoverySession>()] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Editor", $"The copies of unsaved work in {Folder} cannot be read: {e.Message}");
            return [];
        }
    }
}
