using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;

namespace Weft.Editor.Assets;

/// <summary>What a <see cref="NamePrompt"/> makes.</summary>
public enum PromptKind
{
    /// <summary>A folder.</summary>
    NewFolder,

    /// <summary>A document from a template.</summary>
    NewAsset,

    /// <summary>A new name for a file or folder (<see cref="NamePrompt.Source"/>).</summary>
    Rename,
}

/// <summary>
/// The question "what is it called?" that <b>New folder</b> and <b>New</b> &gt; a document ask: the text typed so far, the name it would make and what is wrong with it (<see cref="Problem"/>, looked at again at every
/// change). The panel shows <see cref="Title"/>, a text field for <see cref="Text"/>, <see cref="Suffix"/> after it and <see cref="Problem"/> under it, and <c>Create</c> is disabled while there is one.
/// </summary>
public sealed class NamePrompt
{
    private readonly Func<string, string?> _check;
    private readonly string _suffix;
    private string _text;
    private bool _changeExtension;

    internal NamePrompt(PromptKind kind, string title, string text, string suffix, string folder, Func<string, string?> check, AssetTemplate? template = null, TemplateOption? option = null, string? source = null)
    {
        Source = source;
        Kind = kind;
        Title = title;
        _text = text;
        _suffix = suffix;
        Folder = folder;
        _check = check;
        Template = template;
        Option = option;
    }

    /// <summary>A folder or a document.</summary>
    public PromptKind Kind { get; }

    /// <summary>The file was made a moment ago and this is its first name (see <see cref="MoveDialogModel.KeepsHistory"/>).</summary>
    internal bool Fresh { get; set; }

    /// <summary>The title of the dialog, which says what it does (<c>New material</c>, <c>Rename folder</c>).</summary>
    public string Title { get; }

    /// <summary>The line above the field: what is made, or what is renamed, and in which folder.</summary>
    public string Question => Source is { } renamed ? $"Rename {Weft.Content.FileSystem.VfsPath.FileName(renamed)} in {Folder}" : $"{Title} in {Folder}";

    /// <summary>The folder it is made in.</summary>
    public string Folder { get; }

    /// <summary>The extension that is added to the name when it does not end with it (<c>.wmat</c>); empty for a folder. In a rename the extension is kept as it is until <see cref="ChangeExtension"/> is set.</summary>
    public string Suffix => Kind == PromptKind.Rename && _changeExtension ? "" : _suffix;

    /// <summary>For a rename of a file: the text holds the whole name, extension included, and the extension may be changed (which changes what kind of file the game takes it for: <see cref="Warning"/>). While false the text is the name without its extension.</summary>
    public bool ChangeExtension
    {
        get => _changeExtension;
        set
        {
            if (Kind != PromptKind.Rename || _suffix.Length == 0 || value == _changeExtension)
            {
                return;
            }

            string name = FileName;
            _changeExtension = value;
            _text = value ? name : name.EndsWith(_suffix, StringComparison.OrdinalIgnoreCase) ? name[..^_suffix.Length] : name;
        }
    }

    /// <summary>For a rename that changes the extension: what that means. Null otherwise.</summary>
    public string? Warning => Kind == PromptKind.Rename && _suffix.Length > 0 && !FileName.EndsWith(_suffix, StringComparison.OrdinalIgnoreCase)
        ? $"The extension changes from {_suffix} to {Path.GetExtension(FileName)}: the game treats a file by its extension, so it will be taken for another kind of file, and what the importer made from it is removed."
        : null;

    /// <summary>For <see cref="PromptKind.Rename"/>, the path of what is renamed; null otherwise.</summary>
    public string? Source { get; }

    /// <summary>What the button that accepts the name says.</summary>
    public string AcceptLabel => Kind == PromptKind.Rename ? "Rename" : "Create";

    /// <summary>The template of a document; null for a folder.</summary>
    public AssetTemplate? Template { get; }

    /// <summary>The choice made for the template (the shader), or null.</summary>
    public TemplateOption? Option { get; }

    /// <summary>What was typed. Changing it looks at <see cref="Problem"/> again.</summary>
    public string Text
    {
        get => _text;
        set => _text = value ?? "";
    }

    /// <summary>What is wrong with the name as typed (it is empty, it has a character no file name can have, a file of that name is there), or null when it can be created.</summary>
    public string? Problem => _check(Kind == PromptKind.Rename ? FileName : _text);

    /// <summary>The file name the text makes, with its extension.</summary>
    public string FileName => Suffix.Length > 0 && !_text.Trim().EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) ? _text.Trim() + Suffix : _text.Trim();
}

public sealed partial class AssetBrowserModel
{
    private readonly Dictionary<string, (int Version, IReadOnlyList<TemplateOption> Options)> _templateOptions = new(StringComparer.Ordinal);

    /// <summary>The question that waits for an answer (<see cref="BeginNewFolder"/>, <see cref="BeginNew"/>), or null.</summary>
    public NamePrompt? Prompt { get; private set; }

    /// <summary>Whether a folder or a document can be made in <see cref="Folder"/>: the file system takes writes there (a package that is read-only does not). <paramref name="reason"/> says why not.</summary>
    public bool CanCreateHere(out string reason)
    {
        reason = "";
        if (_project.IsPlaying)
        {
            reason = "Stop the game first: its files are open while it runs.";
            return false;
        }

        if (Files is null || !CanWriteAt(VfsPath.Combine(Folder, "x")))
        {
            reason = $"{Folder}: {ReadOnlyReason(VfsPath.Combine(Folder, "x")) ?? "It is read-only."}";
            return false;
        }

        return true;
    }

    /// <summary>Asks for the name of a new folder in <see cref="Folder"/>; false (with <see cref="Notice"/>) when none can be made there.</summary>
    public bool BeginNewFolder()
    {
        if (!CanCreateHere(out string reason))
        {
            Notice = reason;
            return false;
        }

        string folder = Folder;
        Prompt = new NamePrompt(PromptKind.NewFolder, "New folder", UniqueName(folder, "New Folder", ""), "", folder, name => name.Trim().Length == 0 ? "Type a name." : ProblemWith(folder, name.Trim()));
        return true;
    }

    /// <summary>Asks for the name of a new document made from <paramref name="template"/> (with <paramref name="option"/> when the template needs a choice) in <see cref="Folder"/>; false (with <see cref="Notice"/>) when none can be made there or the choice is missing, and false when the template has to be in a package and the folder is not in one (<see cref="PackageQuestion"/> then asks which).</summary>
    public bool BeginNew(AssetTemplate template, TemplateOption? option = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!CanCreateHere(out string reason))
        {
            Notice = reason;
            return false;
        }

        if (template.NeedsOption && option is null)
        {
            Notice = UnavailableReason(template) ?? $"Choose the {template.OptionTitle?.ToLowerInvariant()} first.";
            return false;
        }

        if (NeedsPackage(template))
        {
            _ = AskPackage(template);
            return false;
        }

        string folder = Folder;
        string suffix = template.Format.Extension;
        string? Problem(string file) => ProblemWith(folder, file) ?? (template.Beside is { } beside ? ProblemWith(folder, beside(file)) : null);
        Prompt = new NamePrompt(PromptKind.NewAsset, $"New {template.Label.ToLowerInvariant()}", UniqueName(option is not null && template.NameFor is { } nameFor ? nameFor(option) : template.DefaultName, suffix, Problem), suffix, folder,
            name => name.Trim().Length == 0 ? "Type a name." : Problem(name.Trim().EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name.Trim() : name.Trim() + suffix), template, option);
        return true;
    }

    /// <summary>
    /// Makes a folder in <see cref="Folder"/> now, with a name nothing there has (<c>New Folder</c>, <c>New Folder 2</c>...), selects it, has the panel scroll to it (<see cref="TakeReveal"/>) and starts renaming it
    /// (<see cref="Prompt"/> is then its rename: the panel edits the name on its tile, and cancelling keeps the default one). Returns its path; null, with <see cref="Notice"/>, when it could not be made.
    /// </summary>
    public string? CreateFolder() => BeginNewFolder() ? Created(AcceptPrompt()) : null;

    /// <summary>The same for a document made from <paramref name="template"/> (with <paramref name="option"/> when it needs a choice): the name is the template's default one, made unique.</summary>
    public string? Create(AssetTemplate template, TemplateOption? option = null) => BeginNew(template, option) ? Created(AcceptPrompt()) : null;

    /// <summary>
    /// <see cref="Create"/> for the skeleton of the model at <paramref name="model"/>, which its import settings then name, and which has the model's sockets in place of them; the model is imported again. A model that names one already
    /// keeps what it has. Returns the path of the skeleton, with a <see cref="Notice"/> when it was made and the model could not be given it.
    /// </summary>
    public string? CreateSkeletonOf(string model)
    {
        if (Create(AssetTemplates.Find("skeleton")!, new TemplateOption(model, model)) is not { } path)
        {
            return null;
        }

        string? problem = null;
        try
        {
            VirtualFileSystem files = Files!;
            string sidecar = model + ImportSidecar.Suffix;
            string Text() => files.FileExists(sidecar) ? new UTF8Encoding(false, true).GetString(files.ReadAllBytes(sidecar)) : "";
            if (Text() is { Length: > 0 } now && !ImportSettings.Parse(now.TrimStart('\uFEFF'), sidecar).Skeleton.IsEmpty)
            {
                return path;
            }

            string reference = _project.Session.World.Assets!.RefOf(path).ToString();
            string[] sockets = [.. SkeletonAsset.Load(files, path).Sockets.Select(s => s.Name)];
            _ = _project.TryStartReimport(model, out problem, () =>
            {
                files.WriteAllBytes(sidecar, new UTF8Encoding(false).GetBytes(ImportSidecar.RemoveSockets(ImportSidecar.SetAttributes(Text(), [KeyValuePair.Create<string, string?>("skeleton", reference)]), sockets)));
                return null;
            });
            _project.NotifyAssetsChanged();
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException or DecoderFallbackException)
        {
            problem = e.Message;
        }

        if (problem is not null)
        {
            Notice = $"{path} was made, and {VfsPath.FileName(model)} does not use it yet (its import settings say which skeleton it has): {problem}";
        }

        return path;
    }

    // What a file made at once leaves for the person: the name is theirs to change, if they want to.
    private string? Created(string? path)
    {
        if (path is not null)
        {
            if (BeginRename(path))
            {
                Prompt!.Fresh = true;
            }
            else
            {
                Notice = "";    // it was made: that the name cannot be edited now is not worth saying
            }
        }

        return path;
    }

    /// <summary>Drops the question.</summary>
    public void CancelPrompt() => Prompt = null;

    /// <summary>
    /// The choices a template offers now (the project's shaders, the types its packages declare), looked up once until the files change. Empty for a template that needs none.
    /// </summary>
    public IReadOnlyList<TemplateOption> OptionsOf(AssetTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.Options is null)
        {
            return [];
        }

        Refresh();
        if (_templateOptions.TryGetValue(template.Id, out var known) && known.Version == _project.AssetsVersion)
        {
            return known.Options;
        }

        IReadOnlyList<TemplateOption> options = Files is null ? [] : template.Options(new TemplateContext(_project));
        _templateOptions[template.Id] = (_project.AssetsVersion, options);
        return options;
    }

    /// <summary>Why <paramref name="template"/> cannot be made now (a material in a project with no shader), or null when it can.</summary>
    public string? UnavailableReason(AssetTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.NeedsOption && OptionsOf(template).Count == 0)
        {
            return template.MissingOption ?? $"There is nothing to choose for the {template.OptionTitle?.ToLowerInvariant()}.";
        }

        return null;
    }

    /// <summary>
    /// Makes what the question asked for: the folder, or the document through its template. Returns the path made, selects it and has the panel scroll to it. When the name is wrong, a file is there, the file system
    /// refuses or the template cannot write its document, nothing is left behind, it returns null and <see cref="Notice"/> says why (the question stays open for a name problem, and closes for the rest).
    /// </summary>
    public string? AcceptPrompt()
    {
        if (Prompt is not { } prompt)
        {
            return null;
        }

        if (prompt.Kind == PromptKind.Rename)
        {
            return AcceptRename() ? prompt.Source : null;
        }

        if (prompt.Problem is { } problem)
        {
            Notice = problem;
            return null;
        }

        if (!CanCreateHere(out string reason) || Files is not { } files)
        {
            Notice = reason;
            Prompt = null;
            return null;
        }

        // The question was asked for a folder, which may no longer be the one shown: it is made where it was asked for.
        string path = VfsPath.Combine(prompt.Folder, prompt.FileName);
        string target = ResolveWritable(path);       // in a package's mod:// folder, the file is made through its res:// path (see WritableAlias)
        try
        {
            if (prompt.Kind == PromptKind.NewFolder)
            {
                files.CreateDirectory(target);
                Log.Info("Editor", $"Made the folder {target}");
            }
            else
            {
                prompt.Template!.Write(new TemplateContext(_project), target, prompt.Option);
                Log.Info("Editor", $"Made {target}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ContentException or ArgumentException or InvalidOperationException or FormatException)
        {
            Log.Error("Editor", $"Could not make {target}: {e.Message}");
            RemoveLeftover(files, target, prompt.Kind);
            Notice = $"{prompt.FileName} could not be made: {e.Message}";
            Prompt = null;
            return null;
        }

        Prompt = null;
        Notice = "";
        _project.NoteWritten(target);   // a document an importer takes (a visual shader) is imported in the background, not left for Re-import
        if (prompt.Folder == _folder)
        {
            Refresh();
            Select([path]);
            _reveal = path;
        }

        return path;
    }

    // A template that failed after it started writing (a prefab that was saved and then refused) leaves nothing: what is at the path is the failed attempt, since the name was free.
    private static void RemoveLeftover(VirtualFileSystem files, string path, PromptKind kind)
    {
        try
        {
            if (kind == PromptKind.NewAsset && files.FileExists(path))
            {
                files.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Editor", $"{path}: what a failed attempt left could not be removed: {e.Message}");
        }
    }

    /// <summary>What is wrong with <paramref name="fileName"/> as the name of a new file or folder in <paramref name="folder"/>, or null when it is fine.</summary>
    public string? ProblemWith(string folder, string fileName)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(fileName);
        if (NameProblem(fileName) is { } syntax)
        {
            return syntax;
        }

        if (Files is { } files)
        {
            string path = VfsPath.Combine(folder, fileName);
            if (files.Exists(path) || files.FileExists(path + ImportSidecar.Suffix))
            {
                return $"{fileName} is already in this folder.";
            }

            if (AssetNames.SiblingClash(files, folder, fileName) is { } listed)
            {
                return AssetNames.ClashMessage(fileName, listed, folder);
            }
        }

        return null;
    }

    /// <summary>What is wrong with <paramref name="fileName"/> as the name of one file or folder, whatever the folder (empty, slashes, a leading dot, characters some system refuses), or null.</summary>
    public static string? NameProblem(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (fileName.Length == 0)
        {
            return "Type a name.";
        }

        if (fileName.AsSpan().IndexOfAny('/', '\\') >= 0)
        {
            return "A name is the name of one file: it has no slashes. Open the folder first.";
        }

        if (fileName.StartsWith('.'))
        {
            return "A name that starts with a dot is hidden from the game and from this list.";
        }

        if (!VfsPath.IsValidSegment(fileName, out string? problem))
        {
            return $"That is not a name every system accepts: {problem}.";
        }

        return AssetNames.LengthProblem(fileName);
    }

    /// <summary>A name that nothing in <paramref name="folder"/> has: <paramref name="baseName"/> with <paramref name="suffix"/>, then <c>baseName 2</c>, <c>baseName 3</c>…; the text returned is without the suffix.</summary>
    public string UniqueName(string folder, string baseName, string suffix) => UniqueName(baseName, suffix, file => ProblemWith(folder, file));

    private static string UniqueName(string baseName, string suffix, Func<string, string?> problemWith)
    {
        for (int i = 1; i < 10_000; i++)
        {
            string name = i == 1 ? baseName : $"{baseName} {i}";
            if (problemWith(name + suffix) is null)
            {
                return name;
            }
        }

        return baseName;
    }
}
