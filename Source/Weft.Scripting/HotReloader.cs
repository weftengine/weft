using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Core.Diagnostics;
using Weft.Core.Logging;

namespace Weft.Scripting;

/// <summary>What one <see cref="HotReloader.Poll"/> did.</summary>
/// <param name="Modules">Modules that were reloaded.</param>
/// <param name="DefsReloaded">The definitions were read again.</param>
/// <param name="Assets">Assets (sources) that changed and were imported again when the project is imported.</param>
/// <param name="Shaders">Shader sources that changed.</param>
/// <param name="NeedsRestart">Changes that only take effect when the game starts again: a package's manifest, a script that runs once.</param>
/// <param name="Failures">What could not be reloaded and why; the old version stays.</param>
/// <param name="Documents">Authored documents (<see cref="AuthoredAssets.Extensions"/>: scenes, prefabs) that changed under <c>res://</c> or <c>mod://</c>, for the host to read again.</param>
/// <param name="Pages">UI pages and their files (<c>.html</c>, <c>.css</c>, <c>.js</c>) that changed under <c>res://</c> or <c>mod://</c>, for the UI system to reload affected pages.</param>
public sealed record ReloadReport(
    IReadOnlyList<string> Modules,
    bool DefsReloaded,
    IReadOnlyList<string> Assets,
    IReadOnlyList<string> Shaders,
    IReadOnlyList<string> NeedsRestart,
    IReadOnlyList<(string Path, string Message)> Failures,
    IReadOnlyList<string>? Documents = null,
    IReadOnlyList<string>? Pages = null)
{
    /// <summary>How many files changed, with the ones nothing is done about (a text file, a file of a script nobody has loaded): what lists files looks at them again.</summary>
    public int Changes { get; init; }

    public bool Any => Modules.Count > 0 || DefsReloaded || Assets.Count > 0 || Shaders.Count > 0 || NeedsRestart.Count > 0 || Failures.Count > 0 || Documents is { Count: > 0 } || Pages is { Count: > 0 };
}

/// <summary>
/// Reloads what changed on disk while the game runs (a development run, the editor). <see cref="Poll"/>, called from the thread that owns the VM, takes the changes a
/// <see cref="VfsWatcher"/> has noticed and sorts them: a <c>.luau</c> file that a script has required is a module reload (<see cref="LuauVm.ReloadModule"/>: updated in place, the old one
/// stays if the new one fails); a definition or schema in a package's content or schema folders makes the definitions be read again (<see cref="LuauVm.Defs"/> is replaced and
/// <c>defs.on_change</c> listeners are called); an image or model is imported again (when the project has been imported: <c>imported/index.xml</c>) and <see cref="AssetsChanged"/> says
/// which; a <c>.slang</c> file raises <see cref="ShadersChanged"/>, for the renderer to rebuild what uses it (<c>ScriptSession.WatchShaders</c> connects a renderer's shader library to it); an authored document an importer takes (a visual shader) is imported again, then reported by <see cref="DocumentsChanged"/>. A change that cannot be applied to a
/// running game (a package's <c>mod.wmod</c>, a script that only runs once) is listed in <see cref="ReloadReport.NeedsRestart"/>.
/// </summary>
public sealed class HotReloader : IDisposable
{
    private static readonly string[] s_assetExtensions = [.. AssetFormats.ExtensionsOfType("model"), AssetFormats.GltfBuffer.Extension, AssetFormats.ObjMaterial.Extension, .. AssetFormats.ExtensionsOfType("texture"), .. AssetFormats.ExtensionsOfType("environment"), .. AssetFormats.ExtensionsOfType("sound")];

    private readonly VirtualFileSystem _files;
    private readonly LuauVm _vm;
    private readonly PackageSet? _packages;
    private readonly VfsWatcher _watcher;
    private readonly IReadOnlyList<IAssetImporter>? _importers;

    /// <param name="importers">What to import again when an asset changes (default: <see cref="AssetImporter.Defaults"/>). The host adds importers of libraries Scripting does not reference, such as shaders.</param>
    /// <summary>Raised for every <c>.luau</c> file that changed, whether the game's VM loaded it or not: what reads scripts in a VM of its own (an editor that reads behaviours' properties) reloads its copy.</summary>
    public event Action<string>? ScriptChanged;

    public HotReloader(VirtualFileSystem files, LuauVm vm, PackageSet? packages = null, TimeSpan? debounce = null, IReadOnlyList<IAssetImporter>? importers = null)
    {
        _importers = importers;
        _files = files;
        _vm = vm;
        _packages = packages;
        _watcher = new VfsWatcher(files, debounce);
    }

    /// <summary>
    /// Raised with the paths of assets that changed (and were imported again, if the project is imported), for the host to load them again. A file in a package is reported under both of its names
    /// (<c>res://packages/core/car.glb</c> and <c>mod://core/car.glb</c>), and import settings that changed (<c>car.glb.wimp</c>) as the asset they belong to.
    /// </summary>
    public event Action<IReadOnlyList<string>>? AssetsChanged;

    /// <summary>Raised with the paths of shader sources that changed.</summary>
    public event Action<IReadOnlyList<string>>? ShadersChanged;

    /// <summary>
    /// Raised with the paths of authored documents that changed (<see cref="AuthoredAssets.IsAuthored"/>: scene and prefab files under <c>res://</c> or <c>mod://</c>; a file in a package is reported under
    /// both of its names), for the host to read again: a prefab file makes the instances of it follow it (<c>World.Prefabs.Reload</c>). Called on the thread that calls <see cref="Poll"/>.
    /// </summary>
    public event Action<IReadOnlyList<string>>? DocumentsChanged;

    /// <summary>Raised with the paths of UI page files (<c>.html</c>, <c>.css</c>, <c>.js</c>) that changed under <c>res://</c> or <c>mod://</c>, for the UI system to reload affected pages. Called on the thread that calls <see cref="Poll"/>.</summary>
    public event Action<IReadOnlyList<string>>? PagesChanged;

    /// <summary>
    /// Lets the host import what changed somewhere else than in <see cref="Poll"/> (the editor does it on a worker thread, so that a model or a texture does not stop its window). It is called, on the thread that calls
    /// <see cref="Poll"/>, with the paths that changed and what <see cref="Poll"/> would do once they are imported (raise <see cref="AssetsChanged"/>, <see cref="ShadersChanged"/> or <see cref="DocumentsChanged"/>), and
    /// returns true when it took them over: <see cref="Poll"/> then neither imports nor raises the event, and the host runs the action itself, when the import has ended. False (the default, no hook) imports in
    /// <see cref="Poll"/>, as before.
    /// </summary>
    public Func<IReadOnlyList<string>, Action, bool>? DeferImport { get; set; }

    /// <summary>
    /// Says that the host imported these assets (<c>res://</c>) by itself, for a change that <see cref="Poll"/> does not see or finds done: they are loaded again as if they had changed (<see cref="AssetsChanged"/>,
    /// <see cref="ShadersChanged"/>, <see cref="DocumentsChanged"/>).
    /// </summary>
    public void NotifyImported(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        List<string> assets = [.. paths.Where(static p => s_assetExtensions.Contains(Path.GetExtension(p).ToLowerInvariant())).SelectMany(a => (IEnumerable<string>)[a, .. _files.ViewsOf(a)])];
        List<string> shaders = [.. paths.Where(static p => AssetFormats.Slang.Matches(p))];
        List<string> documents = [.. paths.Where(AuthoredAssets.IsAuthored)];
        if (assets.Count > 0)
        {
            AssetsChanged?.Invoke(assets);
        }

        if (shaders.Count > 0)
        {
            ShadersChanged?.Invoke(shaders);
        }

        if (documents.Count > 0)
        {
            DocumentsChanged?.Invoke(documents);
        }
    }

    private static readonly ProfilerSite s_reloadZone = Profiler.Site("Hot reload");

    /// <summary>Reloads what changed since the last call (and has been quiet for the debounce time).</summary>
    public ReloadReport Poll()
    {
        List<string> changes = [.. _watcher.TakeChanges().Where(p => !VfsPath.IsUnder(p, "res://" + AssetImporter.CacheFolder))];
        using ProfilerZone zone = changes.Count > 0 ? Profiler.Zone(s_reloadZone) : default; // a frame that has nothing to reload does not make a zone
        var modules = new List<string>();
        var assets = new List<string>();
        var shaders = new List<string>();
        var documents = new List<string>();
        var pages = new List<string>();
        var restart = new List<string>();
        var failures = new List<(string, string)>();
        bool defs = false;
        IReadOnlyDictionary<string, ImportEntry>? index = null; // read once, and only when a sidecar changed

        foreach (string path in changes)
        {
            string name = VfsPath.FileName(path);
            string extension = Path.GetExtension(name).ToLowerInvariant();
            if (extension == AssetFormats.Luau.Extension)
            {
                ScriptChanged?.Invoke(path);
                if (_vm.IsModuleLoaded(path))
                {
                    ModuleReload result = _vm.ReloadModule(path);
                    if (result.Success)
                    {
                        modules.Add(path);
                        Log.Info("HotReload", $"{path}: reloaded ({result.Message})");
                    }
                    else
                    {
                        failures.Add((path, result.Message));
                        Log.Error("HotReload", $"{path}: not reloaded, the old version stays: {result.Message}");
                    }
                }
                else
                {
                    _vm.Behaviours.NotifyFileChanged();
                    if (_packages?.Scripts.Any(s => s.Path == path) == true)
                    {
                        restart.Add(path);
                    }
                }
            }
            else if (name == PackageManifest.FileName)
            {
                restart.Add(path);
            }
            else if (name.EndsWith(ImportSidecar.Suffix, StringComparison.OrdinalIgnoreCase))
            {
                // The importer writes sidecars too (the UID, version, source hash, sub-assets, after every import): that is not a change of the settings. A sidecar whose asset is still
                // up to date by its import key (which leaves out what the importer maintains) changed in nothing the import depends on; one that was edited by hand is stale.
                string asset = path[..^ImportSidecar.Suffix.Length];
                if (path.StartsWith("res://", StringComparison.Ordinal) && !IsUpToDate(asset, ref index))
                {
                    assets.Add(asset); // what has to be loaded again is the asset, not its settings
                }
            }
            else if (s_assetExtensions.Contains(extension))
            {
                if (path.StartsWith("res://", StringComparison.Ordinal))
                {
                    assets.Add(path);
                }
            }
            else if (extension == AssetFormats.Slang.Extension)
            {
                shaders.Add(path);
            }
            else if (AuthoredAssets.IsAuthored(path) && (path.StartsWith("res://", StringComparison.Ordinal) || path.StartsWith("mod://", StringComparison.Ordinal)))
            {
                documents.Add(path);
            }
            else if ((extension == AssetFormats.Html.Extension || extension == AssetFormats.Css.Extension || extension == AssetFormats.Js.Extension) && (path.StartsWith("res://", StringComparison.Ordinal) || path.StartsWith("mod://", StringComparison.Ordinal)))
            {
                pages.Add(path);
            }
            else if ((extension == AssetFormats.XmlData.Extension || extension == ".xsd") && _packages is not null && IsDefinitionFile(path))
            {
                defs = true;
            }
        }

        if (defs)
        {
            try
            {
                _vm.Defs = _packages!.LoadDefs();
                _vm.NotifyDefsChanged();
                Log.Info("HotReload", $"definitions reloaded ({_vm.Defs.All.Count} definitions, {_vm.Defs.Problems.Count} problems)");
            }
            catch (Exception e) when (e is ContentException or IOException)
            {
                failures.Add(("definitions", e.Message));
                Log.Error("HotReload", $"definitions not reloaded, the old ones stay: {e.Message}");
                defs = false;
            }
        }

        if (assets.Count > 0)
        {
            // A file of a package has two addresses and what loaded it may have used either: the import is of the res:// one, and what is told to load it again is told both.
            List<string> imported = [.. assets.Distinct()];
            assets = [.. imported.SelectMany(a => (IEnumerable<string>)[a, .. _files.ViewsOf(a)])];
            if (DeferImport?.Invoke(imported, () => AssetsChanged?.Invoke(assets)) != true)
            {
                ImportChanged(imported, failures);
                AssetsChanged?.Invoke(assets);
            }
        }

        if (shaders.Count > 0)
        {
            bool imports = shaders.Any(p => p.StartsWith("res://", StringComparison.Ordinal));
            if (!imports || DeferImport?.Invoke([.. shaders.Where(p => p.StartsWith("res://", StringComparison.Ordinal))], () => ShadersChanged?.Invoke(shaders)) != true)
            {
                if (imports)
                {
                    ImportChanged([], failures);
                }

                ShadersChanged?.Invoke(shaders);
            }
        }

        if (documents.Count > 0)
        {
            // A document an importer takes (a visual shader: its compiled artifact is what an export packs) is imported again first, so that it is not left out of date by every save, and what is told to follow it reads the new artifact.
            List<string> imported = [.. documents.Where(IsImported)];
            if (imported.Count == 0 || DeferImport?.Invoke(imported, () => DocumentsChanged?.Invoke(documents)) != true)
            {
                if (imported.Count > 0)
                {
                    ImportChanged([], failures);
                }

                DocumentsChanged?.Invoke(documents);
            }
        }

        if (pages.Count > 0)
        {
            PagesChanged?.Invoke(pages);
        }

        foreach (string path in restart)
        {
            Log.Warn("HotReload", $"{path} changed: restart the game to use it.");
        }

        return new ReloadReport(modules, defs, assets, shaders, restart, failures, documents, pages) { Changes = changes.Count };
    }

    /// <summary>Whether the document is one of the project's files an importer takes (<see cref="AssetImporter.Defaults"/> or the importers the host gave).</summary>
    private bool IsImported(string path) =>
        path.StartsWith("res://", StringComparison.Ordinal) && (_importers ?? AssetImporter.Defaults).Any(i => i.Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The asset at <paramref name="assetPath"/> (<c>res://models/car.glb</c>) has been imported, and nothing it is imported from has changed since: its sidecar was written by the importer, not by a person.</summary>
    private bool IsUpToDate(string assetPath, ref IReadOnlyDictionary<string, ImportEntry>? index)
    {
        try
        {
            index ??= AssetImporter.LoadIndexBySource(_files);
            return new AssetImporter(_files, _importers).StatusOf(assetPath["res://".Length..], index) == AssetStatus.UpToDate;
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            return false; // a sidecar that cannot be read is for the import to say so
        }
    }

    private bool IsDefinitionFile(string path) =>
        _packages!.ContentFolders.Any(f => VfsPath.IsUnder(path, f.Path)) || _packages.SchemaFolders.Any(f => VfsPath.IsUnder(path, f));

    /// <summary>Imports again what changed, when the project has been imported at all (otherwise the host loads the sources).</summary>
    private void ImportChanged(List<string> assets, List<(string, string)> failures)
    {
        if (!_files.FileExists("res://" + AssetImporter.CacheFolder + "/index.xml"))
        {
            return;
        }

        try
        {
            ImportReport report = new AssetImporter(_files, _importers).Run();
            foreach ((string source, string message) in report.Failed)
            {
                failures.Add(("res://" + source, message));
                Log.Error("HotReload", $"{source}: not imported, the old artifact stays: {message}");
            }

            if (report.Imported.Count > 0)
            {
                Log.Info("HotReload", $"imported {string.Join(", ", report.Imported)}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            failures.Add(("assets", $"cannot import: {e.Message}"));
        }
    }

    public void Dispose() => _watcher.Dispose();
}
