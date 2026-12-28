using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Platform;
using Weft.Export;
using Weft.Host;
using Weft.Core.Logging;
using static Weft.Editor.Exporting.ExportCheckLevel;

namespace Weft.Editor.Exporting;

/// <summary>
/// Everything the <b>Project &gt; Export...</b> dialog decides, with no ImGui: the target, the output folder, cooked or not, the runtime folder, the key, the list of checks shown before an export, and the export itself, which
/// runs on a worker (<see cref="ExportJob"/>). <see cref="Panels.ExportWindow"/> only draws it, and the tests drive it with a fake project (<see cref="IExportHost"/>), a fake exporter (<see cref="ExportRun"/>) and fake dialogs.
/// <para>
/// <b>What it refuses.</b> An export is refused (<see cref="WhyNot"/>) while the game plays or an import runs, with an invalid or missing <c>game.wgam</c>, an entry scene that is not there, an icon that cannot be decoded, an
/// engine range the running engine is outside of, an output folder that is the game's, inside it, holding it, inside the engine's own folders, a file, or not empty and not an earlier export, a runtime folder that is not a
/// published NativeAOT runtime of the target (the message says to build one with <c>./build.sh aot</c>; the CoreCLR development build is never used), and a pack key variable that is not a key. An earlier export in the folder is
/// replaced only after <see cref="ConfirmOverwrite"/>.
/// </para>
/// <para>
/// <b>What it warns about</b> and still allows: unsaved changes of the scene (the export reads files; <see cref="ExportCheckAction.SaveScene"/> saves), unapplied changes of the manifest form, assets that are not imported
/// (a cooked export imports in a copy, which takes longer), an icon that is small, encryption turned off. A game without a key is ordinary, and only said.
/// </para>
/// <para>
/// <b>The key.</b> It is in <see cref="Key"/> and handed to the exporter in <see cref="BuildOptions"/>; no text this class makes contains it (the checks, the summary and the log pass through <see cref="ExportKey.Redact"/>), and
/// the choices it remembers (<see cref="EditorPreferences.SetExport"/>) have no key.
/// </para>
/// </summary>
public sealed class ExportDialogModel : IDisposable
{
    private readonly IExportHost _host;
    private readonly ExportKey _key;
    private readonly EditorPreferences _preferences;
    private readonly ExportRun _run;
    private readonly IReadOnlyList<string> _protected;
    private ExportTarget _target;
    private string _output = "";
    private bool _suggested;
    private string _runtime = "";
    private bool _cooked = true;
    private bool _console;
    private bool _encryptWanted = true;
    private bool _confirm;
    private List<ExportCheck> _static = [];
    private OutputState _outputState;
    private string? _runtimeFolder;
    private GameManifest? _manifest;
    private ExportPreflight.IconLook? _icon;
    private Task<ImportScanResult>? _scan;
    private bool _scanAll;
    private CancellationTokenSource _scanCancel = new();
    private ExportJob? _job;
    private string _jobName = "";
    private string _jobTarget = "";
    private string? _problem;
    private bool _disposed;

    /// <summary>Makes the dialog's model for a project and loads what was chosen last time.</summary>
    /// <param name="host">The project.</param>
    /// <param name="key">The pack key of this run of the editor (shared by the projects).</param>
    /// <param name="preferences">Where the choices are remembered (never the key).</param>
    /// <param name="run">The exporter: null for <see cref="GameExporter.Export"/>.</param>
    /// <param name="protectedFolders">The folders nothing is exported into: null for the engine's (<see cref="ExportPreflight.EngineFolders"/>).</param>
    public ExportDialogModel(IExportHost host, ExportKey key, EditorPreferences preferences, ExportRun? run = null, IReadOnlyList<string>? protectedFolders = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _run = run ?? ((options, log, cancellation) => GameExporter.Export(options with { Cancellation = cancellation }, log));
        _protected = protectedFolders ?? ExportPreflight.EngineFolders();
        ExportChoices saved = preferences.GetExport(host.GameFolder);
        _target = ExportTarget.TryParse(saved.Target, out ExportTarget parsed, out _) ? parsed
            : ExportTarget.Supported.Contains(ExportTarget.Host) ? ExportTarget.Host : ExportTarget.Supported[0];
        _suggested = string.IsNullOrWhiteSpace(saved.Folder);
        _output = _suggested ? Suggestion() : saved.Folder;
        _runtime = saved.Runtime;
        _cooked = saved.Cooked;
        _console = saved.Console;
        Refresh();
    }

    /// <summary>The platforms an export can be made for.</summary>
    public static IReadOnlyList<ExportTarget> Targets => ExportTarget.Supported;

    /// <summary>The platform to export for.</summary>
    public ExportTarget Target
    {
        get => _target;
        set
        {
            if (_target != value)
            {
                _target = value;
                if (_suggested)
                {
                    _output = Suggestion();
                    _confirm = false;
                }

                Changed();
            }
        }
    }

    /// <summary>
    /// The folder to export into, as typed or chosen, which is remembered for the project. Until one is given it is a suggestion: a folder beside the game's, named after it and the platform (<c>My Game-linux-x64</c>), which
    /// follows <see cref="Target"/>.
    /// </summary>
    public string OutputFolder
    {
        get => _output;
        set
        {
            if (_output != value)
            {
                _output = value ?? "";
                _suggested = false;
                _confirm = false;
                Changed();
            }
        }
    }

    /// <summary>Pack the imported form of the assets and cooked documents (the game is imported in a copy first). On by default; an export without it packs the files as they are.</summary>
    public bool Cooked
    {
        get => _cooked;
        set
        {
            if (_cooked != value)
            {
                _cooked = value;
                Changed();
                StartScan();
            }
        }
    }

    /// <summary>Windows targets only: keep the console, so that the game opens one (to read its log).</summary>
    public bool Console
    {
        get => _console;
        set
        {
            if (_console != value)
            {
                _console = value;
                Changed();
            }
        }
    }

    /// <summary>The folder of the runtime the person chose; empty to look for a published one (<see cref="RuntimeFolder.Find"/>).</summary>
    public string RuntimeOverride
    {
        get => _runtime;
        set
        {
            if (_runtime != value)
            {
                _runtime = value ?? "";
                Changed();
            }
        }
    }

    /// <summary>The key of this run of the editor, and what it says about it.</summary>
    public ExportKey Key => _key;

    /// <summary>Encrypt the packs: wanted by default, and possible only when a key is available (<see cref="ExportKey.Available"/>).</summary>
    public bool Encrypt
    {
        get => _encryptWanted && _key.Available;
        set => _encryptWanted = value;
    }

    /// <summary>The person confirmed that the earlier export in the output folder may be replaced; it goes back to false when the folder changes.</summary>
    public bool ConfirmOverwrite
    {
        get => _confirm;
        set => _confirm = value;
    }

    /// <summary>The output folder holds an earlier export that an export would empty first: it needs <see cref="ConfirmOverwrite"/>.</summary>
    public bool NeedsConfirmation => _outputState == OutputState.EarlierExport;

    /// <summary>The project's folder: what the window writes as <c>&lt;project&gt;</c> (see <see cref="Editing.DisplayPath"/>).</summary>
    public string GameFolder => _host.GameFolder;

    /// <summary>The runtime folder the export would use (found or chosen and checked), or null when there is none.</summary>
    public string? ResolvedRuntime => _runtimeFolder;

    /// <summary>What the last attempt of a button or a dialog could not do (a scene that could not be saved, a folder dialog that is not there); null when nothing.</summary>
    public string? Problem => _problem;

    /// <summary>The export is on its worker.</summary>
    public bool IsRunning => _job is { IsRunning: true };

    /// <summary>The job of the export that is running or has ended and has not been dismissed.</summary>
    public ExportJob? Job => _job;

    /// <summary>How the export ended; null while it runs and before one was started.</summary>
    public ExportJobReport? Report => _job?.Report;

    /// <summary>The check of which assets are imported is running (it holds the importer gate meanwhile).</summary>
    public bool IsScanning => _scan is { IsCompleted: false };

    /// <summary>What the check of the assets found; null while it runs, before it ran, or when it does not apply.</summary>
    public ImportScanResult? Scan => _scan is { IsCompletedSuccessfully: true } done ? done.Result : null;

    /// <summary>The list of checks shown before an export, errors and warnings and notes, in the order of what to read first. Empty while an export runs.</summary>
    public IReadOnlyList<ExportCheck> Checks
    {
        get
        {
            var list = new List<ExportCheck>();
            if (IsRunning)
            {
                return list;
            }

            if (_host.IsPlaying)
            {
                list.Add(new ExportCheck(Error, "The game is playing: stop it before exporting."));
            }
            else if (_host.ImportBusy && !IsScanning)
            {
                list.Add(new ExportCheck(Error, "Files are being imported: export when the import has ended."));
            }

            list.AddRange(_static);
            if (_key.Problem is { } problem)
            {
                list.Add(new ExportCheck(Error, $"{problem}. Fix it and start the editor again, or enter a key below."));
            }
            else if (!_key.Available)
            {
                list.Add(new ExportCheck(Info, "The packs will not be encrypted: there is no key (see Encryption)."));
            }
            else if (!Encrypt)
            {
                list.Add(new ExportCheck(Warning, "Encryption is turned off: the packs will not be encrypted."));
            }

            if (_host.SceneDirty)
            {
                list.Add(new ExportCheck(
                    Warning,
                    _host.ScenePath is null
                        ? "The scene has changes that are not saved, and it has no file yet (File > Save as): an export reads the files on disk, so they are not in it."
                        : $"The scene has changes that are not saved: an export reads the files on disk, so they are not in it.",
                    _host.ScenePath is null ? ExportCheckAction.None : ExportCheckAction.SaveScene));
            }

            if (_host.ManifestHasUnappliedEdits)
            {
                list.Add(new ExportCheck(Warning, $"The settings of the project have changes to {GameManifest.FileName} that are not applied: an export reads the file."));
            }

            if (_cooked && Scan is { } scan)
            {
                if (scan.Skipped is { } skipped)
                {
                    list.Add(new ExportCheck(Info, $"Which assets are imported was not checked: {skipped}."));
                }
                else if (scan.HasWork)
                {
                    string examples = string.Join(", ", scan.Examples);
                    list.Add(new ExportCheck(
                        Warning,
                        $"{scan.NotImported + scan.Stale} of {scan.Checked} assets are not imported or are out of date ({examples}{(scan.NotImported + scan.Stale > scan.Examples.Count ? ", ..." : "")}). "
                            + "The export imports them in a copy of the game, which takes longer; the asset browser's Re-import brings the project itself up to date."));
                }
            }

            if (!_cooked && Scan is { Skipped: { } notLooked })
            {
                list.Add(new ExportCheck(Info, $"The materials' shaders were not looked at early: {notLooked}. The export checks them itself."));
            }

            if (Scan is { } looked)
            {
                foreach (string shaderProblem in MaterialShaderExportCheck.Problems(looked.ShaderUses, _cooked))
                {
                    list.Add(new ExportCheck(Error, shaderProblem));
                }
            }

            if (_problem is not null)
            {
                list.Add(new ExportCheck(Warning, _problem));
            }

            for (int i = 0; i < list.Count; i++)
            {
                list[i] = list[i] with { Text = _key.Redact(list[i].Text) };
            }

            return list;
        }
    }

    /// <summary>Some check is an error: the export is refused.</summary>
    public bool HasErrors => Checks.Any(c => c.Level == Error);

    /// <summary>Why an export cannot start now (the first error, or the confirmation that is missing); null when it can.</summary>
    public string? WhyNot
    {
        get
        {
            if (_disposed)
            {
                return "The dialog is closed.";
            }

            if (IsRunning)
            {
                return "An export is running.";
            }

            if (Checks.FirstOrDefault(c => c.Level == Error) is { } error)
            {
                return error.Text;
            }

            return NeedsConfirmation && !_confirm ? "Confirm that the earlier export in the folder may be replaced." : null;
        }
    }

    /// <summary>An export can start now.</summary>
    public bool CanStart => WhyNot is null;

    /// <summary>The options an export would be made with now: what the dialog says, and the key when the packs are encrypted.</summary>
    /// <exception cref="InvalidOperationException">There is no usable runtime folder or output folder: see <see cref="WhyNot"/>.</exception>
    public ExportOptions BuildOptions()
    {
        if (_runtimeFolder is null || _outputState == OutputState.Unusable)
        {
            throw new InvalidOperationException(WhyNot ?? "The export has no usable folders.");
        }

        return new ExportOptions
        {
            GameFolder = _host.GameFolder,
            OutputFolder = Path.GetFullPath(_output.Trim()),
            Target = _target,
            RuntimeDirectory = _runtimeFolder,
            Cooked = _cooked,
            Console = _console && _target.Os == "win",
            Key = Encrypt ? _key.Key : null,
            Importers = _host.Importers,
        };
    }

    /// <summary>Looks at the disk again: the manifest, the output folder, the runtime. Cheap; the window calls it when it opens, after a change and from <i>Check again</i>.</summary>
    public void Refresh()
    {
        _key.Reread();
        var list = new List<ExportCheck>();
        list.AddRange(ExportPreflight.CheckManifest(_host.GameFolder, ref _icon, out _manifest));
        list.AddRange(ExportPreflight.CheckOutput(_host.GameFolder, _output, _protected, out _outputState));
        list.AddRange(ExportPreflight.CheckRuntime(_runtime, _target, out _runtimeFolder));
        _static = list;
        _problem = null;
    }

    /// <summary>
    /// Starts the check of the materials' shaders, and of which assets are imported when the export is cooked (the only export that reports them), on a worker (see <see cref="ImportScan"/>). It does nothing while a check for the
    /// same kind of export runs; one for the other kind is stopped at its next step, and the right one follows it. The export checks the shaders itself (<see cref="MaterialShaderExportCheck"/>), so this is only the early word.
    /// </summary>
    public void StartScan()
    {
        if (_disposed || _host.Files is not { } files || IsRunning)
        {
            return;
        }

        bool all = _cooked;
        IReadOnlyList<IAssetImporter> importers = _host.Importers;
        ImportGate gate = _host.ImportGate;
        if (IsScanning)
        {
            if (_scanAll == all)
            {
                return;
            }

            CancellationTokenSource stopped = _scanCancel;
            stopped.Cancel();
            _scanCancel = new CancellationTokenSource();
            CancellationToken token = _scanCancel.Token;
            _scan = _scan!.ContinueWith(
                _ =>
                {
                    stopped.Dispose();
                    return ImportScan.Start(files, importers, gate, all, token);
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
        else
        {
            _scan = ImportScan.Start(files, importers, gate, all, _scanCancel.Token);
        }

        _scanAll = all;
    }

    /// <summary>
    /// Starts the export on a worker. Refused, with the reason in <paramref name="problem"/>, when <see cref="WhyNot"/> says so, or when the importer gate is taken (an import, the check of the assets, another export).
    /// The job holds the gate until it ends, so the hot reloader does not import into the folder that is being copied; the game folder is not written to except the texture cache <c>imported/.cooked</c>.
    /// </summary>
    public bool Start(out string? problem)
    {
        Refresh();
        if (WhyNot is { } why)
        {
            problem = why;
            return false;
        }

        if (IsScanning)
        {
            _scanCancel.Cancel();
            WaitForScan();   // the check holds the gate for a moment longer; it stops at the next asset
            _scanCancel.Dispose();
            _scanCancel = new CancellationTokenSource();
        }

        if (!_host.ImportGate.TryEnter())
        {
            problem = "An import is running: export when it has ended.";
            return false;
        }

        ExportJob job;
        try
        {
            ExportOptions options = BuildOptions();
            _jobName = _manifest?.Name ?? Path.GetFileName(_host.GameFolder);
            _jobTarget = _target.Rid;
            job = new ExportJob(options, _run, _key.Redact, _host.ImportGate.Exit, _key.HoldBack);
            job.Start();   // from here the worker gives the gate back
        }
        catch
        {
            _host.ImportGate.Exit();   // the worker never started: nobody else will
            throw;
        }

        _job = job;
        _confirm = false;
        Remember();
        Log.Info("Export", $"Exporting {_jobName} for {_jobTarget} into {job.Output}");
        problem = null;
        return true;
    }

    /// <summary>Asks the running export to stop at its next step (see <see cref="ExportJob.Cancel"/>).</summary>
    public void Cancel() => _job?.Cancel();

    /// <summary>Forgets an export that has ended: the dialog shows its settings again. Nothing happens while the export runs.</summary>
    public void Dismiss()
    {
        if (_job is { IsEnded: true })
        {
            _job = null;
            Refresh();
        }
    }

    /// <summary>What the person asked of a line of <see cref="Checks"/> with a button (saving the scene); the dialog does the rest (a folder dialog for <see cref="ExportCheckAction.ChooseRuntime"/>).</summary>
    public void Act(ExportCheckAction action)
    {
        if (action == ExportCheckAction.SaveScene)
        {
            _ = _host.TrySaveScene(out string? error);
            Refresh();
            _problem = error is null ? null : _key.Redact(error);
        }
    }

    /// <summary>The ended export in a sentence: what was made and how big it is, or how it failed. Null before an export has ended.</summary>
    public string? Summary
    {
        get
        {
            if (Report is not { } report)
            {
                return null;
            }

            if (report.Cancelled)
            {
                return $"The export was cancelled. {report.Output} holds what was written so far, marked as unfinished; the next export into it replaces it.";
            }

            if (!report.Success)
            {
                return $"The export failed: {report.Error}";
            }

            string warnings = report.Warnings.Count == 0 ? "" : $" {report.Warnings.Count} warning{(report.Warnings.Count == 1 ? "" : "s")}.";
            return $"Exported {_jobName} for {_jobTarget}: {report.Result!.Files.Count} files, {FormatSize(report.Bytes)}, in {report.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s. It is in {report.Output}.{warnings}";
        }
    }

    /// <summary>Asks the system's dialog for the output folder; false when a dialog is open already. A refusal or a missing backend is in <see cref="Problem"/> and the typed path still works.</summary>
    public bool BrowseOutput(IFileDialogs dialogs) =>
        dialogs.OpenFolder(DefaultFolder(_output), result => Chosen(result, folder => OutputFolder = folder));

    /// <summary>Asks the system's dialog for the runtime folder; as <see cref="BrowseOutput"/>.</summary>
    public bool BrowseRuntime(IFileDialogs dialogs) =>
        dialogs.OpenFolder(DefaultFolder(_runtime), result => Chosen(result, folder => RuntimeOverride = folder));

    /// <summary>The size as the dialog says it: <c>12.3 MiB</c>.</summary>
    public static string FormatSize(long bytes) =>
        bytes >= 1024L * 1024 * 1024 ? (bytes / 1024.0 / 1024 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GiB"
        : bytes >= 1024L * 1024 ? (bytes / 1024.0 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " MiB"
        : bytes >= 1024 ? (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KiB"
        : bytes.ToString(CultureInfo.InvariantCulture) + " B";

    /// <summary>How long <see cref="Dispose"/> waits for an export that was told to stop before it lets the export end on its own (a test shortens it).</summary>
    internal TimeSpan DisposeWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// After <see cref="Dispose"/>: the task of the export that was still running when the wait was over (a step that has begun, an import or a pack, runs to its end), and so is still reading the project's files; null when no
    /// export is left running. The project keeps its files open until it ends (<see cref="EditorProject.KeepFilesUntil"/>), and the importer gate stays held until then.
    /// </summary>
    internal Task? FilesInUse { get; private set; }

    /// <summary>
    /// Ends the model with its project: the check of the assets is stopped, and an export that still runs is cancelled and waited for (up to <see cref="DisposeWait"/>). An export that cannot be stopped in that time is
    /// not abandoned and not waited for any longer: it goes on with its files until it ends, and <see cref="FilesInUse"/> is its task, for the project to close its files after it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _scanCancel.Cancel();
        WaitForScan();

        if (_job is { IsRunning: true } job)
        {
            job.Cancel();
            if (!job.Wait(DisposeWait))
            {
                Log.Warn("Export", "The export is still working on a step that cannot be interrupted: the project is closed, and its files are closed when the export ends.");
                FilesInUse = job.Completion;
            }
        }

        _scanCancel.Dispose();
    }

    private void WaitForScan()
    {
        try
        {
            _ = _scan?.Wait(TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // A check that failed has nothing to say; the export does not depend on it.
        }
    }

    private void Chosen(FileDialogResult result, Action<string> take)
    {
        if (_disposed)
        {
            return;   // the project closed while the dialog was open
        }

        if (result.HasPaths)
        {
            take(result.Paths[0]);
        }
        else if (result.Error is { } error)
        {
            _problem = $"The system's folder dialog is not available ({error}): type the path of the folder.";
        }
    }

    private string? DefaultFolder(string text)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(text) && Path.IsPathRooted(text.Trim()) && Directory.Exists(text.Trim()))
            {
                return text.Trim() + Path.DirectorySeparatorChar;
            }

            return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_host.GameFolder))) is { } parent ? parent + Path.DirectorySeparatorChar : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private void Changed()
    {
        Refresh();
        Remember();
    }

    private void Remember() =>
        _preferences.SetExport(_host.GameFolder, new ExportChoices(_target.Rid, _suggested ? "" : _output, _cooked, _console, _runtime));

    // Beside the game's folder, where a person looks for it, and one for each platform: they do not replace each other.
    private string Suggestion() => Path.TrimEndingDirectorySeparator(Path.GetFullPath(_host.GameFolder)) + "-" + _target.Rid;
}
