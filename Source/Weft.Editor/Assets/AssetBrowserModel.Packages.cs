using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Packages;
using Weft.Core.Logging;

namespace Weft.Editor.Assets;

/// <summary>
/// The question "which package?" that <b>New</b> &gt; <b>Script</b> asks when the folder shown is not in a package: a behaviour is a module of a package (its component is named after the package and the file), and
/// scripts load only from packages. The panel lists <see cref="Packages"/> and a <b>New package...</b> button; <see cref="Choose"/> makes the script in the package chosen.
/// </summary>
public sealed class PackageChoice
{
    private readonly AssetBrowserModel _model;

    internal PackageChoice(AssetBrowserModel model, AssetTemplate template, IReadOnlyList<string> packages)
    {
        _model = model;
        Template = template;
        Packages = packages;
    }

    /// <summary>The template that waits for a package (the script).</summary>
    public AssetTemplate Template { get; }

    /// <summary>The ids of the packages a file can be made in: the game's own, whose folders are writable. Empty when the game has none yet.</summary>
    public IReadOnlyList<string> Packages { get; }

    /// <summary>What the dialog says above the list.</summary>
    public string Question => Packages.Count == 0
        ? $"A {Template.Label.ToLowerInvariant()} must be in a package, and this game has none yet."
        : $"A {Template.Label.ToLowerInvariant()} must be in a package: scripts load only from packages. Which one?";

    /// <summary>Makes the file in the package <paramref name="id"/> (its folder is shown, the file is selected and open for renaming). Returns its path; null, with the browser's notice, when it could not be made.</summary>
    public string? Choose(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _model.CompleteChoice(this, id);
    }

    /// <summary>Drops the question and asks for the name of a new package instead; the file is made in it once it exists.</summary>
    public bool NewPackage() => _model.BeginNewPackage(Template);
}

/// <summary>
/// The question "what is the package called?" of <b>New package</b>: the text typed so far, the id it makes and what is wrong with it (<see cref="Problem"/>, looked at again at every change). Its id is the name of its
/// folder under <c>packages</c> and of its <c>mod://</c> address.
/// </summary>
public sealed class PackagePrompt
{
    /// <summary>The version a new package starts at.</summary>
    public const string StartVersion = "0.1.0";

    private readonly AssetBrowserModel _model;

    internal PackagePrompt(AssetBrowserModel model, string text, AssetTemplate? then)
    {
        _model = model;
        Text = text;
        Then = then;
    }

    /// <summary>What was typed. Changing it looks at <see cref="Problem"/> again.</summary>
    public string Text { get; set; }

    /// <summary>The id the text makes: what was typed without the spaces around it.</summary>
    public string Id => Text.Trim();

    /// <summary>The template that is made in the package as soon as it exists (a script asked for in a folder that is not a package), or null.</summary>
    public AssetTemplate? Then { get; }

    /// <summary>What is wrong with the id (it is empty, a character it cannot have, a name the engine uses, a package of that name is there), or null when the package can be made.</summary>
    public string? Problem => _model.PackageIdProblem(Id);

    /// <summary>The text of the <c>mod.wmod</c> a new package starts with: its id, a name to show made from it, and its version. Nothing else is needed: scripts and content are found in the folder, and the manifest is checked by the same reader the game uses.</summary>
    public static string ManifestText(string id)
    {
        var name = new StringBuilder();
        foreach (string word in id.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name.Length > 0)
            {
                name.Append(' ');
            }

            name.Append(char.ToUpperInvariant(word[0])).Append(word, 1, word.Length - 1);
        }

        return $"<Mod id=\"{id}\" name=\"{(name.Length > 0 ? name.ToString() : id)}\" version=\"{StartVersion}\"/>\n";
    }
}

public sealed partial class AssetBrowserModel
{
    /// <summary>The folder the game's own packages are made in.</summary>
    public const string PackagesFolder = "res://packages";

    /// <summary>The question "which package?" that waits for an answer, or null.</summary>
    public PackageChoice? PackageQuestion { get; private set; }

    /// <summary>The question "what is the package called?" that waits for an answer, or null.</summary>
    public PackagePrompt? NewPackagePrompt { get; private set; }

    /// <summary>The id of the package that holds <paramref name="path"/> (a <c>mod://id/...</c> address, or the same file under <c>res://packages/id</c>), or null when it is not in a package.</summary>
    public string? PackageOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.StartsWith("mod://", StringComparison.Ordinal))
        {
            string rest = path["mod://".Length..];
            int slash = rest.IndexOf('/', StringComparison.Ordinal);
            string id = slash < 0 ? rest : rest[..slash];
            return id.Length > 0 ? id : null;
        }

        if (Files is not { } files)
        {
            return null;
        }

        for (int i = files.Mounts.Count - 1; i >= 0; i--)
        {
            Mount mount = files.Mounts[i];
            if (mount.Prefix.StartsWith("mod://", StringComparison.Ordinal) && mount.Source is VfsSubtreeSource { Root: var root } && root.StartsWith("res://", StringComparison.Ordinal) && VfsPath.IsUnder(path, root))
            {
                return mount.Prefix["mod://".Length..].TrimEnd('/');
            }
        }

        return null;
    }

    /// <summary>The ids of the packages the browser can make files in, in load order.</summary>
    public IReadOnlyList<string> WritablePackages() =>
        [.. Roots.Where(r => r.StartsWith("mod://", StringComparison.Ordinal)).Select(r => r["mod://".Length..]).Where(id => CanWriteAt($"mod://{id}/x"))];

    // A template that has to be in a package (a behaviour is a module of one) and is asked for where there is none: the question is asked instead.
    private bool AskPackage(AssetTemplate template)
    {
        if (!CanCreateHere(out string reason))
        {
            Notice = reason;
            return false;
        }

        PackageQuestion = new PackageChoice(this, template, WritablePackages());
        return true;
    }

    /// <summary>Whether <paramref name="template"/> has to be made inside a package, and the folder shown is not in one: <see cref="BeginNew"/> and <see cref="Create"/> then ask <see cref="PackageQuestion"/> instead of making it.</summary>
    public bool NeedsPackage(AssetTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template.InPackage && PackageOf(Folder) is null;
    }

    /// <summary>Drops the question "which package?".</summary>
    public void CancelPackageQuestion() => PackageQuestion = null;

    internal string? CompleteChoice(PackageChoice choice, string id)
    {
        if (!ReferenceEquals(PackageQuestion, choice))
        {
            return null;
        }

        PackageQuestion = null;
        if (!WritablePackages().Contains(id, StringComparer.Ordinal))
        {
            Notice = $"{id} is not a package of this game that can be written.";
            return null;
        }

        return Navigate($"mod://{id}") ? Create(choice.Template) : null;
    }

    /// <summary>
    /// Asks for the name of a new package. When <paramref name="then"/> is given (a script that had no package to be in), it is made in the new package once that exists. False, with <see cref="Notice"/>, when no package can be made
    /// (the game runs, an import runs, or its <c>packages</c> folder is read-only).
    /// </summary>
    public bool BeginNewPackage(AssetTemplate? then = null)
    {
        PackageQuestion = null;
        if (!CanMakePackage(out string reason))
        {
            Notice = reason;
            return false;
        }

        NewPackagePrompt = new PackagePrompt(this, UniquePackageId("my_package"), then);
        return true;
    }

    /// <summary>Drops the question "what is the package called?".</summary>
    public void CancelNewPackage() => NewPackagePrompt = null;

    private bool CanMakePackage(out string reason)
    {
        reason = "";
        if (_project.IsPlaying)
        {
            reason = "Stop the game first: its packages are loaded while it runs.";
            return false;
        }

        if (_project.ImportBusy)
        {
            reason = "Files are being imported. Try again when the import has ended.";
            return false;
        }

        if (Files is null || !Files.CanWrite(PackagesFolder + "/x"))
        {
            reason = $"{PackagesFolder}: the game's own files are read-only, so it cannot get a package.";
            return false;
        }

        return true;
    }

    private string UniquePackageId(string start)
    {
        string id = start;
        for (int n = 2; PackageIdProblem(id) is not null && n < 1000; n++)
        {
            id = $"{start}_{n}";
        }

        return id;
    }

    /// <summary>What is wrong with <paramref name="id"/> as the id of a new package, or null when it is fine: the manifest reader's own verdict on it (the characters, the names the engine keeps), and whether a package or a folder of that name is there.</summary>
    public string? PackageIdProblem(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.Length == 0)
        {
            return "Type an id.";
        }

        if (id.Length > 64 || !id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
        {
            return "An id is lowercase letters, digits and underscores, up to 64 (it is the name of the folder).";
        }

        if (!PackageManifest.TryParse(PackagePrompt.ManifestText(id), PackageManifest.FileName, out _, out IReadOnlyList<string> problems))
        {
            return problems.Count > 0 ? StripOrigin(problems[0]) : "The engine does not take this id.";
        }

        if (Roots.Contains($"mod://{id}", StringComparer.Ordinal) || Files is { } files && (files.Exists($"{PackagesFolder}/{id}") || files.Exists($"res://dev_mods/{id}")))
        {
            return $"A package called {id} is already there.";
        }

        return null;
    }

    // "mod.wmod:1: 'engine' is a name ..." -> "'engine' is a name ..."
    private static string StripOrigin(string problem)
    {
        string head = PackageManifest.FileName + ":";
        if (problem.StartsWith(head, StringComparison.Ordinal))
        {
            int colon = problem.IndexOf(": ", head.Length, StringComparison.Ordinal);
            return colon > 0 ? problem[(colon + 2)..] : problem;
        }

        return problem;
    }

    /// <summary>
    /// Makes the package the question asked for: its folder under <c>packages</c> and the minimal <c>mod.wmod</c>, then reads the game's packages again (<see cref="EditorProject.TryReloadPackages"/>) so that it is loaded and shown
    /// in the Assets panel at once, and shows its folder. When the question came from a script, the script is made in it. Returns the package's id; null, with <see cref="Notice"/>, when it could not be made (nothing is left behind).
    /// </summary>
    public string? AcceptNewPackage()
    {
        if (NewPackagePrompt is not { } prompt)
        {
            return null;
        }

        if (prompt.Problem is { } problem)
        {
            Notice = problem;
            return null;
        }

        NewPackagePrompt = null;
        if (!CanMakePackage(out string reason) || Files is not { } files)
        {
            Notice = reason;
            return null;
        }

        string id = prompt.Id;
        string folder = $"{PackagesFolder}/{id}";
        string manifest = $"{folder}/{PackageManifest.FileName}";
        try
        {
            files.CreateDirectory(folder);
            files.WriteAllText(manifest, PackagePrompt.ManifestText(id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ContentException or ArgumentException)
        {
            Log.Error("Editor", $"Could not make the package {id}: {e.Message}");
            RemoveLeftoverPackage(files, folder, manifest);
            Notice = $"The package {id} could not be made: {e.Message}";
            return null;
        }

        Log.Info("Editor", $"Made the package {id} ({folder})");
        if (!_project.TryReloadPackages(out string? error))
        {
            Notice = $"The package {id} was made, but the packages could not be read again: {error}";
            return id;
        }

        Invalidate();
        Notice = "";
        _ = Navigate($"mod://{id}");
        if (prompt.Then is { } template)
        {
            _ = Create(template);
        }

        return id;
    }

    private static void RemoveLeftoverPackage(VirtualFileSystem files, string folder, string manifest)
    {
        try
        {
            if (files.FileExists(manifest))
            {
                files.Delete(manifest);
            }

            if (files.DirectoryExists(folder))
            {
                files.Delete(folder);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Editor", $"{folder}: what a failed attempt left could not be removed: {e.Message}");
        }
    }
}
