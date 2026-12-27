using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Packages;
using Weft.Content.Xml;
using Weft.Core;
using Weft.Export;

namespace Weft.Editor.Settings;

/// <summary>What the <c>game.wgam</c> of the game folder is, as the form found it.</summary>
public enum GameFileState
{
    /// <summary>The file is there and the engine accepts it: the form edits it.</summary>
    Present,

    /// <summary>There is no file: the form fills in a new manifest, and <see cref="GameSettingsForm.Apply"/> creates it.</summary>
    Missing,

    /// <summary>The file is there and the engine refuses it (<see cref="GameSettingsForm.FileProblems"/> says why): it is not edited, because the form could not tell a field from the damage around it.</summary>
    Invalid,

    /// <summary>The file is there and could not be read (<see cref="GameSettingsForm.FileProblems"/> says why).</summary>
    Unreadable,
}

/// <summary>How <see cref="GameSettingsForm.Apply"/> ended.</summary>
public enum GameSettingsOutcome
{
    /// <summary>The changes were written into the existing file.</summary>
    Written,

    /// <summary>The file did not exist and was made.</summary>
    Created,

    /// <summary>There was nothing to write.</summary>
    NothingToDo,

    /// <summary>Refused: a field has a problem, or the file is one the form does not edit. Nothing was written.</summary>
    Invalid,

    /// <summary>Refused: the file is read-only. Nothing was written.</summary>
    ReadOnly,

    /// <summary>Refused: the file is not what it was when the form read it (somebody changed, made or deleted it). Nothing was written; <see cref="GameSettingsForm.Reload"/> reads it again.</summary>
    Stale,

    /// <summary>The file system said no (the folder cannot be written, the disk is full). The file is as it was, and no temporary file is left.</summary>
    Failed,
}

/// <summary>What <see cref="GameSettingsForm.Apply"/> did.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Message">A sentence for the person.</param>
public sealed record GameSettingsResult(GameSettingsOutcome Outcome, string Message)
{
    /// <summary>The file is as the form has it now (written, created, or there was nothing to write).</summary>
    public bool Success => Outcome is GameSettingsOutcome.Written or GameSettingsOutcome.Created or GameSettingsOutcome.NothingToDo;
}

/// <summary>A path of the manifest that a move of files changed: the field that names it and the old and new paths (inside the game folder).</summary>
/// <param name="FieldId"><c>entryScene</c> or <c>icon</c>.</param>
/// <param name="Old">The path the manifest has.</param>
/// <param name="New">The path the file has now.</param>
public sealed record ManifestPathMove(string FieldId, string Old, string New);

/// <summary>Whether the engine that runs satisfies the range the game asks for.</summary>
/// <param name="Holds">The range holds the running engine.</param>
/// <param name="Message">What to tell the person (the range, the engine, and what a game that does not fit gets).</param>
public sealed record EngineStatus(bool Holds, string Message);

/// <summary>A problem with the form: the field it belongs to (empty for one that is about the file as a whole) and the text.</summary>
/// <param name="FieldId">The field's <see cref="GameField.Id"/>, or empty.</param>
/// <param name="Label">What the person calls the field (empty for a problem of the file).</param>
/// <param name="Text">The problem, in the engine's words where the engine said it.</param>
public sealed record GameProblem(string FieldId, string Label, string Text)
{
    /// <summary>The problem as one line, with the field in front.</summary>
    public override string ToString() => Label.Length == 0 ? Text : $"{Label}: {Text}";
}

/// <summary>
/// The form behind <b>Project &gt; Settings</b>: every field of the game's <c>game.wgam</c> as typed text with its problems, dirty tracking and an <see cref="Apply"/> that writes the file. No ImGui here
/// (<see cref="GameSettingsView"/> draws it), so the tests drive it with a folder and no window.
/// <para>
/// <b>It never writes what the engine refuses.</b> Each field's value is put into a tiny known-good manifest and read by <see cref="GameManifest.TryParse"/> (the schema and the checks the runtime and the exporter
/// run), and what the parser says is the field's problem, word for word. The whole result of the edit is read by the same parser before anything is written, and its values compared with the fields'.
/// </para>
/// <para>
/// <b>It keeps what a person wrote.</b> An existing file is changed as text (<see cref="GameManifestText"/>): only the attributes that changed are touched, so comments, the order of the attributes, indentation,
/// quotes, line endings and a byte order mark stay. The file is made again from scratch only when there is none. The write goes to a temporary file in the same folder and replaces the file in one step; before it,
/// the file is compared byte for byte with what was read, and a file that changed meanwhile (or a read-only one) is refused, never overwritten (<see cref="Reload"/> reads it again and can keep the edits).
/// </para>
/// <para>
/// <b>The editor's own checks</b> for the files the manifest names: the entry scene and the icon must be there (a problem when the person changed them, a warning when they were already so), the icon has to be
/// what the exporter takes (<see cref="IconImages"/>: a square image it can decode, 256 pixels or more advised, 1024 for macOS).
/// </para>
/// </summary>
public sealed partial class GameSettingsForm
{
    private const string Origin = "game.wgam";
    private const string ProbeBase = "<Game name=\"a\" organization=\"a\" version=\"1.0.0\"/>";
    private const long MaxIconBytes = 32L * 1024 * 1024;

    private static readonly UTF8Encoding s_strict = new(false, true);

    private readonly List<GameField> _fields = [];
    private readonly List<GameProblem> _problems = [];
    private readonly List<ManifestPathMove> _moves = [];
    private string _text = "";
    private byte[]? _loaded;
    private string? _pending;
    private bool _offerNotice;
    private (string Path, long Length, long Stamp, string? Problem, string? Warning)? _iconChecked;

    private GameSettingsForm(string gameFolder)
    {
        GameFolder = Path.GetFullPath(gameFolder);
        FilePath = Path.Combine(GameFolder, GameManifest.FileName);
        foreach (GameField field in Describe())
        {
            _fields.Add(field);
        }
    }

    /// <summary>The game folder (the root of <c>res://</c>).</summary>
    public string GameFolder { get; }

    /// <summary>The path of the manifest file, whether it exists or not.</summary>
    public string FilePath { get; }

    /// <summary>What the file is: there and fine, missing, refused by the engine, or unreadable.</summary>
    public GameFileState State { get; private set; }

    /// <summary>For <see cref="GameFileState.Invalid"/> and <see cref="GameFileState.Unreadable"/>: what is wrong, as the engine says it (<c>game.wgam:3: ...</c>).</summary>
    public IReadOnlyList<string> FileProblems { get; private set; } = [];

    /// <summary>The fields in the order they are drawn.</summary>
    public IReadOnlyList<GameField> Fields => _fields;

    /// <summary>The file is marked read-only: <see cref="Apply"/> refuses (the form never clears the mark).</summary>
    public bool IsReadOnly { get; private set; }

    /// <summary>
    /// The file is not what it was when the form read it (see <see cref="ChangedOnDisk"/>): it changed, was made or was deleted. Set by <see cref="ChangedOnDisk"/> and by a refused <see cref="Apply"/>;
    /// <see cref="Reload"/> clears it.
    /// </summary>
    public bool DiskChanged { get; private set; }

    /// <summary>What the last <see cref="Apply"/> said, or null.</summary>
    public GameSettingsResult? LastResult { get; private set; }

    /// <summary>Everything that stops <see cref="Apply"/>: each field's problem, then the ones about the file as a whole. Empty when the form can be applied.</summary>
    public IReadOnlyList<GameProblem> Problems => _problems;

    /// <summary>Some field is not what the file has (or the file is to be made).</summary>
    public bool IsDirty => State == GameFileState.Missing || _fields.Any(f => f.IsDirty);

    /// <summary>Whether the range of engine versions in the form holds the engine that runs; null when the range has a problem (that is shown on the field).</summary>
    public EngineStatus? Engine { get; private set; }

    /// <summary>The engine the range is compared with: the running one. A test sets another.</summary>
    internal PackageVersion RunningEngine { get; set; } = GameManifest.RunningEngine;

    /// <summary>The engine as it is written in a message. A test sets the text that goes with <see cref="RunningEngine"/>.</summary>
    internal string RunningEngineText { get; set; } = EngineVersion.Text;

    /// <summary>The folder the player's files will go in, from the name, the organization and the user folder in the form; null while they have a problem. Shown under the user folder.</summary>
    public string? PlayerFolder { get; private set; }

    /// <summary>The paths a move of files changed that the form was offered (see <see cref="OfferMoves"/>), until they are applied or reverted.</summary>
    public IReadOnlyList<ManifestPathMove> OfferedMoves => _moves;

    /// <summary>A test seam: called after the temporary file is written and before it replaces the manifest.</summary>
    internal Action? BeforeReplace { get; set; }

    /// <summary>The form can be applied: there are no problems, the file is not read-only, and there is something to write (or the file is to be made).</summary>
    public bool CanApply => WhyNotApply is null;

    /// <summary>Why <see cref="Apply"/> would refuse now: the first thing in the way, as a sentence; null when it would not.</summary>
    public string? WhyNotApply
    {
        get
        {
            if (State is GameFileState.Invalid or GameFileState.Unreadable)
            {
                return State == GameFileState.Invalid ? $"{GameManifest.FileName} has problems the engine refuses: fix them by hand first." : $"{GameManifest.FileName} cannot be read.";
            }

            if (_problems.Count > 0)
            {
                return _problems[0].ToString();
            }

            if (State == GameFileState.Present && !_fields.Any(f => f.IsDirty))
            {
                return "Nothing was changed.";
            }

            return IsReadOnly ? $"{GameManifest.FileName} is read-only: clear the mark in the file's properties (the editor will not do it), or edit it with another tool." : null;
        }
    }

    /// <summary>What <see cref="Apply"/> would write, or null when it cannot (a problem, or nothing to do): shown by tests and by the dialog's preview.</summary>
    public string? PendingText => _pending;

    /// <summary>The field called <paramref name="id"/>.</summary>
    /// <exception cref="ArgumentException">There is none.</exception>
    public GameField Field(string id) => _fields.Find(f => f.Id == id) ?? throw new ArgumentException($"The manifest form has no field '{id}'.", nameof(id));

    /// <summary>
    /// Opens the form on the game folder: reads <c>game.wgam</c> with the manifest's own parser. With no file the form is <see cref="GameFileState.Missing"/> and starts from a minimal manifest named after the folder.
    /// </summary>
    /// <param name="gameFolder">The game folder.</param>
    public static GameSettingsForm Open(string gameFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameFolder);
        var form = new GameSettingsForm(gameFolder);
        form.Read(keepEdits: false);
        return form;
    }

    /// <summary>
    /// Reads the file again. With <paramref name="keepEdits"/> the fields the person changed keep their values (a field that now has the value the file has is clean), so a file that changed under the form can be taken
    /// in without retyping; otherwise every field is what the file says and the offered moves are forgotten.
    /// </summary>
    /// <param name="keepEdits">Keep the values of the fields that differ from the file as it was read.</param>
    public void Reload(bool keepEdits = false) => Read(keepEdits);

    /// <summary>Reads the file again when no field has been changed (the window calls it as it opens, so that what it shows is what the file has now); a form with edits is left alone.</summary>
    public void ReloadIfClean()
    {
        if (!_fields.Any(f => f.IsDirty))
        {
            Read(keepEdits: false);
        }
    }

    /// <summary>Puts every field back to what the file had when it was read (no disk access) and forgets the offered moves.</summary>
    public void Revert()
    {
        foreach (GameField field in _fields)
        {
            field.Value = field.Original;
        }

        _moves.Clear();
        _offerNotice = false;
        Revalidate();
    }

    /// <summary>Whether the file is not what it was when the form read it: its bytes differ, it is gone, or it appeared where there was none. Reads the file; the result is also <see cref="DiskChanged"/>.</summary>
    public bool ChangedOnDisk()
    {
        DiskChanged = !StillAsLoaded();
        return DiskChanged;
    }

    /// <summary>Looks at the files the manifest names again (the icon was replaced, the scene was made): the problems and warnings about them follow. Call it when the game's files changed.</summary>
    public void RecheckFiles()
    {
        _iconChecked = null;
        Revalidate();
    }

    // ---- Editing --------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sets what a field holds and checks every field again. A path (scene, icon) is set with <see cref="SetPath"/> instead; a toggle takes <c>true</c> or <c>false</c>. Does nothing to a form whose file is not edited.
    /// </summary>
    /// <param name="id">The field's <see cref="GameField.Id"/>.</param>
    /// <param name="value">The new text.</param>
    /// <returns>Whether the value changed.</returns>
    public bool Set(string id, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        GameField field = Field(id);
        if (State is GameFileState.Invalid or GameFileState.Unreadable || string.Equals(field.Value, value, StringComparison.Ordinal))
        {
            return false;
        }

        field.Value = value;
        Revalidate();
        return true;
    }

    /// <summary>Sets a toggle.</summary>
    /// <param name="id">The field's <see cref="GameField.Id"/>.</param>
    /// <param name="value">The new state.</param>
    public bool SetBool(string id, bool value) => Set(id, value ? "true" : "false");

    /// <summary>
    /// Sets the entry scene or the icon to a file of the game, given as the virtual path an asset picker gives (<c>res://scenes/main.wscn</c>). Returns why it cannot be used (it is not in the game folder, it is not a
    /// scene or not a PNG), or null when it was set.
    /// </summary>
    /// <param name="id"><c>entryScene</c> or <c>icon</c>.</param>
    /// <param name="virtualPath">The file's virtual path.</param>
    public string? SetPath(string id, string virtualPath)
    {
        GameField field = Field(id);
        if (field.Kind is not (GameFieldKind.Scene or GameFieldKind.Image))
        {
            throw new ArgumentException($"'{id}' is not a field that names a file.", nameof(id));
        }

        if (!VfsPath.TryParse(virtualPath, out string canonical, out _) || !canonical.StartsWith("res://", StringComparison.Ordinal))
        {
            return $"{virtualPath} is not in the game folder: {GameManifest.FileName} names files inside it.";
        }

        string relative = canonical["res://".Length..];
        if (field.Kind == GameFieldKind.Scene && !AssetFormats.Scene.Matches(relative))
        {
            return $"{VfsPath.FileName(relative)} is not a scene: scene files end in {AssetFormats.Scene.Extension}.";
        }

        if (field.Kind == GameFieldKind.Image && !AssetFormats.Png.Matches(relative))
        {
            return $"{VfsPath.FileName(relative)} is not a PNG image: the icon is a {AssetFormats.Png.Extension} file.";
        }

        _ = Set(id, relative);
        return null;
    }

    // ---- The offer after a move ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A move of files happened: when the entry scene or the icon was one of them, puts the new path into the field (the person then reviews it and applies, or reverts). The manifest's paths are not rewritten by a move
    /// (they are not references), and this is how the editor fixes them. The form is read again first when it has no edits, so it is what the file has. Returns what was offered; nothing when the manifest names none
    /// of the files, when it is missing or has problems.
    /// </summary>
    /// <param name="moved">Each file that moved: the virtual path it had and the one it has.</param>
    public IReadOnlyList<ManifestPathMove> OfferMoves(IReadOnlyList<(string From, string To)> moved)
    {
        ArgumentNullException.ThrowIfNull(moved);
        if (!_fields.Any(f => f.IsDirty))
        {
            Read(keepEdits: false);
        }

        if (State != GameFileState.Present)
        {
            return [];
        }

        var offered = new List<ManifestPathMove>();
        foreach (GameField field in _fields.Where(f => f.Kind is GameFieldKind.Scene or GameFieldKind.Image && f.Value.Length > 0))
        {
            string current = "res://" + field.Value;
            foreach ((string from, string to) in moved)
            {
                if (VfsPath.TryParse(current, out string canonical, out _) && string.Equals(canonical, from, StringComparison.Ordinal) && to.StartsWith("res://", StringComparison.Ordinal))
                {
                    offered.Add(new ManifestPathMove(field.Id, field.Value, to["res://".Length..]));
                    field.Value = to["res://".Length..];
                    break;
                }
            }
        }

        if (offered.Count > 0)
        {
            _moves.RemoveAll(m => offered.Any(o => o.FieldId == m.FieldId));
            _moves.AddRange(offered);
            _offerNotice = true;
            Revalidate();
        }

        return offered;
    }

    /// <summary>True once after <see cref="OfferMoves"/> offered something: the editor opens the settings window for it.</summary>
    public bool TakeOfferNotice()
    {
        bool notice = _offerNotice;
        _offerNotice = false;
        return notice;
    }

    // ---- Applying -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the form: the changes into the existing file as text, or a new manifest when there is none. Refused with nothing written when a field has a problem, the file is read-only, or the file is not what the form
    /// read (<see cref="GameSettingsOutcome.Stale"/>). The file is replaced in one step, so a failure leaves it as it was. Afterwards the form is read from what was written.
    /// </summary>
    public GameSettingsResult Apply()
    {
        GameSettingsResult result = ApplyCore();
        LastResult = result;
        return result;
    }

    private GameSettingsResult ApplyCore()
    {
        if (State is GameFileState.Invalid or GameFileState.Unreadable)
        {
            return new GameSettingsResult(GameSettingsOutcome.Invalid, WhyNotApply!);
        }

        Revalidate();
        if (_problems.Count > 0)
        {
            return new GameSettingsResult(GameSettingsOutcome.Invalid, $"Nothing was written: {_problems[0]}");
        }

        if (State == GameFileState.Present && !_fields.Any(f => f.IsDirty))
        {
            return new GameSettingsResult(GameSettingsOutcome.NothingToDo, "Nothing was changed.");
        }

        if (IsReadOnly)
        {
            return new GameSettingsResult(GameSettingsOutcome.ReadOnly, $"Nothing was written: {WhyNotApply}");
        }

        if (_pending is not { } text)
        {
            return new GameSettingsResult(GameSettingsOutcome.Invalid, "Nothing was written: the changes cannot be made in the text of the file.");
        }

        if (ChangedOnDisk())
        {
            return new GameSettingsResult(GameSettingsOutcome.Stale, StaleMessage());
        }

        bool create = State == GameFileState.Missing;
        string temporary = "";
        try
        {
            // A manifest that is a symbolic link is written through: the file it points to (at the end of the chain) is replaced and the link stays a link, as an editor that writes in place would leave it.
            var manifest = new FileInfo(FilePath);
            string destination = manifest.LinkTarget is null ? FilePath : manifest.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? FilePath;
            temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".{GameManifest.FileName}.{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            KeepFileMode(temporary);
            BeforeReplace?.Invoke();
            if (!StillAsLoaded())
            {
                DiskChanged = true;
                return new GameSettingsResult(GameSettingsOutcome.Stale, StaleMessage());
            }

            File.Move(temporary, destination, overwrite: !create);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new GameSettingsResult(GameSettingsOutcome.Failed, $"{GameManifest.FileName} was not written ({e.Message}). The file is as it was.");
        }
        finally
        {
            if (temporary.Length > 0)
            {
                TryDelete(temporary);
            }
        }

        _moves.Clear();
        Read(keepEdits: false);
        return new GameSettingsResult(create ? GameSettingsOutcome.Created : GameSettingsOutcome.Written, create ? $"Made {GameManifest.FileName}." : $"Saved {GameManifest.FileName}.");
    }

    private string StaleMessage() =>
        State == GameFileState.Missing
            ? $"{GameManifest.FileName} was made by something else since the form was opened. Nothing was written: reload it, then apply your changes to it."
            : $"{GameManifest.FileName} changed on disk since the form read it (or was deleted). Nothing was written: reload it (your edits can be kept), then apply again.";

    private bool StillAsLoaded()
    {
        try
        {
            if (_loaded is null)
            {
                return !File.Exists(FilePath);
            }

            return File.Exists(FilePath) && File.ReadAllBytes(FilePath).AsSpan().SequenceEqual(_loaded);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void KeepFileMode(string temporary)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(FilePath))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(temporary, File.GetUnixFileMode(FilePath));   // the file keeps its permissions, as an editor that writes in place would
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // The new file has the default ones: not worth refusing a save for.
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary file starts with a dot and ends in .tmp: nothing reads it.
        }
    }

    // ---- Reading --------------------------------------------------------------------------------------------------------------------

    private void Read(bool keepEdits)
    {
        Dictionary<string, string> kept = keepEdits ? _fields.Where(f => f.IsDirty).ToDictionary(f => f.Id, f => f.Value, StringComparer.Ordinal) : [];
        _moves.RemoveAll(m => !keepEdits || !kept.ContainsKey(m.FieldId));
        DiskChanged = false;
        IsReadOnly = false;
        FileProblems = [];
        _iconChecked = null;
        _loaded = null;

        if (!File.Exists(FilePath))
        {
            State = GameFileState.Missing;
            string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(GameFolder));
            _text = $"<Game name=\"{GameManifestText.Escape(folder.Length == 0 ? "Game" : folder)}\" organization=\"\" version=\"0.1.0\"/>\n";
            foreach (GameField field in _fields)
            {
                field.Original = field.DefaultText;
            }

            Field("name").Original = folder.Length == 0 ? "Game" : folder;
            Field("version").Original = "0.1.0";
        }
        else
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(FilePath);
                IsReadOnly = new FileInfo(FilePath).IsReadOnly;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                State = GameFileState.Unreadable;
                FileProblems = [$"{GameManifest.FileName} cannot be read: {e.Message}"];
                ResetFields();
                Revalidate();
                return;
            }

            _loaded = bytes;
            string text;
            try
            {
                text = s_strict.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                State = GameFileState.Invalid;
                FileProblems = [$"{GameManifest.FileName}: the file is not valid UTF-8 text."];
                ResetFields();
                Revalidate();
                return;
            }

            string forParser = text.TrimStart('\uFEFF');   // the runtime reads it as a file, which drops the mark; the edit keeps it
            if (!GameManifest.TryParse(forParser, Origin, out _, out IReadOnlyList<string> problems))
            {
                State = GameFileState.Invalid;
                FileProblems = [.. problems.Select(p => p.StartsWith(Origin, StringComparison.Ordinal) ? FilePath.Replace('\\', '/') + p[Origin.Length..] : p)];
                ResetFields();
                Revalidate();
                return;
            }

            State = GameFileState.Present;
            _text = text;
            XmlNode root = XmlNode.Parse(forParser, Origin);
            foreach (GameField field in _fields)
            {
                field.Original = Normalize(field, RawValue(root, field));
            }
        }

        foreach (GameField field in _fields)
        {
            field.Value = kept.TryGetValue(field.Id, out string? mine) ? mine : field.Original;
        }

        Revalidate();
    }

    private void ResetFields()
    {
        foreach (GameField field in _fields)
        {
            field.Original = field.DefaultText;
            field.Value = field.DefaultText;
            field.Placeholder = "";
        }

        _text = "";
    }

    private static string? RawValue(XmlNode root, GameField field) =>
        field.Element.Length == 0 ? root.Attribute(field.Attribute) : root.Child(field.Element)?.Attribute(field.Attribute);

    private static string Normalize(GameField field, string? raw) =>
        field.Kind == GameFieldKind.Toggle ? (raw is "true" or "1" ? "true" : raw is null ? field.DefaultText : "false") : raw ?? field.DefaultText;

    // ---- Checking -------------------------------------------------------------------------------------------------------------------

    [GeneratedRegex(@"^game\.wgam:\d+: ", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Position();

    /// <summary>Checks every field and the whole result of the edit again; fills the problems, the warnings, the placeholders, the engine status and what <see cref="Apply"/> would write.</summary>
    private void Revalidate()
    {
        _problems.Clear();
        _pending = null;
        Engine = null;
        PlayerFolder = null;
        foreach (GameField field in _fields)
        {
            field.Problem = null;
            field.Warning = null;
            field.Placeholder = "";
        }

        if (State is GameFileState.Invalid or GameFileState.Unreadable)
        {
            return;
        }

        foreach (GameField field in _fields)
        {
            string value = field.Canonical(field.Value);
            if (Weft.Content.Xml.XmlNode.FirstInvalidChar(value) is { } bad)
            {
                field.Problem = $"the text has a character that XML cannot hold (U+{(int)bad:X4}).";
            }
            else
            {
                field.Problem = Probe(field, value);
            }

            if (field.Problem is not null)
            {
                _problems.Add(new GameProblem(field.Id, field.Label, field.Problem));
            }
        }

        CheckFiles();
        Defaults();
        CheckEngine();
        if (_problems.Count > 0)
        {
            return;
        }

        string? candidate = GameManifestText.TryApply(_text, [.. _fields.Where(f => f.IsDirty).Select(Edit)]);
        if (candidate is null)
        {
            _problems.Add(new GameProblem("", "", $"{GameManifest.FileName} cannot be edited as text: it does not start with a <Game> element the form can read."));
            return;
        }

        if (!GameManifest.TryParse(candidate.TrimStart('\uFEFF'), Origin, out _, out IReadOnlyList<string> problems))
        {
            _problems.AddRange(problems.Select(p => new GameProblem("", "", Position().Replace(p, ""))));
            return;
        }

        // What the parser reads from the result is what the fields say: an edit that landed somewhere else (a duplicate attribute, a surprise in the text) is a refusal, not a different file.
        XmlNode written = XmlNode.Parse(candidate.TrimStart('\uFEFF'), Origin);
        foreach (GameField field in _fields)
        {
            if (field.Canonical(Normalize(field, RawValue(written, field))) != field.Canonical(field.Value))
            {
                _problems.Add(new GameProblem(field.Id, field.Label, "the edit did not give this value in the file: nothing was written."));
            }
        }

        if (_problems.Count == 0 && (State == GameFileState.Missing || _fields.Any(f => f.IsDirty)))
        {
            _pending = candidate;
        }
    }

    private static ManifestEdit Edit(GameField field) => Edit(field, field.Canonical(field.Value));

    // A field alone in a manifest the engine accepts: what the engine says about it is about the field.
    private static string? Probe(GameField field, string value)
    {
        string? text = GameManifestText.TryApply(ProbeBase, [Edit(field, value)]);
        if (text is null || GameManifest.TryParse(text, Origin, out _, out IReadOnlyList<string> problems))
        {
            return null;
        }

        return string.Join(" ", problems.Select(p => Position().Replace(p, "")));
    }

    private static ManifestEdit Edit(GameField field, string value) => new(field.Element, field.Attribute, field.Removable && value.Length == 0 ? null : value);

    // What the engine uses for what is left empty, from the name, the organization and the names the form has valid values for.
    private void Defaults()
    {
        var edits = new List<ManifestEdit>();
        foreach (string id in (string[])["name", "organization", "executable", "identifier", "userFolder"])
        {
            GameField field = Field(id);
            if (field.Problem is null && (field.Value.Length > 0 || id is "name" or "organization"))
            {
                edits.Add(new ManifestEdit("", field.Attribute, field.Value));
            }
        }

        string? text = GameManifestText.TryApply(ProbeBase, edits);
        if (text is null || !GameManifest.TryParse(text, Origin, out GameManifest? manifest, out _))
        {
            return;
        }

        Field("executable").Placeholder = manifest!.Executable;
        Field("identifier").Placeholder = manifest.Identifier;
        Field("userFolder").Placeholder = manifest.UserFolder;
        PlayerFolder = UserFolders.TryGetLocalApplicationData(out string data) ? manifest.UserDirectory(data) : null;
    }

    private void CheckEngine()
    {
        GameField field = Field("engine");
        if (field.Problem is not null)
        {
            return;
        }

        string text = field.Canonical(field.Value);
        if (text.Length == 0)
        {
            Engine = new EngineStatus(true, $"No range: the game runs on any engine, including Weft {RunningEngineText}.");
            return;
        }

        if (!VersionRange.TryParse(text, out VersionRange? range, out _))
        {
            return;
        }

        Engine = range!.Matches(RunningEngine)
            ? new EngineStatus(true, $"Weft {RunningEngineText}, the engine that runs now, satisfies {range}.")
            : new EngineStatus(false, $"Weft {RunningEngineText}, the engine that runs now, does not satisfy {range}: this editor's Play, '--game' and an export refuse the game (they say which engine it needs). Use a range that holds it, or run the game with a Weft that does.");
    }

    private void CheckFiles()
    {
        foreach (GameField field in _fields.Where(f => f.Kind is GameFieldKind.Scene or GameFieldKind.Image && f.Problem is null))
        {
            string path = field.Canonical(field.Value);
            if (path.Length == 0)
            {
                continue;
            }

            string? fault = field.Kind == GameFieldKind.Scene ? CheckScene(path) : CheckIcon(path, field);
            if (fault is null)
            {
                continue;
            }

            // A file that was already like this when the form read the manifest is a warning (the game may still be put together); one the person just chose is not allowed.
            if (field.IsDirty)
            {
                field.Problem = fault;
                _problems.Add(new GameProblem(field.Id, field.Label, fault));
            }
            else
            {
                field.Warning = fault;
            }
        }
    }

    private string? CheckScene(string path)
    {
        if (!AssetFormats.Scene.Matches(path))
        {
            return $"{path} is not a scene: scene files end in {AssetFormats.Scene.Extension}.";
        }

        return File.Exists(PhysicalPath(path)) ? null : $"there is no file {path} in the game folder.";
    }

    private string? CheckIcon(string path, GameField field)
    {
        string physical = PhysicalPath(path);
        FileInfo info;
        try
        {
            info = new FileInfo(physical);
            if (!info.Exists)
            {
                return $"there is no file {path} in the game folder.";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return $"{path} cannot be read: {e.Message}";
        }

        if (info.Length > MaxIconBytes)
        {
            return $"{path} is {info.Length / (1024 * 1024)} MB: an icon that big is not read (the limit is {MaxIconBytes / (1024 * 1024)} MB).";
        }

        long stamp = info.LastWriteTimeUtc.Ticks;
        if (_iconChecked is { } known && known.Path == physical && known.Length == info.Length && known.Stamp == stamp)
        {
            field.Warning = known.Warning;
            return known.Problem;
        }

        string? problem = null;
        string? warning = null;
        try
        {
            IconImages icon = IconImages.Load(File.ReadAllBytes(physical));
            warning = icon.Warnings.Count > 0 ? icon.Warnings[0] : null;
        }
        catch (Exception e) when (e is ExportException or IOException or UnauthorizedAccessException)
        {
            problem = e.Message;
        }

        _iconChecked = (physical, info.Length, stamp, problem, warning);
        field.Warning = warning;
        return problem;
    }

    /// <summary>Whether the game folder has a file at <paramref name="relative"/> (a path as the manifest writes it).</summary>
    /// <param name="relative">A path inside the game folder.</param>
    public bool FileExists(string relative) => VfsPath.TryParse("res://" + relative, out _, out _) && File.Exists(PhysicalPath(relative));

    private string PhysicalPath(string relative) => Path.Combine(GameFolder, relative.Replace('/', Path.DirectorySeparatorChar));
}
