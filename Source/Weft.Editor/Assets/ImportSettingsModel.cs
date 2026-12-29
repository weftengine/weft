using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Xml;
using Weft.Core.Assets;

namespace Weft.Editor.Assets;

/// <summary>One import setting of the asset being looked at: its description, and the text the person has in it.</summary>
public sealed class ImportField
{
    internal ImportField(ImportSettingDef def, string original, bool explicitInFile)
    {
        Def = def;
        Original = original;
        Text = original;
        WasInFile = explicitInFile;
    }

    /// <summary>What the setting is (name, kind, limits, default, help).</summary>
    public ImportSettingDef Def { get; }

    /// <summary>What it says now: the person's text, or what the file has, or the default.</summary>
    public string Text { get; internal set; }

    /// <summary>What it said when it was read from the file (the default when the file does not have it).</summary>
    public string Original { get; internal set; }

    /// <summary>The file has the attribute.</summary>
    public bool WasInFile { get; internal set; }

    /// <summary>What is wrong with <see cref="Text"/>, or null.</summary>
    public string? Problem { get; internal set; }

    /// <summary>The text differs from what was read: writing it would change the file.</summary>
    public bool Changed => !string.Equals(Normalized(Text), Normalized(Original), StringComparison.Ordinal);

    /// <summary>The text is the default (an optional setting: it is not set).</summary>
    public bool IsDefault => Def.IsDefault(Text);

    private string Normalized(string text) => Def.Check(text, out string canonical) is null ? canonical : text.Trim();
}

/// <summary>Where the re-import of the asset stands.</summary>
public enum ImportPhase
{
    /// <summary>No import of this asset is running, and none has ended since the project was opened.</summary>
    Idle,

    /// <summary>A worker is importing it.</summary>
    Importing,

    /// <summary>The last import of it worked.</summary>
    Done,

    /// <summary>The last import of it failed (<see cref="ImportSettingsModel.ResultMessage"/> says why); the asset keeps the artifact it had.</summary>
    Failed,
}

/// <summary>A part of the asset an import made, with the UID its sidecar keeps for it: a file beside the artifact (a model's texture) or a part that lives in the artifact (a model's material).</summary>
/// <param name="Name">The name its sidecar lists it by (<c>texture/albedo</c>, <c>material/paint</c>).</param>
/// <param name="Path">The file (a virtual path); null for a part that is inside the artifact and has no file.</param>
/// <param name="Uid">Its UID (none when the sidecar does not list it).</param>
/// <param name="Bytes">The size of its file, or -1 when it has none or it cannot be read.</param>
public sealed record SubAssetInfo(string Name, string? Path, AssetUid Uid, long Bytes);

/// <summary>What the project knows about an asset's import, for the read-only part of the panel.</summary>
/// <param name="SourceBytes">The size of the source file, or -1.</param>
/// <param name="ImporterName">The importer's name (<c>model</c>), or null when no importer takes the file.</param>
/// <param name="ImporterFingerprint">What the importer says about itself (its version and the tools it uses): part of the import key.</param>
/// <param name="Uid">The asset's UID, or none.</param>
/// <param name="Artifact">The imported file (a virtual path), or null before the first import.</param>
/// <param name="ArtifactBytes">Its size, or -1.</param>
/// <param name="SubAssets">The files the import made beside it.</param>
/// <param name="Dependencies">The other files the import read (a glTF's buffers and images), as virtual paths.</param>
/// <param name="Key">The import key the artifact was made with, or null.</param>
public sealed record ImportInfo(
    long SourceBytes,
    string? ImporterName,
    string ImporterFingerprint,
    AssetUid Uid,
    string? Artifact,
    long ArtifactBytes,
    IReadOnlyList<SubAssetInfo> SubAssets,
    IReadOnlyList<string> Dependencies,
    string? Key);

/// <summary>What <see cref="ImportSettingsModel.Apply"/> did.</summary>
/// <param name="Written">The settings file was written (or made).</param>
/// <param name="Started">The re-import was started on a worker.</param>
/// <param name="Problem">Why it did less than that; null when it did it all.</param>
public sealed record ApplyOutcome(bool Written, bool Started, string? Problem)
{
    /// <summary>Everything that was asked was done.</summary>
    public bool Success => Problem is null;
}

/// <summary>
/// The import settings of one asset, without a window: what the form shows and does, so that a test drives it with a project and no ImGui. It knows the asset's importer, reads the <c>.wimp</c> beside it (or its
/// absence), holds the person's edits to the settings of the importer (<see cref="ImportSettingTable"/>, which a test holds to <c>import.xsd</c>), and writes them as <em>text edits</em> to the file.
/// <para>
/// <b>Validation.</b> Every value is checked by its description (type, limits, words) with a message that names the setting, a few rules between settings are checked (<c>pcm</c> cannot stream; a loop ends after it
/// starts), and then the text that would be written is read by the real <see cref="ImportSettings.Parse"/>, the importer's own reader, so that the form can never write a sidecar the importer refuses (a disagreement
/// between the table and the schema shows up as a problem, and a test looks for them).
/// </para>
/// <para>
/// <b>Writing.</b> Only the attributes the person changed are touched (<see cref="ImportSidecar.SetAttributes"/>): one set to its default is taken out, so the file says only what differs from the defaults, and
/// everything else in it stays byte for byte (comments, layout, the UID, the sub-asset list, elements the panel does not edit). The file is made when there is none. The write is the file system's atomic one,
/// and it is refused when the file is not what was read (someone changed it meanwhile), so a person's edit in another program is never overwritten.
/// </para>
/// <para>
/// <b>Importing.</b> <see cref="Apply"/> is <em>save the settings, then import</em>: it takes the importer's gate first (nothing is written when it cannot be had), writes under it, checking again just before that the file
/// is still what was read, and starts the re-import of only this asset on a worker that holds the same gate (<see cref="EditorProject.TryStartReimport"/>; the UI thread never waits). So no importer, deletion or move
/// writes the sidecar between the check and the write; a program outside the editor still can, in the instant between the last check and the file system's atomic replace, which no file system lets one close.
/// <see cref="Phase"/>, <see cref="ResultMessage"/> and <see cref="Progress"/> say how it goes; a failed import says the importer's message, leaves the artifact the asset had, and leaves the settings written:
/// <see cref="Restore"/> puts the earlier ones back.
/// </para>
/// Everything is called from the main thread.
/// </summary>
public sealed class ImportSettingsModel
{
    /// <summary>The longest sidecar the form edits, in bytes: a bigger one is shown as text only.</summary>
    public const int MaxBytes = ImportSettings.MaxLength;

    private readonly EditorProject _project;
    private readonly List<ImportField> _fields = [];
    private readonly List<string> _problems = [];
    private readonly List<string> _elements = [];
    private ImportCollisionField? _collision;
    private ImportRagdollField? _ragdoll;
    private ImportClipsField? _clips;
    private byte[] _disk = [];
    private string _text = "";
    private int _seenVersion = -1;
    private bool _changedOnDisk;
    private AppliedSettings? _applied;

    /// <summary>What <see cref="Apply"/> wrote, to put back: the file as it was, as it was written, and how to undo each attribute the person changed.</summary>
    private sealed record AppliedSettings(bool ExistedBefore, byte[] Before, byte[] Written, IReadOnlyList<KeyValuePair<string, string?>> Undo, bool CollisionChanged, string? CollisionBefore, bool RagdollChanged, string? RagdollBefore, IReadOnlyList<(string Clip, RootMotionParts Before)> ClipsBefore);

    /// <summary>For a test: runs after Apply has checked the file and before it replaces it, with the importer's gate held, where another writer would have to be to be lost.</summary>
    internal Action? BeforeReplaceHook { get; set; }

    private const string ChangedOnDiskMessage = "The import settings file changed on disk since it was read. Revert to read it again, then make your changes again.";

    /// <summary>The model for the asset at <paramref name="path"/> (a virtual path) of <paramref name="project"/>; it reads the sidecar now.</summary>
    public ImportSettingsModel(EditorProject project, string path)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        Path = path ?? throw new ArgumentNullException(nameof(path));
        SidecarPath = path + ImportSidecar.Suffix;
        Reload();
    }

    /// <summary>The project of the asset.</summary>
    internal EditorProject Project => _project;

    /// <summary>The asset (a virtual path).</summary>
    public string Path { get; }

    /// <summary>The asset's <c>.wimp</c> (a virtual path), which may not exist yet.</summary>
    public string SidecarPath { get; }

    /// <summary>The name of the importer that takes the asset (<c>image</c>, <c>model</c>, <c>sound</c>, <c>shader</c>), or null when none does.</summary>
    public string? ImporterName { get; private set; }

    /// <summary>An importer takes the asset.</summary>
    public bool HasImporter => ImporterName is not null;

    /// <summary>The settings of the importer, in the order the form draws them.</summary>
    public IReadOnlyList<ImportField> Fields => _fields;

    /// <summary>Elements of the file that the form lists and does not edit (<c>3 sockets</c>), with what they are for; the file's text is where they change.</summary>
    public IReadOnlyList<string> Elements => _elements;

    /// <summary>
    /// The collision shape of a model (its <c>&lt;Collision/&gt;</c> element: kind, and for a decomposed one the number of hulls, the resolution and the points of a hull), which the form edits beside the settings; null for
    /// an asset that is not a model.
    /// </summary>
    public ImportCollisionField? Collision => _collision;

    /// <summary>
    /// What the model's last import baked for its collision shape (<c>12 hulls, 1,204 points</c>), read from its model file; null for an asset that is not a model or is not imported yet.
    /// <see cref="ModelCollisionSummary.Problem"/> says why a model file could not be read.
    /// </summary>
    public ModelCollisionSummary? BakedCollision => _collision is not null && Info.Artifact is not null ? _project.ModelCollisions.SummaryOf(Path) : null;

    /// <summary>
    /// The ragdoll of a model (its <c>&lt;Ragdoll/&gt;</c> element: whether there is one, its mass, the scale of its radii and the joints that get a part), which the form edits beside the settings; null for an asset that is not
    /// a model.
    /// </summary>
    public ImportRagdollField? Ragdoll => _ragdoll;

    /// <summary>What the clips of a model move of a character that has root motion, which the form edits beside the settings; null for an asset that is not a model.</summary>
    public ImportClipsField? Clips => _clips;

    /// <summary>The clips of the model by name, and those that its settings name; null while the file is still being read.</summary>
    public IReadOnlyList<string>? ClipNames => _clips is { } clips && _project.Catalog.KnownClipsOf(Path) is { } known ? [.. known.Where(static name => name.Length > 0).Union(clips.Named)] : null;

    /// <summary>What the model's last import baked for its ragdoll (the number of parts), read from its model file; null for an asset that is not a model or is not imported yet.</summary>
    public int? BakedRagdollParts => _ragdoll is not null && Info.Artifact is not null ? _project.ModelRagdolls.PartCountOf(Path) : null;

    /// <summary>The file has a <c>.wimp</c>.</summary>
    public bool SidecarExists { get; private set; }

    /// <summary>The text of the <c>.wimp</c> as it was read (empty when there is none), for showing as it is.</summary>
    public string SidecarText => _text;

    /// <summary>
    /// Why the file cannot be edited by the form (it is not valid settings, is not text, is too big, or was written by a newer engine); null when it can. The form is then read-only and shows the text; <see cref="Revert"/>
    /// reads the file again once it was fixed by hand.
    /// </summary>
    public string? LoadProblem { get; private set; }

    /// <summary>The file is not in the game's own folder (a package's, read-only): the form shows the settings and changes none.</summary>
    public bool ReadOnly { get; private set; }

    /// <summary>What is wrong with the settings as they stand, apart from one setting's own <see cref="ImportField.Problem"/> (a rule between settings, or the importer's reader refusing the text).</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>Why the last <see cref="Apply"/> did less than it was asked to (a refusal, a write that failed); null after one that did it all, and after an edit or a <see cref="Revert"/>.</summary>
    public string? ApplyProblem { get; private set; }

    /// <summary>Every setting is valid and the text that would be written is one the importer reads.</summary>
    public bool IsValid => LoadProblem is null && _problems.Count == 0 && _fields.All(f => f.Problem is null) && _collision?.Problem is null && _ragdoll?.Problem is null;

    /// <summary>The person changed a setting that has not been written.</summary>
    public bool Dirty => _fields.Any(f => f.Changed) || _collision?.Changed == true || _ragdoll?.Changed == true || _clips?.Changed == true;

    /// <summary>
    /// The <c>.wimp</c> changed on disk, in its settings, while the person had edits: <see cref="Apply"/> is refused until <see cref="Revert"/> reads it again. (A change that is only what the importer writes, the UID, the
    /// hash of the source, the sub-assets, is taken in without a word.)
    /// </summary>
    public bool ChangedOnDisk => _changedOnDisk;

    /// <summary>What the project knows about the asset's import, read when the files change.</summary>
    public ImportInfo Info { get; private set; } = new(-1, null, "", AssetUid.None, null, -1, [], [], null);

    // ---- Reading -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the <c>.wimp</c> again, dropping every edit (<i>Revert</i>), and the chance to <see cref="Restore"/> the settings an earlier <see cref="Apply"/> replaced.</summary>
    public void Revert()
    {
        _applied = null;
        Reload();
    }

    private void Reload()
    {
        ApplyProblem = null;
        _fields.Clear();
        _problems.Clear();
        _elements.Clear();
        _changedOnDisk = false;
        LoadProblem = null;
        _seenVersion = _project.AssetsVersion;
        VirtualFileSystem? files = _project.Session.Files;
        IAssetImporter? importer = ImporterOf(Path);
        ImporterName = importer?.Name;
        ReadOnly = files is null || !files.CanWrite(SidecarPath) || !Path.StartsWith("res://", StringComparison.Ordinal);
        _disk = [];
        _text = "";
        SidecarExists = false;
        if (files is not null)
        {
            try
            {
                SidecarExists = files.FileExists(SidecarPath);
                if (SidecarExists)
                {
                    _disk = files.ReadAllBytes(SidecarPath);
                    _text = new UTF8Encoding(false, true).GetString(_disk);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException)
            {
                LoadProblem = $"{SidecarPath} could not be read: {e.Message}";
            }
            catch (DecoderFallbackException)
            {
                LoadProblem = $"{SidecarPath} is not text (UTF-8): it cannot be edited here.";
            }
        }

        ImportSettings? settings = null;
        XmlNode? root = null;
        if (LoadProblem is null && _text.Length > 0)
        {
            try
            {
                settings = ImportSettings.Parse(_text.TrimStart('\uFEFF'), SidecarPath);
                root = XmlNode.Parse(_text.TrimStart('\uFEFF'), SidecarPath);
            }
            catch (ContentException e)
            {
                LoadProblem = e.Message;
            }
        }

        foreach (ImportSettingDef def in ImporterName is null ? [] : ImportSettingTable.For(ImporterName))
        {
            string? written = root?.Attribute(def.Name);
            string original = def.CanonicalDefault;
            if (written is not null && def.Check(written, out string canonical) is null)
            {
                original = canonical;
            }

            _fields.Add(new ImportField(def, original, written is not null));
        }

        _collision = ImporterName == "model" ? new ImportCollisionField(settings?.Collision, root?.Children.Any(c => c.Name == ImportSidecar.CollisionName) == true) : null;
        _ragdoll = ImporterName == "model" ? new ImportRagdollField(settings?.Ragdoll) : null;
        _clips = ImporterName == "model" ? new ImportClipsField(settings?.Clips ?? []) : null;
        if (settings is not null)
        {
            ListElements(settings);
        }

        Validate();
        ReadInfo();
    }

    private IAssetImporter? ImporterOf(string path) =>
        path.Split('/').Any(segment => segment.StartsWith('.')) || path.Contains("/" + AssetImporter.CacheFolder + "/", StringComparison.Ordinal)
            ? null
            : _project.Importers.FirstOrDefault(i => i.Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    private void ListElements(ImportSettings settings)
    {
        void Add(int count, string one, string many)
        {
            if (count > 0)
            {
                _elements.Add($"{count} {(count == 1 ? one : many)}");
            }
        }

        Add(settings.Variants.Count, "shader variant", "shader variants");
        Add(settings.MaterialRemaps.Count, "material remap", "material remaps");
        Add(settings.Sockets.Count, "socket", "sockets");
        Add(settings.Clips.Count(static c => c.Loop || c.Start is not null || c.End is not null), "part of an animation clip", "parts of animation clips");
        Add(settings.Lods.Count, "level of detail", "levels of detail");
    }

    /// <summary>
    /// Looks at the files again when they changed (the hot reloader saw changes, an import ended): the information is read again, and a <c>.wimp</c> that is not what was read is taken in (when the person has no edits,
    /// or the change is only what the importer writes) or flagged (<see cref="ChangedOnDisk"/>). Call it once a frame.
    /// </summary>
    public void Update()
    {
        if (_seenVersion == _project.AssetsVersion)
        {
            return;
        }

        _seenVersion = _project.AssetsVersion;
        if (DiskText() is { } disk && !disk.SequenceEqual(_disk))
        {
            string newText = SafeText(disk);
            if (!Dirty)
            {
                Reload();
                return;
            }

            if (string.Equals(ImportSettings.KeyText(newText.TrimStart('\uFEFF')), ImportSettings.KeyText(_text.TrimStart('\uFEFF')), StringComparison.Ordinal))
            {
                _disk = disk;           // the importer wrote its UID, the hash of the source, the sub-assets: the settings are the same, the edits stand
                _text = newText;
            }
            else
            {
                _changedOnDisk = true;
            }
        }

        ReadInfo();
    }

    private byte[]? DiskText()
    {
        try
        {
            return _project.Session.Files is { } files && files.FileExists(SidecarPath) ? files.ReadAllBytes(SidecarPath) : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException)
        {
            return null;
        }
    }

    private static string SafeText(byte[] bytes) => new UTF8Encoding(false, false).GetString(bytes);

    // ---- Editing -----------------------------------------------------------------------------------------------------------------------

    /// <summary>The setting called <paramref name="name"/>, or null.</summary>
    public ImportField? Field(string name) => _fields.FirstOrDefault(f => f.Def.Name == name);

    /// <summary>
    /// Gives a setting a value (what was typed or picked). The text is checked at once: a value that is not one leaves the setting with its <see cref="ImportField.Problem"/> and stops <see cref="Apply"/>; it is
    /// kept, so the person sees and fixes what they typed. Returns false when the setting is unknown or the form cannot be edited.
    /// </summary>
    public bool Set(string name, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Field(name) is not { } field || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        field.Text = text;
        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Chooses the collision shape of a model (<c>none</c>, <c>box</c>, <c>convex_hull</c>, <c>decomposed</c>, <c>mesh</c>). False when the asset is not a model or the form cannot be edited; a word that is none of them is kept as a problem.</summary>
    public bool SetCollisionKind(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (_collision is not { } collision || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        collision.Kind = kind.Trim();
        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Sets one of the numbers of a decomposed or convex hull shape: <c>maxHulls</c>, <c>resolution</c> or <c>maxVerticesPerHull</c>. A number out of its range is kept as a problem. False for another name, an asset that is not a model, or a form that cannot be edited.</summary>
    public bool SetCollisionNumber(string name, int value)
    {
        if (_collision is not { } collision || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        switch (name)
        {
            case "maxHulls":
                collision.MaxHulls = value;
                break;
            case "resolution":
                collision.Resolution = value;
                break;
            case "maxVerticesPerHull":
                collision.MaxVerticesPerHull = value;
                break;
            default:
                return false;
        }

        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Puts the collision shape back to none: the element is taken out of the file when the settings are applied.</summary>
    public bool ResetCollision()
    {
        if (_collision is not { } collision || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        collision.Reset();
        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Makes the model get a ragdoll when it is imported, or not. False when the asset is not a model or the form cannot be edited.</summary>
    public bool SetRagdollEnabled(bool enabled)
    {
        if (_ragdoll is not { } ragdoll || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        ragdoll.Enabled = enabled;
        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Sets the mass (<c>mass</c>), the scale of the radii (<c>radiusScale</c>) of the ragdoll; a number out of its range is kept as a problem. False for another name, an asset that is not a model, or a form that cannot be edited.</summary>
    public bool SetRagdollNumber(string name, float value)
    {
        if (_ragdoll is not { } ragdoll || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        switch (name)
        {
            case "mass":
                ragdoll.Mass = value;
                break;
            case "radiusScale":
                ragdoll.RadiusScale = value;
                break;
            default:
                return false;
        }

        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Sets the joints that get a part (their names, separated by spaces; empty lets the import choose). False when the asset is not a model or the form cannot be edited.</summary>
    public bool SetRagdollBones(string bones)
    {
        ArgumentNullException.ThrowIfNull(bones);
        if (_ragdoll is not { } ragdoll || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        ragdoll.Bones = bones;
        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Takes the ragdoll out: the element is taken out of the file when the settings are applied.</summary>
    public bool ResetRagdoll()
    {
        if (_ragdoll is not { } ragdoll || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        ragdoll.Reset();
        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Says whether <paramref name="clip"/> moves <paramref name="part"/> of a character that has root motion, or keeps it in the pose. False when the asset is not a model or the form cannot be edited.</summary>
    public bool SetClipMoves(string clip, RootMotionParts part, bool moves)
    {
        ArgumentException.ThrowIfNullOrEmpty(clip);
        if (_clips is not { } clips || LoadProblem is not null || ReadOnly)
        {
            return false;
        }

        clips[clip] = moves ? clips[clip] | part : clips[clip] & ~part;
        ApplyProblem = null;
        Validate();
        return true;
    }

    /// <summary>Puts a setting back to its default: the attribute is taken out of the file when the settings are applied.</summary>
    public bool Reset(string name) => Field(name) is { } field && Set(name, field.Def.CanonicalDefault);

    /// <summary>Validates every setting and the rules between them, and reads the text that would be written with the importer's reader. Sets <see cref="Problems"/> and each setting's problem.</summary>
    private void Validate()
    {
        _problems.Clear();
        foreach (ImportField field in _fields)
        {
            field.Problem = field.Def.Check(field.Text, out _);
        }

        _collision?.Validate();
        _ragdoll?.Validate();
        if (LoadProblem is not null || _fields.Any(f => f.Problem is not null) || _collision?.Problem is not null || _ragdoll?.Problem is not null)
        {
            return;
        }

        CheckRules();
        if (_problems.Count > 0)
        {
            return;
        }

        try
        {
            string text = Candidate();
            if (text.Length > 0 || SidecarExists) // no file and no change: nothing would be written, so there is nothing to read (the defaults apply)
            {
                _ = ImportSettings.Parse(text.TrimStart('\uFEFF'), SidecarPath);
            }
        }
        catch (Exception e) when (e is ContentException or ArgumentException)
        {
            _problems.Add(e.Message);
        }
    }

    // What the importers refuse that the schema does not say.
    private void CheckRules()
    {
        if (ImporterName == "image" && Value("channels") == "r" && Value("normalMap") == "true")
        {
            _problems.Add("A texture cannot be a normal map (normalMap) and a mask of one channel (channels r) at once: turn one of them off.");
        }

        if (ImporterName != "sound")
        {
            return;
        }

        if (Value("preload") == "pcm" && Value("stream") == "true")
        {
            _problems.Add("Imported as pcm and stream cannot go together: samples are not decoded as they play. Choose source, or turn stream off.");
        }

        string start = Value("loopStart");
        string end = Value("loopEnd");
        if (end.Length > 0 && long.Parse(end, CultureInfo.InvariantCulture) <= (start.Length > 0 ? long.Parse(start, CultureInfo.InvariantCulture) : 0))
        {
            _problems.Add($"The loop ends at frame {end}, which is not after where it starts ({(start.Length > 0 ? start : "0")}): the loop end has to be after the loop start.");
        }
    }

    private string Value(string name) => Field(name) is { } field && field.Def.Check(field.Text, out string canonical) is null ? canonical : "";

    /// <summary>The text of the <c>.wimp</c> with the person's changes, as <see cref="ImportSidecar.SetAttributes"/> makes it: only the changed attributes differ from <see cref="SidecarText"/>.</summary>
    /// <exception cref="ContentException">The text cannot be edited as text (it is not an <c>Import</c> element).</exception>
    public string Candidate()
    {
        var edits = new List<KeyValuePair<string, string?>>();
        foreach (ImportField field in _fields.Where(f => f.Changed))
        {
            _ = field.Def.Check(field.Text, out string canonical);
            edits.Add(new KeyValuePair<string, string?>(field.Def.Name, field.IsDefault ? null : canonical));
        }

        string text = edits.Count == 0 ? _text : ImportSidecar.SetAttributes(_text, edits);
        text = _collision is { Changed: true } collision ? ImportSidecar.SetCollision(text, collision.ElementText()) : text;
        text = _ragdoll is { Changed: true } ragdoll ? ImportSidecar.SetRagdoll(text, ragdoll.ElementText()) : text;
        return (_clips?.Changes() ?? []).Aggregate(text, static (edited, change) => ImportSidecar.SetClipRootMotion(edited, change.Clip, change.Now));
    }

    // ---- Applying ----------------------------------------------------------------------------------------------------------------------

    /// <summary>The label of the button that applies: <i>Apply and re-import</i> when there is something to write, <i>Re-import</i> when there is not.</summary>
    public string ApplyLabel => Dirty ? "Apply and re-import" : "Re-import";

    /// <summary>Why <see cref="Apply"/> would be refused now, or null when it would go ahead.</summary>
    public string? CannotApply
    {
        get
        {
            if (!HasImporter)
            {
                return "No importer takes this file.";
            }

            if (_project.IsPlaying)
            {
                return "Stop the game before importing.";
            }

            if (_project.ImportBusy)
            {
                return "An import is running: try again when it has ended.";
            }

            if (ReadOnly)
            {
                return "This file is not in the game's own folder: its import settings are read-only.";
            }

            if (LoadProblem is not null)
            {
                return "The import settings file cannot be edited here: " + LoadProblem;
            }

            if (_changedOnDisk)
            {
                return ChangedOnDiskMessage;
            }

            if (_fields.FirstOrDefault(f => f.Problem is not null) is { } bad)
            {
                return bad.Problem;
            }

            if (_collision?.Problem is { } collisionProblem)
            {
                return collisionProblem;
            }

            if (_ragdoll?.Problem is { } ragdollProblem)
            {
                return ragdollProblem;
            }

            return _problems.Count > 0 ? _problems[0] : null;
        }
    }

    /// <summary>
    /// <em>Saves the changed settings to the <c>.wimp</c> (making it when there is none), then imports this asset again</em> on a worker. The importer's gate is taken first, so when it cannot be had nothing is written and the
    /// reason is in the result; the settings are written under it, so the job that follows imports the file that was written and nobody else writes it meanwhile. Nothing is written either when something else refuses it
    /// (see <see cref="CannotApply"/>), when the file is not what was read, or when it cannot be written. With nothing changed it only re-imports. When the import then fails the settings stay saved:
    /// <see cref="Restore"/> puts the earlier ones back.
    /// </summary>
    public ApplyOutcome Apply()
    {
        ApplyOutcome outcome = ApplyCore();
        ApplyProblem = outcome.Problem;
        return outcome;
    }

    private ApplyOutcome ApplyCore()
    {
        if (CannotApply is { } refusal)
        {
            return new ApplyOutcome(false, false, refusal);
        }

        _wroteNow = false;
        bool started = _project.TryStartReimport(Path, out string? problem, Dirty ? WriteSettings : null);
        if (started)
        {
            _project.NotifyAssetsChanged();   // the sidecar changed: the status and the list look again
        }

        return new ApplyOutcome(_wroteNow, started, started ? null : problem);
    }

    private bool _wroteNow;

    /// <summary>
    /// Takes in what is on disk when it is the file that was read, or differs only in what the importer writes (it is then the one the edits are made to); false when its settings are not the ones that were read
    /// (<see cref="ChangedOnDisk"/> is then set).
    /// </summary>
    private bool TakeDisk(byte[]? now)
    {
        if (now is not null && now.SequenceEqual(_disk))
        {
            return true;
        }

        string nowText = now is null ? "" : SafeText(now);
        if (now is null || !string.Equals(ImportSettings.KeyText(nowText.TrimStart('\uFEFF')), ImportSettings.KeyText(_text.TrimStart('\uFEFF')), StringComparison.Ordinal))
        {
            _changedOnDisk = true;
            return false;
        }

        _disk = now;      // only what the importer writes differs: the settings are the ones that were read
        _text = nowText;
        return true;
    }

    /// <summary>Writes the person's changes, with the importer's gate held by the caller; the reason it did not, or null.</summary>
    private string? WriteSettings()
    {
        VirtualFileSystem files = _project.Session.Files!;
        if (!TakeDisk(DiskText()))
        {
            return ChangedOnDiskMessage;
        }

        string candidate;
        IReadOnlyList<KeyValuePair<string, string?>> undo;
        bool collisionChanged = _collision?.Changed == true;
        string? collisionBefore = collisionChanged ? ImportSidecar.ReadCollision(_text) : null;
        bool ragdollChanged = _ragdoll?.Changed == true;
        string? ragdollBefore = ragdollChanged ? ImportSidecar.ReadRagdoll(_text) : null;
        List<(string, RootMotionParts)> clipsBefore = [.. (_clips?.Changes() ?? []).Select(static change => (change.Clip, change.Before))];
        try
        {
            candidate = Candidate();
            XmlNode before = _text.Length == 0 ? XmlNode.Parse("<Import/>", SidecarPath) : XmlNode.Parse(_text.TrimStart('\uFEFF'), SidecarPath);
            undo = [.. _fields.Where(f => f.Changed).Select(f => new KeyValuePair<string, string?>(f.Def.Name, before.Attribute(f.Def.Name)))];
        }
        catch (ContentException e)
        {
            return e.Message;
        }

        if (!string.Equals(candidate, _text, StringComparison.Ordinal))
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(candidate);
            BeforeReplaceHook?.Invoke();
            byte[]? again = DiskText();
            if (again is null || !again.SequenceEqual(_disk))
            {
                return TakeDisk(again)
                    ? $"{SidecarPath} was changed while it was being saved (by the importer, not in its settings): nothing was written. Apply again."
                    : ChangedOnDiskMessage;
            }

            try
            {
                files.WriteAllBytes(SidecarPath, bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException)
            {
                return $"{SidecarPath} could not be written: {e.Message}";
            }

            _wroteNow = true;
            _applied = new AppliedSettings(SidecarExists, _disk, bytes, undo, collisionChanged, collisionBefore, ragdollChanged, ragdollBefore, clipsBefore);
        }

        Reload();
        return null;
    }

    /// <summary>The settings an <see cref="Apply"/> replaced can be put back: it wrote them, its import did not work (or did not start), and the file still holds what it wrote.</summary>
    public bool CanRestore => RestoreProblem is null;

    /// <summary>Why <see cref="Restore"/> would do nothing now, or null when it would go ahead.</summary>
    public string? RestoreProblem
    {
        get
        {
            if (_applied is null)
            {
                return "No settings were applied here.";
            }

            if (IsImporting || _project.ImportBusy)
            {
                return "An import is running: try again when it has ended.";
            }

            if (_project.IsPlaying)
            {
                return "Stop the game before changing the settings.";
            }

            if (Phase == ImportPhase.Done)
            {
                return "The last import worked: there is nothing to put back.";
            }

            return null;
        }
    }

    /// <summary>
    /// Puts back the settings that the last <see cref="Apply"/> replaced, for the case that its import failed and the person would rather have the file as it was than fix the new settings: the file as it was before is written
    /// again (exactly, when it still is what Apply wrote; when the importer has added its UID, hashes or sub-assets since, only the attributes Apply changed are put back and those additions stay). A file that Apply made is deleted only while it holds nothing but what Apply wrote; with the importer's data in it the file stays and only
    /// Apply's attributes are taken out. Nothing is written when the
    /// file is no longer what Apply wrote (someone changed its settings since). Returns the reason it did nothing, or null.
    /// </summary>
    public string? Restore()
    {
        string? problem = RestoreCore();
        ApplyProblem = problem;
        return problem;
    }

    private string? RestoreCore()
    {
        if (RestoreProblem is { } refusal)
        {
            return refusal;
        }

        AppliedSettings applied = _applied!;
        if (!_project.ImportGate.TryEnter())
        {
            return "An import is running: try again when it has ended.";
        }

        try
        {
            VirtualFileSystem files = _project.Session.Files!;
            byte[]? now = DiskText();
            if (now is null)
            {
                return $"{SidecarPath} could not be read.";
            }

            byte[] restored;
            if (now.SequenceEqual(applied.Written))
            {
                if (!applied.ExistedBefore)
                {
                    files.Delete(SidecarPath);
                    FinishRestore();
                    return null;
                }

                restored = applied.Before;
            }
            else
            {
                string written = SafeText(applied.Written);
                string current = SafeText(now);
                if (!string.Equals(ImportSettings.KeyText(current.TrimStart('\uFEFF')), ImportSettings.KeyText(written.TrimStart('\uFEFF')), StringComparison.Ordinal))
                {
                    return $"{SidecarPath} was changed since the settings were applied: nothing was put back. Revert to read it again.";
                }

                string back = ImportSidecar.SetAttributes(current, applied.Undo);
                back = applied.CollisionChanged ? ImportSidecar.SetCollision(back, applied.CollisionBefore) : back;
                back = applied.RagdollChanged ? ImportSidecar.SetRagdoll(back, applied.RagdollBefore) : back;
                restored = new UTF8Encoding(false).GetBytes(applied.ClipsBefore.Aggregate(back, static (text, clip) => ImportSidecar.SetClipRootMotion(text, clip.Clip, clip.Before)));
            }

            files.WriteAllBytes(SidecarPath, restored);
            FinishRestore();
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException or ContentException)
        {
            return $"{SidecarPath} could not be restored: {e.Message}";
        }
        finally
        {
            _project.ImportGate.Exit();
        }
    }

    private void FinishRestore()
    {
        _applied = null;
        Reload();
        _project.NotifyAssetsChanged();
    }

    // ---- The import --------------------------------------------------------------------------------------------------------------------

    /// <summary>The re-import this asset's <c>.wimp</c> was applied for is running: a worker holds the importer.</summary>
    public bool IsImporting => _project.Job is { ReimportPath: { } path } && path == Path;

    /// <summary>The last re-import of this asset in this session, or null.</summary>
    private ReimportOutcome? Outcome => _project.LastReimport is { } last && last.Path == Path ? last : null;

    /// <summary>Where the import stands.</summary>
    public ImportPhase Phase => IsImporting ? ImportPhase.Importing : Outcome is { } outcome ? (outcome.Success ? ImportPhase.Done : ImportPhase.Failed) : ImportPhase.Idle;

    /// <summary>What happened in the last import of the asset: <i>Imported car.glb again.</i>, or the importer's own reason it failed; empty before one ended.</summary>
    public string ResultMessage => IsImporting ? $"Importing {VfsPath.FileName(Path)}..." : Outcome?.Message ?? "";

    /// <summary>How long the last import took, or zero.</summary>
    public TimeSpan ResultElapsed => Outcome?.Elapsed ?? TimeSpan.Zero;

    /// <summary>How far the running import is, 0 to 1; the import of one asset does not report more than that it has started, so it is 0 while it runs.</summary>
    public float Progress => _project.Job is { ReimportPath: { } path } job && path == Path && job.Total > 0 ? (float)job.Done / job.Total : 0f;

    // ---- Information -------------------------------------------------------------------------------------------------------------------

    private void ReadInfo()
    {
        VirtualFileSystem? files = _project.Session.Files;
        if (files is null)
        {
            return;
        }

        IAssetImporter? importer = ImporterOf(Path);
        AssetUid uid = AssetUid.None;
        try
        {
            uid = ImportSidecar.ReadUid(_text);
            if (uid.IsNone && _project.Session.World.Assets is { } assets)
            {
                uid = assets.UidOf(Path);
            }
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException)
        {
            // The UID is information only.
        }

        string? artifact = null;
        string? key = null;
        var subAssets = new List<SubAssetInfo>();
        IReadOnlyList<string> dependencies = [];
        try
        {
            string source = Path.StartsWith("res://", StringComparison.Ordinal) ? Path["res://".Length..] : Path;
            if (Path.StartsWith("res://", StringComparison.Ordinal) && AssetImporter.LoadIndex(files).FirstOrDefault(e => e.Source == source) is { } entry)
            {
                artifact = "res://" + entry.Artifact;
                key = entry.Key;
                dependencies = [.. entry.Dependencies.Select(d => "res://" + d)];
                var listed = new List<ImportSubAsset>();
                if (LoadProblem is null && _text.Length > 0)
                {
                    listed.AddRange(ImportSettings.Parse(_text.TrimStart('\uFEFF'), SidecarPath).SubAssets);
                }

                foreach (ImportSubAsset sub in listed)
                {
                    ImportedSubAsset? file = entry.SubAssets.FirstOrDefault(f => f.Name == sub.Name);
                    subAssets.Add(new SubAssetInfo(sub.Name, file is null ? null : "res://" + file.Path, sub.Uid, file is null ? -1 : SizeOf(files, "res://" + file.Path)));
                }

                foreach (ImportedSubAsset file in entry.SubAssets.Where(f => listed.All(l => l.Name != f.Name)))
                {
                    subAssets.Add(new SubAssetInfo(file.Name, "res://" + file.Path, AssetUid.None, SizeOf(files, "res://" + file.Path)));
                }
            }
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            // The index does not read: what is known stays, and the status says the rest.
        }

        string infoSource = Path.StartsWith("res://", StringComparison.Ordinal) ? Path["res://".Length..] : Path;
        Info = new ImportInfo(SizeOf(files, Path), importer?.Name, importer is null ? "" : $"{importer.FingerprintFor(infoSource)} (importer version {AssetImporter.ImporterVersion})", uid, artifact, artifact is null ? -1 : SizeOf(files, artifact), subAssets, dependencies, key);
    }

    /// <summary>
    /// What the read-only section shows, as label and value: the source and its size, where the import stands, the importer, the UID, the artifact and the files beside it with their UIDs, what the import read, and how
    /// the last import of the asset went.
    /// </summary>
    public IReadOnlyList<(string Label, string Value)> InfoRows
    {
        get
        {
            ImportInfo info = Info;
            var rows = new List<(string, string)> { ("Source", $"{Path} ({SizeText(info.SourceBytes)})") };
            if (!HasImporter)
            {
                rows.Add(("Import", "No importer takes this file: it is used as it is."));
                return rows;
            }

            rows.Add(("Status", _project.Browser.StatusOf(Path) switch     // asked each time: it is found on a worker, some frames after the files changed
            {
                AssetStatus.UpToDate => "imported, up to date",
                AssetStatus.Stale => "changed since it was imported",
                AssetStatus.NotImported => "not imported",
                AssetStatus.NotImportable => "not imported by this project",
                _ => "not looked at yet",
            }));
            rows.Add(("Importer", $"{info.ImporterName}, {info.ImporterFingerprint}"));
            rows.Add(("UID", info.Uid.IsNone ? "none yet (the first import makes one)" : info.Uid.ToString()));
            rows.Add(("Settings", SidecarExists ? SidecarPath : "no .wimp file: the defaults (applying settings makes one)"));
            rows.Add(("Artifact", info.Artifact is null ? "none" : $"{info.Artifact} ({SizeText(info.ArtifactBytes)})"));
            foreach (SubAssetInfo sub in info.SubAssets)
            {
                rows.Add(("Sub-asset", $"{sub.Name}: {(sub.Path is null ? "inside the artifact" : $"{sub.Path} ({SizeText(sub.Bytes)})")}, {(sub.Uid.IsNone ? "no UID" : sub.Uid.ToString())}"));
            }

            if (info.Dependencies.Count > 0)
            {
                rows.Add(("Reads", string.Join(", ", info.Dependencies.Take(8)) + (info.Dependencies.Count > 8 ? $" and {info.Dependencies.Count - 8} more" : "")));
            }

            if (info.Key is not null)
            {
                rows.Add(("Import key", info.Key));
            }

            if (Outcome is { } outcome)
            {
                rows.Add(("Last import", $"{(outcome.Success ? "worked" : "failed")} in {outcome.Elapsed.TotalSeconds:0.0} s: {outcome.Message}"));
            }

            return rows;
        }
    }

    /// <summary>The size of a file in bytes, or -1 when it cannot be read.</summary>
    public static long SizeOf(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            if (files.TryGetPhysicalPath(path) is { } physical)
            {
                var info = new FileInfo(physical);
                return info.Exists ? info.Length : -1;
            }

            using Stream stream = files.OpenRead(path);
            return stream.CanSeek ? stream.Length : -1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException or NotSupportedException)
        {
            return -1;
        }
    }

    /// <summary>A size as a person reads it (<c>12.5 KB</c>); <c>unknown</c> for -1.</summary>
    public static string SizeText(long bytes) => bytes switch
    {
        < 0 => "unknown",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB",
    };
}
