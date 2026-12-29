using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Xml;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Graphs;
using Weft.Editor.Settings;
using Weft.Host;
using Weft.Host.Editing;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;
using Weft.Scripting;
using Weft.Content.Assets;

namespace Weft.Editor;

/// <summary>
/// What the editor has open: a game folder, the session that holds its world, the scene being edited, the selection and the undo history. The session is a game's (the same <see cref="ScriptSession"/> the
/// runtime makes) that runs no scripts while editing. <b>Play</b> keeps a snapshot of the world, makes a new session that runs the game's packages over the scene, and <b>Stop</b> makes an editing
/// session again and puts the snapshot back under the same entity ids, so the selection and the history still point at the same entities. Only one session exists at a time (the UI library and others
/// have one state per process), which is why Play and Stop replace it.
/// </summary>
public sealed class EditorProject : IDisposable
{
    private WorldSnapshot? _beforePlay;
    private string? _sceneBeforePlay; // the same scene as text: what is left of it if no editing session can be started again
    private (List<Entity> Items, Entity? Active) _selectedBeforePlay = ([], null); // the selection as it was in the edited world: Stop gives it back, ids and all
    private readonly WorldRef _sceneWorldRef;
    private readonly EditHistory _sceneHistory = new();
    private readonly Selection _sceneSelected;
    private readonly ViewportMarks _sceneMarks;
    private readonly List<PrefabStageEntry> _stages = [];
    private readonly Dictionary<string, Weft.Content.Terrain.TerrainData> _terrainEdits = new(StringComparer.Ordinal);
    private TerrainTool? _terrainTool;
    private bool _disposed;

    public EditorProject(string gameFolder, string? userFolder = null)
    {
        ComponentDefaults.RegisterEngine();   // what Add component and Reset to default start the engine's components as
        GameFolder = Path.GetFullPath(gameFolder);
        UserFolder = userFolder;
        ImportGate = ImportGate.ForFolder(GameFolder);
        _sceneWorldRef = new WorldRef(() => Session?.World ?? throw new InvalidOperationException("The project has no session."));
        Debugging = new LuauDebugging(this);
        Session = Start(runScripts: false, scene: null, realAudio: false);
        _sceneSelected = new Selection(() => Session.World);
        _sceneMarks = new ViewportMarks(() => Session.World);
        SessionReplacing += ReleaseCatalog;   // the catalog reads the session's files: it lets go before they are disposed
    }

    public string GameFolder { get; }

    private AssetCatalog? _catalog;

    /// <summary>
    /// The assets of the game by kind, for the pickers of asset fields (see <see cref="AssetCatalog"/>). It belongs to the current session: Play and Stop make a new one, and it refreshes when the hot reloader
    /// reports changes.
    /// </summary>
    public AssetCatalog Catalog =>
        _catalog ??= new AssetCatalog(Session.Files ?? throw new InvalidOperationException("The session has no file system."), Session.World.Assets ?? throw new InvalidOperationException("The session has no asset database."));

    private GameSettingsForm? _gameSettings;

    /// <summary>
    /// The form that edits the game's <c>game.wgam</c> (see <see cref="GameSettingsForm"/>): made the first time it is asked for, and kept for the project, so that what was typed stays while the window is closed, and a
    /// move of files that changed the entry scene or the icon can offer the new path to it.
    /// </summary>
    public GameSettingsForm GameSettings => _gameSettings ??= GameSettingsForm.Open(GameFolder);

    /// <summary>The Project settings window has changes to <c>game.wgam</c> that are not applied: an export reads the file, not the form.</summary>
    public bool HasManifestEdits => _gameSettings is { State: GameFileState.Present, IsDirty: true };

    /// <summary>
    /// Tells the manifest form which files moved, so that an entry scene or icon that was one of them gets its new path (the person reviews it and applies it: see <see cref="GameSettingsForm.OfferMoves"/>). A game with no
    /// <c>game.wgam</c> offers nothing, and does not make the form.
    /// </summary>
    /// <param name="moved">Each file that moved: the virtual path it had and the one it has.</param>
    public IReadOnlyList<ManifestPathMove> OfferManifestMoves(IReadOnlyList<(string From, string To)> moved)
    {
        if (_gameSettings is null && !File.Exists(Path.Combine(GameFolder, GameManifest.FileName)))
        {
            return [];
        }

        return GameSettings.OfferMoves(moved);
    }

    private ModelCollisionCache? _modelCollisions;

    /// <summary>The collision shapes the game's models were imported with, for the inspector of a <c>Collider</c>, the viewport's collider outlines and the import settings (see <see cref="ModelCollisionCache"/>).</summary>
    public ModelCollisionCache ModelCollisions => _modelCollisions ??= new ModelCollisionCache(this);

    private ModelRagdollCache? _modelRagdolls;

    /// <summary>The ragdolls the game's models were imported with, for the inspector of a model, the import settings and the viewport's drawing of a <c>Ragdoll</c> (see <see cref="ModelRagdollCache"/>).</summary>
    public ModelRagdollCache ModelRagdolls => _modelRagdolls ??= new ModelRagdollCache(this);

    private EffectPreview? _effectPreview;

    /// <summary>Plays the particle effects of the scene in the viewport while it is edited, and what the Inspector's Restart, Pause and Stop do (see <see cref="Editing.EffectPreview"/>).</summary>
    public EffectPreview EffectPreview => _effectPreview ??= new EffectPreview(this);

    /// <summary>The terrain brushes and the strokes made with them (see <see cref="Editing.TerrainTool"/>).</summary>
    public TerrainTool TerrainTool => _terrainTool ??= new TerrainTool(this);

    /// <summary>
    /// Says that the ground of the terrain <paramref name="path"/> was edited in memory: the editor keeps it, with its unsaved changes, when Play or Stop replaces the session (the new session's library is given it), and
    /// the scene's Save writes it. Forgotten when its changes are saved, or when another scene is opened.
    /// </summary>
    /// <param name="path">The virtual path of the <c>.wter</c> file.</param>
    /// <param name="data">The ground.</param>
    public void NoteTerrainEdited(string path, Weft.Content.Terrain.TerrainData data) => _terrainEdits[path] = data;

    /// <summary>A file the terrain tool wants the person to pick (set by the inspector's buttons, taken by the app, which opens the dialog).</summary>
    public (TerrainFileRequest Kind, Entity Entity)? PendingTerrainFile { get; private set; }

    /// <summary>Asks for the file dialog of an import or export of a heightmap for the terrain on <paramref name="entity"/>; the app opens it in its next frame.</summary>
    public void RequestTerrainFile(TerrainFileRequest kind, Entity entity) => PendingTerrainFile = (kind, entity);

    /// <summary>The request of <see cref="RequestTerrainFile"/>, or none, and forgets it.</summary>
    public (TerrainFileRequest Kind, Entity Entity)? TakeTerrainFileRequest()
    {
        (TerrainFileRequest, Entity)? request = PendingTerrainFile;
        PendingTerrainFile = null;
        return request;
    }

    /// <summary>Whether a terrain has changes that are not in its files.</summary>
    public bool TerrainModified => _terrainEdits.Values.Any(static d => d.IsModified);

    private NavigationBaker? _navigationBaker;

    /// <summary>Bakes the navigation meshes of the scene's volumes and puts them in the scene (see <see cref="Editing.NavigationBaker"/>).</summary>
    public NavigationBaker NavigationBaker => _navigationBaker ??= new NavigationBaker(this);

    private AssetBrowserModel? _browser;

    /// <summary>
    /// What the asset browser shows and does: its folder, rows, selection, and the operations on files (see <see cref="AssetBrowserModel"/>). It belongs to the project and reads the session's files each time, so it
    /// stays while Play and Stop replace the session.
    /// </summary>
    public AssetBrowserModel Browser => _browser ??= new AssetBrowserModel(this);

    /// <summary>
    /// Counts the times the files of the game changed under the editor: the hot reloader reported changes, an import ended, or the editor wrote, made or deleted files. The asset browser and the pickers look at the
    /// files again when it differs from what they saw.
    /// </summary>
    public int AssetsVersion { get; private set; }

    /// <summary>Counts the changes of files the hot reloader noticed and did nothing about (a text file was saved, a folder made): the list of a folder shows them, and nothing that was read from an asset is out of date.</summary>
    internal int ListingVersion { get; private set; }

    /// <summary>
    /// Says that files of the game were written, made or deleted: the database of UIDs forgets what it read, the pickers' catalog lists again and the browser rebuilds its rows. The editor's own operations call it; changes
    /// made outside it come through the hot reloader in <see cref="Update"/>.
    /// </summary>
    public void NotifyAssetsChanged()
    {
        AssetsVersion++;
        Session.World.Assets?.Refresh();
        _catalog?.Invalidate();
    }

    private void ReleaseCatalog()
    {
        _catalog?.Dispose();
        _catalog = null;
    }

    /// <summary>The project was disposed: its session is gone (see <see cref="Dispose"/>), and the editor no longer shows it.</summary>
    public bool IsDisposed => _disposed;

    public string? UserFolder { get; }

    /// <summary>The current session: an editing one, or while playing the game's.</summary>
    public ScriptSession Session { get; private set; }

    /// <summary>The world of the open scene (always <see cref="ScriptSession.World"/>, even while editing a prefab).</summary>
    public World SceneWorld => Session.World;

    /// <summary>The world as commands look it up: the active prefab stage's world in prefab mode, or the scene's.</summary>
    public WorldRef WorldRef => ActiveStage is { } stage ? stage.WorldRef : _sceneWorldRef;

    /// <summary>The active world being edited or played: the top prefab stage's world in prefab mode, otherwise the session's world.</summary>
    public World World => ActiveStage is { } stage ? stage.Stage.World : Session.World;

    public bool IsPlaying { get; private set; }

    private bool _isPaused;

    /// <summary>While playing: the world is not stepped (but <see cref="Step"/> advances it one frame). Pausing stops controller rumble.</summary>
    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            _isPaused = value;
            if (value)
            {
                Session?.Input.StopRumble();
            }
        }
    }

    /// <summary>The undo history of the active world (the active prefab stage's in prefab mode, otherwise the scene's).</summary>
    public EditHistory History => ActiveStage is { } stage ? stage.History : _sceneHistory;

    /// <summary>The edits of asset files that are written at once (a material in the inspector): they belong to no scene, so they are not in <see cref="History"/> and do not make the scene unsaved.</summary>
    public EditHistory FileHistory { get; } = new();

    // The history whose step is the latest: what Ctrl+Z takes back.
    private EditHistory UndoFrom => FileHistory.UndoOrder > History.UndoOrder ? FileHistory : History;

    // The history whose undone step is the earliest, which was undone last. A step older than an edit made since (in the other history) is not done again.
    private EditHistory? RedoFrom
    {
        get
        {
            long file = FileHistory.RedoOrder > History.UndoOrder ? FileHistory.RedoOrder : 0;
            long scene = History.RedoOrder > FileHistory.UndoOrder ? History.RedoOrder : 0;
            return file != 0 && (scene == 0 || file < scene) ? FileHistory : scene != 0 ? History : null;
        }
    }

    /// <summary>What <see cref="Undo"/> takes back ("Move Cube"), or null when there is nothing.</summary>
    public string? UndoName => UndoFrom.UndoName;

    /// <summary>What <see cref="Redo"/> does again, or null when there is nothing.</summary>
    public string? RedoName => RedoFrom?.RedoName;

    /// <summary>Takes back the last edit, of the active world or of an asset file, whichever was later. False when there is none, or when it could not be taken back (the log says why, and the step stays).</summary>
    public bool Undo() => Try(UndoFrom.Undo, "undone", UndoName);

    /// <summary>Does the edit again that <see cref="Undo"/> took back last. False like <see cref="Undo"/>.</summary>
    public bool Redo() => RedoFrom is { } history && Try(history.Redo, "done again", RedoName);

    private static bool Try(Func<bool> step, string what, string? name)
    {
        try
        {
            return step();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException || IsFileProblem(e))
        {
            Log.Error("Editor", $"{name} could not be {what}: {e.Message}");
            return false;
        }
    }

    /// <summary>The selected entities in the active world (the active prefab stage's in prefab mode, otherwise the scene's). See <see cref="Editing.Selection"/>.</summary>
    public Selection Selected => ActiveStage is { } stage ? stage.Selected : _sceneSelected;

    /// <summary>The entities hidden or locked in the Viewport for the active world (the active prefab stage's in prefab mode, otherwise the scene's). See <see cref="Editing.ViewportMarks"/>.</summary>
    public ViewportMarks Marks => ActiveStage is { } stage ? stage.Marks : _sceneMarks;

    /// <summary>The open prefab stages, outermost first; empty when editing the scene.</summary>
    public IReadOnlyList<PrefabStageEntry> PrefabStages => _stages;

    /// <summary>The top open prefab stage, or null when editing the scene.</summary>
    public PrefabStageEntry? ActiveStage => _stages.Count > 0 ? _stages[^1] : null;

    /// <summary>The undo history of the scene, also while a prefab is open (<see cref="History"/> is the prefab's then).</summary>
    internal EditHistory SceneHistory => _sceneHistory;

    /// <summary>True when a prefab is open for isolated editing.</summary>
    public bool InPrefabMode => _stages.Count > 0;

    /// <summary>Raised when a prefab stage is opened, navigated to, or closed.</summary>
    public event Action? StageChanged;

    /// <summary>The active entity of <see cref="Selected"/> (the last one picked), or none. Setting it selects only that entity, or clears the selection. An entity that was destroyed counts as none.</summary>
    public Entity? Selection
    {
        get => Selected.Active;
        set
        {
            if (value is { } entity)
            {
                Selected.Set(entity);
            }
            else
            {
                Selected.Clear();
            }
        }
    }

    /// <summary>The virtual path of the scene file (<c>res://scenes/level.wscn</c>), or null for one that was never saved.</summary>
    public string? ScenePath { get; private set; }

    /// <summary>The open scene has changes that are not in its file.</summary>
    public bool SceneDirty => !_sceneHistory.IsAtSavePoint;

    /// <summary>The active prefab stage has changes that are not in its file (false when not in prefab mode).</summary>
    public bool StageDirty => ActiveStage?.Dirty ?? false;

    /// <summary>At least one open prefab stage has changes that have not been saved.</summary>
    public bool HasUnsavedPrefabs => _stages.Any(static s => s.Dirty);

    /// <summary>The scene or an open prefab stage has changes that are not in its file. Undoing back to the saved state clears it (see <see cref="EditHistory.IsAtSavePoint"/>).</summary>
    public bool Dirty => SceneDirty || HasUnsavedPrefabs;

    // ---- What is not saved ----

    private readonly List<GraphEditorModel> _graphs = [];

    /// <summary>The graphs open in the graph editors.</summary>
    public IReadOnlyList<GraphEditorModel> Graphs => _graphs;

    /// <summary>A graph editor opened <paramref name="graph"/>: it is one of the project's documents until <see cref="CloseGraph"/>.</summary>
    public void AddGraph(GraphEditorModel graph) => _graphs.Add(graph);

    /// <summary>The graph is no longer open (its editor went on to another one, or its file was deleted); its unsaved changes are gone.</summary>
    public void CloseGraph(GraphEditorModel graph) => _graphs.Remove(graph);

    /// <summary>Files moved: a graph that is open is the one at the new path, with its unsaved changes.</summary>
    internal void FollowGraphs(IReadOnlyList<(string From, string To)> moved)
    {
        foreach ((string from, string to) in moved)
        {
            _graphs.Find(graph => graph.Path == from)?.FollowMove(to);
        }
    }

    /// <summary>Writes a graph that is open in a graph editor. The materials that use a visual shader are read again, and it is imported in the background. A file that something else
    /// changed is written over only with <paramref name="overwrite"/>.</summary>
    public bool SaveGraph(GraphEditorModel graph, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!graph.Save(overwrite))
        {
            return false;
        }

        NoteWritten(graph.Path);
        if (graph.Document.Format == AssetFormats.VisualShader)
        {
            Session.Materials.Reload(graph.Path);
        }

        return true;
    }

    /// <summary>Everything open that has unsaved changes: what is asked about before the project closes. The order is the one to save in.</summary>
    public List<UnsavedDocument> Unsaved() =>
    [
        .. _graphs.SelectMany(Unsaved),
        .. UnsavedInWorld(),
        .. HasManifestEdits ? new[] { new UnsavedDocument($"the project settings ({GameManifest.FileName})", SaveManifest, GameSettings.CanApply) } : [],
    ];

    /// <summary>The unsaved changes of what New scene and Open scene close: the prefab stages and the scene.</summary>
    public List<UnsavedDocument> UnsavedInWorld()
    {
        List<UnsavedDocument> unsaved = UnsavedStages(0);
        if (SceneDirty)
        {
            unsaved.Add(new UnsavedDocument(ScenePath is { } path ? $"the scene {path}" : "the scene, which has no file yet", () => (TrySaveScene(out string? error), error)));
        }

        return unsaved;
    }

    /// <summary>The unsaved prefab stages from <paramref name="from"/> up (0: all of them). Saving one saves the others too, from the inside out.</summary>
    public List<UnsavedDocument> UnsavedStages(int from) =>
        [.. _stages.Skip(from).Where(static s => s.Dirty).Select(s => new UnsavedDocument($"the prefab {s.Path}", () => (TrySaveAllDirtyStages(out string? error, from), error), s.CanSave))];

    /// <summary>The graph as an unsaved document, when it is one.</summary>
    public IEnumerable<UnsavedDocument> Unsaved(GraphEditorModel graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return graph.Dirty ? [new UnsavedDocument($"the graph {graph.Path}", () => (SaveGraph(graph), graph.SaveProblem), !graph.ReadOnly)] : [];
    }

    private (bool Saved, string? Error) SaveManifest()
    {
        GameSettingsResult result = GameSettings.Apply();
        return (result.Success, result.Message);
    }

    /// <summary>The last problem Play had (a script that failed): shown by the editor, cleared by the next Play.</summary>
    public string? PlayError { get; private set; }

    /// <summary>Raised when Play is about to start the game, before anything of what is edited is touched.</summary>
    public event Action? BeforePlay;

    /// <summary>Raised before the session is replaced, while it still exists: whatever was made from it (renderers, the models on the GPU) lets go first.</summary>
    public event Action? SessionReplacing;

    /// <summary>Raised after the session was replaced (Play, Stop): what was made from the old one (renderers, the world they read) has to be made again.</summary>
    public event Action? SessionReplaced;

    /// <summary>
    /// "An importer is running" (see <see cref="Assets.ImportGate"/>): the hot reloader's import in <see cref="Update"/>, an import job and the asset browser's re-import take it one at a time, because they all
    /// write <c>imported/index.xml</c>.
    /// </summary>
    public ImportGate ImportGate { get; }

    /// <summary>An import job runs, or has ended and has not been taken yet (see <see cref="ReleaseJob"/>): Play and new imports wait.</summary>
    public bool ImportBusy => ImportGate.IsHeld || Job is not null;

    /// <summary>Imports by itself what is made or changed in the project while the editor runs (see <see cref="AutoImporter"/>).</summary>
    public AutoImporter AutoImport => _autoImport ??= new AutoImporter(this);

    private AutoImporter? _autoImport;

    /// <summary>
    /// Imports again, in the background, what was imported and is out of date: by another version of the engine, or files that changed while the editor was closed. For when the project opens. A project that was never imported
    /// stays so.
    /// </summary>
    public void ImportOutdated()
    {
        if (Session.Files is { } files)
        {
            AutoImport.Note(AssetImporter.LoadIndexBySource(files).Keys.Select(static source => "res://" + source));
        }
    }

    /// <summary>
    /// Says that the editor wrote or changed these files (a document made from the New menu, a graph that was saved): the ones an importer takes are imported at once, in the background, and the lists look at the
    /// files again. The hot reloader would find them too, a moment later; this does not wait for it.
    /// </summary>
    public void NoteWritten(params string[] paths)
    {
        AutoImport.Note(paths);
        NotifyAssetsChanged();
    }

    /// <summary>The import of dropped files that is running or has just ended (its report not taken yet), or null. See <see cref="TryStartImport"/>.</summary>
    public ImportJob? Job { get; private set; }

    /// <summary>The Luau debugger of the play session: whether it listens for a client, its port, and what the editor does while a script is stopped (see <see cref="LuauDebugging"/>).</summary>
    public LuauDebugging Debugging { get; }

    // The game.wgam of the last session that started.
    private GameManifest? _manifest;

    /// <summary>What a session can fail to start with: a script, a wrong file, a file or a port that is not to be had.</summary>
    private static bool IsStartProblem(Exception e) => e is ScriptException or SocketException || IsFileProblem(e);

    // Why no session can be started from the game's files as they are now, before the one that runs is given up for it. A game that needs another engine can be edited, but not played (as --game and an export refuse it).
    private string? WhyNotStart(bool toPlay = false)
    {
        try
        {
            GameManifest? game = GameManifest.Load(GameFolder, out IReadOnlyList<string> problems);
            return problems.Count > 0 ? $"{GameManifest.FileName} is wrong:\n{string.Join('\n', problems)}" : toPlay ? game?.CheckEngine() : null;
        }
        catch (Exception e) when (IsFileProblem(e))
        {
            return $"{GameManifest.FileName} cannot be read: {e.Message}";
        }
    }

    // The editing session after another one has ended, with the world and the selection that were being edited. What is wrong in the game's files is logged and does not keep it from starting; when it does not start all the
    // same, the scene that would be lost with the editor is written to a file of the game.
    private void ResumeEditing(WorldSnapshot world, (List<Entity> Items, Entity? Active) selected, string? scene)
    {
        try
        {
            Session = Start(runScripts: false, scene: null, realAudio: false, resume: true);
        }
        catch (Exception e) when (IsStartProblem(e) && SceneDirty && scene is not null)
        {
            string file = Path.Combine(GameFolder, $"recovered-{DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}{AssetFormats.Scene.Extension}");
            File.WriteAllText(file, scene);
            throw new IOException($"The editor cannot go on: {e.Message}\nThe scene that was open, with its unsaved changes, was written to {file}.", e);
        }

        Session.World.Restore(world);
        Selected.Set(selected.Items, selected.Active);
        SessionReplaced?.Invoke();
    }

    private ScriptSession Start(bool runScripts, string? scene, bool realAudio, DebugStart? debug = null, bool resume = false)
    {
        ScriptSession session = ScriptSession.StartGame(new GameStart { Resume = resume, LastManifest = _manifest, Folder = GameFolder, UserFolder = UserFolder, Watch = true, RealAudio = realAudio, RealSteam = false, RunScripts = runScripts, Scene = scene, Debug = debug, HostPort = runScripts ? _hostPort : null });

        _manifest = session.Manifest;

        // What the watcher sees change is imported on a worker (see AutoImporter); a running game imports in place, as it always did.
        if (session.Reloader is { } reloader)
        {
            reloader.DeferImport = AutoImport.Defer;
        }

        // A prefab that changes on disk makes its instances follow it in place (entities are made and destroyed), which is not a step of the history: a command that names an entity the update destroyed
        // would act on nothing. The history of an editing session ends there (the world is as it is, and the scene stays as modified as it was); Play's world has no history to end.
        if (!runScripts)
        {
            // A scene or prefab that is read brings behaviour components that know their fields and not what the inspector shows of them (ranges, colours): the next Update reads the modules.
            session.World.BehaviourComponentDefined += (_, _) => _behavioursStale = true;
            session.BehaviourModules.Changed += _ => _behavioursStale = true;   // a script that was read again (in the VM that only reads declarations)
            session.World.PrefabsChanged += update =>
            {
                if (update.Updated.Count > 0)
                {
                    _sceneHistory.Clear();
                }
            };
        }

        // The terrains edited and not saved are carried into the new session: Play shows them, and Stop gives the editor the same ground again.
        foreach (string path in _terrainEdits.Keys.ToArray())
        {
            if (_terrainEdits[path].IsModified)
            {
                _ = session.Terrain.Preload(path, _terrainEdits[path]);
            }
            else
            {
                _terrainEdits.Remove(path);
            }
        }

        return session;
    }

    // ---- Prefab mode (isolated prefab stages) ----

    /// <summary>
    /// Opens <paramref name="path"/> in a <see cref="PrefabStage"/> on top of the stage stack (or pops back to it if it is already open lower on the stack). Refuses while playing, or when returning to an outer
    /// open prefab while an inner stage still has unsaved changes.
    /// </summary>
    public bool TryOpenPrefab(string path, out string? error) => TryOpenPrefab(path, null, out error);

    /// <summary>
    /// Opens the prefab at <paramref name="path"/> with the content of <paramref name="copy"/>, a copy of unsaved work: a stage that is not saved, over a file that stays as it is. False with a reason when the copy
    /// does not load or the prefab is open already.
    /// </summary>
    internal bool TryRestorePrefab(string path, string copy, out string? error) => TryOpenPrefab(path, copy, out error);

    private bool TryOpenPrefab(string path, string? copy, out string? error)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (IsPlaying)
        {
            error = "Stop the game before opening a prefab.";
            return false;
        }

        string resolved = Session.World.Assets?.ResolvePath(path) ?? path;
        for (int i = 0; i < _stages.Count; i++)
        {
            if (string.Equals(_stages[i].Path, resolved, StringComparison.Ordinal))
            {
                if (copy is not null)
                {
                    error = "That prefab is open already.";
                    return false;
                }

                if (i == _stages.Count - 1)
                {
                    error = null;
                    return true;
                }

                for (int j = i + 1; j < _stages.Count; j++)
                {
                    if (_stages[j].Dirty)
                    {
                        error = "That prefab is already open. Save or close the inner prefab first.";
                        return false;
                    }
                }

                ClosePrefabStagesTo(i + 1);
                error = null;
                return true;
            }
        }

        try
        {
            PrefabStage stage = copy is null ? PrefabStage.Open(Session, resolved) : PrefabStage.Open(Session, resolved, copy);
            var entry = new PrefabStageEntry(stage);
            if (copy is not null)
            {
                entry.History.Clear();
                entry.History.MarkUnsaved();
            }

            entry.Selected.Set(stage.Root);
            stage.World.PrefabsChanged += update =>
            {
                if (update.Updated.Count > 0)
                {
                    entry.History.Clear();
                }
            };
            _stages.Add(entry);
            StageChanged?.Invoke();
            Log.Info("Editor", $"Opened prefab {entry.Path}");
            error = null;
            return true;
        }
        catch (Exception e) when (IsFileProblem(e) || e is InvalidOperationException)
        {
            Log.Error("Editor", $"Could not open prefab {path}: {e.Message}");
            error = $"The prefab {path} could not be opened:\n{e.Message}";
            return false;
        }
    }

    /// <summary>
    /// Writes the active prefab stage to its file, refreshes the scene and any outer open stages, and marks the stage's history saved.
    /// </summary>
    public bool TrySaveActiveStage(out string? error, bool overwrite = false)
    {
        if (ActiveStage is not { } entry)
        {
            error = "No prefab stage is open.";
            return false;
        }

        try
        {
            entry.Stage.Save(overwrite);
            for (int i = 0; i < _stages.Count - 1; i++)
            {
                _stages[i].Stage.World.ApplyPrefabUpdates();
            }

            entry.History.MarkSaved();
            NotifyAssetsChanged();
            Log.Info("Editor", $"Saved {entry.Path}");
            error = null;
            return true;
        }
        catch (Exception e) when (IsFileProblem(e) || e is InvalidOperationException)
        {
            Log.Error("Editor", $"Could not save {entry.Path}: {e.Message}");
            error = $"The prefab could not be saved to {entry.Path}:\n{e.Message}";
            return false;
        }
    }

    /// <summary>Saves every dirty open prefab stage from innermost down to <paramref name="fromIndex"/>. Stops on the first failure.</summary>
    public bool TrySaveAllDirtyStages(out string? error, int fromIndex = 0)
    {
        fromIndex = Math.Clamp(fromIndex, 0, _stages.Count);
        bool savedAny = false;
        for (int i = _stages.Count - 1; i >= fromIndex; i--)
        {
            PrefabStageEntry entry = _stages[i];
            if (!entry.Dirty)
            {
                continue;
            }

            try
            {
                entry.Stage.Save();
                for (int j = 0; j < i; j++)
                {
                    _stages[j].Stage.World.ApplyPrefabUpdates();
                }

                entry.History.MarkSaved();
                savedAny = true;
                Log.Info("Editor", $"Saved {entry.Path}");
            }
            catch (Exception e) when (IsFileProblem(e) || e is InvalidOperationException)
            {
                if (savedAny)
                {
                    NotifyAssetsChanged();
                }

                Log.Error("Editor", $"Could not save {entry.Path}: {e.Message}");
                error = $"The prefab could not be saved to {entry.Path}:\n{e.Message}";
                return false;
            }
        }

        if (savedAny)
        {
            NotifyAssetsChanged();
        }

        error = null;
        return true;
    }

    /// <summary>Closes prefab stages from the top of the stack until <paramref name="targetCount"/> remain (0 exits prefab mode back to the scene).</summary>
    public void ClosePrefabStagesTo(int targetCount)
    {
        targetCount = Math.Clamp(targetCount, 0, _stages.Count);
        if (_stages.Count == targetCount)
        {
            return;
        }

        while (_stages.Count > targetCount)
        {
            PrefabStageEntry entry = _stages[^1];
            _stages.RemoveAt(_stages.Count - 1);
            entry.Stage.Dispose();
        }

        StageChanged?.Invoke();
    }

    /// <summary>Closes the active prefab stage, returning to the outer stage or the scene.</summary>
    public void ClosePrefabStage() => ClosePrefabStagesTo(_stages.Count - 1);

    /// <summary>Closes all open prefab stages and returns to editing the scene.</summary>
    public void ExitPrefabMode() => ClosePrefabStagesTo(0);

    // ---- Scenes ----

    /// <summary><see cref="NewScene"/>, or the reason why not in <paramref name="error"/> (<see cref="SceneProblem"/>).</summary>
    public bool TryNewScene(out string? error)
    {
        error = SceneProblem;
        if (error is not null)
        {
            return false;
        }

        NewScene();
        return true;
    }

    /// <summary>Starts an empty scene.</summary>
    public void NewScene()
    {
        EndGameForScene();
        ExitPrefabMode();
        foreach (Entity root in SceneWorld.Roots())
        {
            SceneWorld.Destroy(root);
        }

        ScenePath = null;
        _sceneSelected.Clear();
        _sceneMarks.Clear();
        _sceneHistory.Clear();
        _sceneHistory.MarkSaved();
        DiscardTerrainEdits();
    }

    /// <summary>
    /// Opens the scene file at <paramref name="path"/>, replacing the entities in the world. When the file cannot be loaded (it does not parse, it is from a newer engine) the exception is thrown and the world, the
    /// scene's path, the history and the selection are exactly as they were: the entities that were taken out come back under the same ids.
    /// </summary>
    public void OpenScene(string path)
    {
        EndGameForScene();
        if (!Session.Files!.FileExists(SceneWorld.Assets?.ResolvePath(path) ?? path))
        {
            throw new FileNotFoundException($"The scene {path} does not exist.", path); // before the scene being edited is cleared
        }

        ExitPrefabMode();

        // The file can still fail halfway (a version check, a component): the world is put back from this, so nothing is lost and the next Save cannot write an empty scene over the old one.
        WorldSnapshot before = SceneWorld.Snapshot();
        foreach (Entity root in SceneWorld.Roots())
        {
            SceneWorld.Destroy(root);
        }

        try
        {
            SceneWorld.LoadSceneFile(path);
        }
        catch
        {
            SceneWorld.Restore(before);
            throw;
        }

        ScenePath = path;
        _sceneSelected.Clear();
        _sceneMarks.Clear();
        _sceneHistory.Clear();
        _sceneHistory.MarkSaved();
        DiscardTerrainEdits();
        Log.Info("Editor", $"Opened {path}");
    }

    /// <summary>
    /// Opens a scene from <paramref name="copy"/>, a copy of unsaved work, as the scene of the file <paramref name="path"/> (null: one that never had a file). It is not saved, and no file is written. False with a
    /// reason, and the world as it was, when the copy does not load or something open would be lost.
    /// </summary>
    internal bool TryRestoreScene(string? path, string copy, out string? error)
    {
        error = SceneProblem ?? (SceneDirty || HasUnsavedPrefabs ? "Other unsaved changes are open." : null);
        if (error is not null)
        {
            return false;
        }

        EndGameForScene();
        ExitPrefabMode();
        WorldSnapshot before = SceneWorld.Snapshot();
        foreach (Entity root in SceneWorld.Roots())
        {
            SceneWorld.Destroy(root);
        }

        try
        {
            SceneWorld.LoadScene(copy);
        }
        catch (Exception e) when (IsFileProblem(e) || e is InvalidOperationException or ArgumentException)
        {
            SceneWorld.Restore(before);
            error = e.Message;
            return false;
        }

        ScenePath = path;
        _sceneSelected.Clear();
        _sceneMarks.Clear();
        _sceneHistory.Clear();
        _sceneHistory.MarkUnsaved();
        DiscardTerrainEdits();
        return true;
    }

    // The unsaved ground of the scene that was closed is thrown away (as its other unsaved changes are): the library reads the files again when a terrain is next used.
    private void DiscardTerrainEdits()
    {
        TerrainTool.Cancel();
        _terrainEdits.Clear();
        Session.Terrain.DiscardUnsaved();
    }

    /// <summary>The scene file <c>game.wgam</c> names as the game's entry scene (<c>res://scenes/level.wscn</c>), when the manifest names one and the file is there; otherwise null.</summary>
    public string? EntryScenePath()
    {
        if (GameManifest.Load(GameFolder, out _)?.EntryScene is not { } entry)
        {
            return null;
        }

        string path = "res://" + entry;
        return Session.Files is { } files && files.FileExists(path) ? path : null;
    }

    /// <summary>
    /// The scene to open when the project is opened: <paramref name="lastScene"/> (the one open when the project was last closed) when it is still there, otherwise the game's entry scene
    /// (<see cref="EntryScenePath"/>), otherwise null (an empty scene).
    /// </summary>
    public string? StartScenePath(string? lastScene)
    {
        if (lastScene is not null && Session.Files is { } files && files.FileExists(SceneWorld.Assets?.ResolvePath(lastScene) ?? lastScene))
        {
            return lastScene;
        }

        return EntryScenePath();
    }

    /// <summary>The scene file moved (an asset move renamed it) while the scene stays open as it is: <see cref="ScenePath"/> follows it. Nothing happens for a scene that has no file.</summary>
    public void FollowScene(string path)
    {
        if (ScenePath is not null)
        {
            ScenePath = path;
        }
    }

    /// <summary>The problems a scene file's reading or writing can end in: what the editor reports in a message instead of failing.</summary>
    internal static bool IsFileProblem(Exception e) => e is IOException or ContentException or FormatException or UnauthorizedAccessException;

    /// <summary><see cref="OpenScene"/> that reports a file problem in <paramref name="error"/> (the world untouched) instead of throwing it.</summary>
    public bool TryOpenScene(string path, out string? error)
    {
        error = SceneProblem;
        if (error is not null)
        {
            return false;
        }

        try
        {
            OpenScene(path);
            error = null;
            return true;
        }
        catch (Exception e) when (IsFileProblem(e))
        {
            Log.Error("Editor", $"Could not open {path}: {e.Message}");
            error = $"The scene {path} could not be opened:\n{e.Message}";
            return false;
        }
    }

    /// <summary>
    /// Saves the scene to its file, or says why not: false with no <paramref name="error"/> when the scene has no file yet (use <see cref="TrySaveSceneAs"/>), false with one when writing failed (a read-only
    /// file or part of the game); the scene is then still modified.
    /// </summary>
    public bool TrySaveScene(out string? error)
    {
        error = null;
        return ScenePath is { } path && TrySaveSceneAs(path, out error);
    }

    /// <summary><see cref="SaveSceneAs"/> that reports a file problem in <paramref name="error"/> instead of throwing it.</summary>
    public bool TrySaveSceneAs(string path, out string? error)
    {
        error = SceneProblem;
        if (error is not null)
        {
            return false;
        }

        try
        {
            SaveSceneAs(path);
            error = null;
            return true;
        }
        catch (Exception e) when (IsFileProblem(e))
        {
            Log.Error("Editor", $"Could not save {path}: {e.Message}");
            error = $"The scene could not be saved to {path}:\n{e.Message}";
            return false;
        }
    }

    /// <summary>Saves the scene to its file; false when it has none yet (use <see cref="SaveSceneAs"/>).</summary>
    public bool SaveScene()
    {
        if (ScenePath is null)
        {
            return false;
        }

        SaveSceneAs(ScenePath);
        return true;
    }

    public void SaveSceneAs(string path)
    {
        if (!AssetFormats.Scene.Matches(path))
        {
            path += AssetFormats.Scene.Extension;
        }

        EndGameForScene();
        TerrainTool.Cancel();
        SceneWorld.SaveSceneFile(path);
        SaveTerrains();
        ScenePath = path;
        _sceneHistory.MarkSaved();
        Log.Info("Editor", $"Saved {path}");
    }

    /// <summary>Writes the maps of the terrains that were edited since they were last saved (the scene's Save does it too). A terrain is written as the library keeps its own writes apart from changes made outside.</summary>
    public void SaveTerrains()
    {
        IReadOnlyList<string> written = Session.Terrain.SaveAll();
        if (written.Count > 0)
        {
            Log.Info("Editor", $"Saved {string.Join(", ", written)}");
            NoteWritten(written.ToArray());
        }
    }

    /// <summary>The scene files of the game (every <c>.wscn</c> under <c>res://</c>), as virtual paths.</summary>
    public List<string> SceneFiles() => [.. Session.Files!.EnumerateFiles("res://", "*" + AssetFormats.Scene.Extension, recursive: true).Order(StringComparer.Ordinal)];

    // ---- Importing dropped files ----

    /// <summary>
    /// Starts <paramref name="plan"/> on a worker thread: it copies the files into the project and imports them (see <see cref="ImportJob"/>). Refused, with the reason, while playing (the game has the files
    /// open and the session is about to be replaced), while another import is running, or when the project has no writable file system. While the job runs the hot reloader is not polled, so two importers
    /// never write the import index at once; when it ends, the next <see cref="Update"/> lets the reloader catch up (the artifacts are current, so it only reloads what the files changed).
    /// </summary>
    public bool TryStartImport(DropPlan plan, out ImportJob? job, out string? problem)
    {
        job = null;
        if (IsPlaying)
        {
            problem = "Files cannot be added while the game is playing. Stop it first.";
        }
        else if (Session.Files is not { } files)
        {
            problem = "The game has no file system to add files to.";
        }
        else if (Job is not null || !ImportGate.TryEnter())
        {
            problem = "An import is already running. Wait for it to end.";
        }
        else
        {
            problem = null;
            try
            {
                job = new ImportJob(files, Importers, new ProjectDropTargets(files, GameFolder), plan, ImportGate.Exit);
                job.Start(); // from here the worker gives the gate back
                Job = job;
            }
            catch
            {
                ImportGate.Exit(); // the worker never started: nobody else will
                throw;
            }
        }

        return problem is null;
    }

    /// <summary>Starts the job that imports what <paramref name="changed"/> left out of date (see <see cref="ImportJob"/>'s constructor for it). False when the importer is busy or the game is playing: it is tried again later.</summary>
    internal bool TryStartAutoImport(IReadOnlyList<string> changed, out ImportJob? job)
    {
        job = null;
        if (IsPlaying || _disposed || Session.Files is not { } files || Job is not null || !ImportGate.TryEnter())
        {
            return false;
        }

        try
        {
            job = new ImportJob(files, Importers, changed, ImportGate.Exit);
            job.Start(); // from here the worker gives the gate back
            Job = job;
        }
        catch
        {
            ImportGate.Exit(); // the worker never started: nobody else will
            throw;
        }

        return true;
    }

    /// <summary>The importers the editor imports with: the engine's (<see cref="ScriptSession.Importers"/>); a test puts its own.</summary>
    public IReadOnlyList<IAssetImporter> Importers { get; set; } = ScriptSession.Importers;

    /// <summary>How the last re-import ended (the asset browser's <i>Re-import</i>, the import settings panel's <i>Apply and re-import</i>); null before the first. Taken from the ended job by <see cref="Update"/>.</summary>
    public ReimportOutcome? LastReimport { get; private set; }

    private int _reimports;
    private long _reimportStarted;

    /// <summary>
    /// Starts the re-import of the one asset at <paramref name="path"/> on a worker thread (see <see cref="ImportJob"/>'s re-import constructor): the editor stays responsive, the hot reloader waits, and how it ended is
    /// in <see cref="LastReimport"/> a frame after it did. Refused, with the reason, while playing, while another import is running, and for a file that is not the game's own (a package's).
    /// <para>
    /// <paramref name="prepare"/> is for what has to be written for the import and must not be written without the importer's gate (the import settings): it runs once the gate is held, which is before anything else is
    /// done, and what it returns is the reason to stop (nothing is started and the gate is given back) or null to go on, so that the files it wrote are the ones the job imports, and nobody else imports in between.
    /// </para>
    /// </summary>
    public bool TryStartReimport(string path, out string? problem, Func<string?>? prepare = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (IsPlaying)
        {
            problem = "Stop the game before importing.";
        }
        else if (Session.Files is not { } files)
        {
            problem = "The game has no file system to import from.";
        }
        else if (!path.StartsWith("res://", StringComparison.Ordinal))
        {
            problem = $"{VfsPath.FileName(path)} is not a file of the game: only those are imported from the editor.";
        }
        else if (Job is not null || !ImportGate.TryEnter())
        {
            problem = "An import is running: try again when it has ended.";
        }
        else
        {
            problem = null;
            try
            {
                if (prepare?.Invoke() is { } stop)
                {
                    problem = stop;
                    ImportGate.Exit();
                    return false;
                }

                var job = new ImportJob(files, Importers, path, ImportGate.Exit);
                _reimportStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                job.Start(); // from here the worker gives the gate back
                Job = job;
            }
            catch
            {
                ImportGate.Exit(); // the worker never started: nobody else will
                throw;
            }
        }

        return problem is null;
    }

    // A re-import job that ended: its outcome is kept for whoever looks at the asset, and the job is let go.
    private void TakeReimport()
    {
        if (Job is not { IsEnded: true, ReimportPath: { } path, Report: { } report })
        {
            return;
        }

        string? message = report.Error ?? report.Failed.Select(f => f.Message).FirstOrDefault();
        bool success = report.Success;
        if (!success && message is null)
        {
            message = report.Cancelled ? "The import was cancelled." : "The import did not finish.";
        }

        string name = VfsPath.FileName(path);
        TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_reimportStarted);
        string text = !success
            ? $"{name} could not be imported: {message}"
            : report.Imported.Count > 0 ? $"Imported {name} again." : $"{name} was checked: its importer makes no file of it (a shader module that other shaders import, say).";
        LastReimport = new ReimportOutcome(path, success, text, ++_reimports, elapsed);
        if (success)
        {
            Log.Info("Editor", LastReimport.Message);
        }
        else
        {
            Log.Error("Editor", LastReimport.Message);
        }

        ReleaseJob();
        Session.Reloader?.NotifyImported(report.Imported);
    }

    /// <summary>Forgets the ended job (its report was taken).</summary>
    public void ReleaseJob()
    {
        if (Job is { IsEnded: true } ended)
        {
            if (ended.Report is { } report)
            {
                AutoImport.Settle(report);
            }

            Job = null;
            NotifyAssetsChanged(); // the job copied and imported files
        }
    }

    // ---- Play ----

    private readonly List<IDisposable> _clients = [];
    private int? _hostPort;

    /// <summary>What starts a client of <see cref="PlayAsServer"/>: a runtime in a window of its own. Disposing what it returns ends the client.</summary>
    public Func<NetworkClientStart, IDisposable> ClientLauncher { get; set; } = static start => new NetworkClientProcess(start);

    /// <summary>How many clients the play has started.</summary>
    public int ClientCount => _clients.Count;

    /// <summary>
    /// Plays with the editor's session as the server of a replication session and starts the clients, which join it over loopback from the same scene. The game's scripts see <c>game.host_port()</c> here and
    /// <c>game.join_address()</c> in the clients; when they neither host nor join, the engine does. <see cref="Stop"/> ends the clients with the game. Returns false as <see cref="Play"/> does.
    /// </summary>
    public bool PlayAsServer(NetworkPlayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (IsPlaying)
        {
            return false;
        }

        _hostPort = 0;
        try
        {
            if (!Play())
            {
                return false;
            }
        }
        finally
        {
            _hostPort = null;
        }

        if (!Session.Replication.IsServer)
        {
            PlayError = Session.Replication.IsClient ? "The game joined a server of its own: no clients were started." : "The game cannot host a session (is the network library installed?).";
            Log.Error("Editor", PlayError);
            return true;
        }

        _ = Session.Net.Simulate(options.LagMilliseconds, options.Loss);
        int count = Math.Clamp(options.Clients, 0, NetworkPlayOptions.MaxClients);
        string user = ScriptSession.UserDirectoryFor(GameFolder, UserFolder, Weft.Content.Packages.GameManifest.Load(GameFolder, out _));
        try
        {
            Directory.CreateDirectory(user);
            string sceneFile = Path.Combine(user, "network-play.wscn");
            File.WriteAllText(sceneFile, _sceneBeforePlay);
            for (int number = 1; number <= count; number++)
            {
                var start = new NetworkClientStart(number, GameFolder, Path.Combine(user, "network-client-" + number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    "127.0.0.1:" + Session.Replication.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), sceneFile, options);
                _clients.Add(ClientLauncher(start));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            PlayError = $"A client did not start: {e.Message}";
            Log.Error("Editor", PlayError);
        }

        Log.Info("Editor", $"Hosting on port {Session.Replication.Port} with {_clients.Count} client(s)");
        return true;
    }

    // The clients of a network play end with the game they joined.
    private void EndClients()
    {
        if (Session is not null && _clients.Count > 0)
        {
            _ = Session.Net.Simulate(0, 0);
        }

        foreach (IDisposable client in _clients)
        {
            client.Dispose();
        }

        _clients.Clear();
    }

    /// <summary>Runs the game's packages over a copy of the scene. Returns false (and says why in <see cref="PlayError"/>) when the game's scripts failed: the editor is back in editing, as it was.</summary>
    public bool Play()
    {
        if (IsPlaying)
        {
            return true;
        }

        PlayError = null;
        if (ImportBusy)
        {
            PlayError = "Files are being imported. Play when the import has ended.";
            return false;
        }

        if (HasUnsavedPrefabs)
        {
            PlayError = "Save or discard prefab changes before playing.";
            return false;
        }

        string scene;
        try
        {
            scene = SceneWorld.SaveScene();
            PlayError = WhyNotStart(toPlay: true);
        }
        catch (ContentException e)
        {
            scene = "";
            PlayError = $"The scene cannot be written: {e.Message}";
        }

        if (PlayError is not null)
        {
            Log.Error("Editor", $"Play failed: {PlayError}");
            return false;
        }

        BeforePlay?.Invoke();
        ExitPrefabMode();

        // The play world is made from the scene file, so its entities have other ids than the edited ones (a script or the engine can make entities before the scene loads): the selection follows its
        // entities there by their names from the top down, and Stop gives the edited ids back (the edited world is put back as it was, ids and all).
        _beforePlay = SceneWorld.Snapshot();
        _selectedBeforePlay = ([.. Selected.Items], Selected.Active);
        List<List<string>?> selectedPaths = [.. _selectedBeforePlay.Items.Select(e => NamePath(SceneWorld, e))];
        List<string>? activePath = _selectedBeforePlay.Active is { } active ? NamePath(SceneWorld, active) : null;
        _sceneBeforePlay = scene;
        SessionReplacing?.Invoke();
        Session.Dispose();
        _stopPending = false;
        DebugStart? debug = Debugging.BeginStart();
        try
        {
            Session = Start(runScripts: true, scene: scene, realAudio: true, debug);
        }
        catch (Exception e) when (IsStartProblem(e))
        {
            PlayError = e is SocketException ? $"The Luau debugger could not listen on port {Debugging.Port}: {e.Message}" : e.Message;
            Log.Error("Editor", $"Play failed: {PlayError}");
            Debugging.Forget();
            ResumeEditing(_beforePlay, _selectedBeforePlay, scene);
            _beforePlay = null;
            return false;
        }
        finally
        {
            Debugging.EndStart();
        }

        IsPlaying = true;
        IsPaused = false;
        Selected.Set(selectedPaths.Select(path => FindByNamePath(World, path)), FindByNamePath(World, activePath));
        Log.Info("Editor", "Playing");
        SessionReplaced?.Invoke();
        return true;
    }

    /// <summary>
    /// Reads the game's packages again, so that a package that was just made (or whose <c>mod.wmod</c> changed) is mounted, its scripts are behaviours and its folder is in the Assets panel, without leaving the editor. The packages are
    /// found when a session starts, so this makes the editing session again, as Stop does: the open scene is put back as it was (entities keep their ids, the selection and the undo history stay) and an open prefab stage is
    /// closed. Returns false, with the reason, while the game runs, an import runs, or a prefab stage has unsaved changes.
    /// </summary>
    public bool TryReloadPackages(out string? error)
    {
        if (IsPlaying)
        {
            error = "Stop the game first: its packages are loaded while it runs.";
            return false;
        }

        if (ImportBusy)
        {
            error = "Files are being imported. Try again when the import has ended.";
            return false;
        }

        if (HasUnsavedPrefabs)
        {
            error = "Save or discard prefab changes first: the packages are read again, which closes the prefab.";
            return false;
        }

        error = WhyNotStart();
        if (error is not null)
        {
            Log.Error("Editor", $"The packages could not be read again: {error}");
            return false;
        }

        ExitPrefabMode();
        WorldSnapshot snapshot = SceneWorld.Snapshot();
        (List<Entity> Items, Entity? Active) selected = ([.. Selected.Items], Selected.Active);
        string? scene = null;
        try
        {
            scene = SceneWorld.SaveScene();
        }
        catch (ContentException e)
        {
            Log.Warn("Editor", $"The scene cannot be written: {e.Message}");
        }

        SessionReplacing?.Invoke();
        Session.Dispose();
        ResumeEditing(snapshot, selected, scene);
        Log.Info("Editor", "The packages were read again");
        return true;
    }

    /// <summary>Ends the run: the editing session is made again and the world is put back as it was when Play was pressed.</summary>
    public void Stop()
    {
        if (!IsPlaying)
        {
            return;
        }

        if (Debugging.Holding)
        {
            // The game is stopped in the debugger, inside the call that runs its scripts: its session cannot be taken apart from here. The scripts are let go on (and the debugger stops stopping them), and the
            // session ends when they have returned to the editor (see ApplyPendingStop).
            RequestStop();
            return;
        }

        _stopPending = false;
        SessionReplacing?.Invoke();
        Debugging.Forget();
        EndClients();
        Session.Dispose();
        IsPlaying = false;
        IsPaused = false;
        ResumeEditing(_beforePlay!, _selectedBeforePlay, _sceneBeforePlay);
        _beforePlay = null;
        _sceneBeforePlay = null;
        Log.Info("Editor", "Stopped");
    }

    // The names from the top-level entity down to this one (siblings have different names), or null when one of them has none.
    private static List<string>? NamePath(World world, Entity entity)
    {
        var names = new List<string>();
        for (Entity at = entity; !at.IsNull; at = world.GetParent(at))
        {
            if (world.GetName(at) is not { Length: > 0 } name)
            {
                return null;
            }

            names.Add(name);
        }

        names.Reverse();
        return names;
    }

    // The entity of the world at that path of names (see NamePath), or the null entity.
    private static Entity FindByNamePath(World world, List<string>? path)
    {
        if (path is null || path.Count == 0)
        {
            return default;
        }

        Entity found = default;
        List<Entity> level = world.Roots();
        foreach (string name in path)
        {
            found = level.FirstOrDefault(e => world.GetName(e) == name);
            if (found.IsNull)
            {
                return default;
            }

            level = world.Children(found);
        }

        return found;
    }

    private volatile bool _stopPending;

    /// <summary>The game is to be stopped as soon as it can be: a stop was asked for while it was held in the debugger (see <see cref="Stop"/>).</summary>
    public bool StopPending => _stopPending;

    /// <summary>
    /// Asks for the game to stop as soon as the scripts that are running have returned to the editor. Used while the game is stopped in the debugger and when a client asks to end it, which happens on another
    /// thread: nothing but a flag is set here, and the debugger is told not to stop again.
    /// </summary>
    public void RequestStop()
    {
        if (!IsPlaying && !Debugging.Holding)
        {
            return;
        }

        _stopPending = true;
        Debugging.Release();
    }

    /// <summary>Ends the game if a stop was asked for (<see cref="RequestStop"/>, or the game's own <c>game.quit()</c>) and the scripts are no longer held. Called by <see cref="Update"/>.</summary>
    public void ApplyPendingStop()
    {
        if ((_stopPending || (IsPlaying && GameLibrary.QuitRequested)) && !Debugging.Holding)
        {
            _stopPending = false;
            Stop();
        }
    }

    /// <summary>
    /// Why the scene cannot be changed or written now, or null: the game is held in the debugger, inside the call that runs its scripts, and the world is the running game's until they have returned. An answer that was waited
    /// for (a file dialog, the question about unsaved changes) can arrive at such a moment.
    /// </summary>
    public string? SceneProblem => Debugging.Holding ? "The game is stopped in the debugger: let it go on, or stop it, and try again." : null;

    // What changes or writes the scene is done to the edited one: the game ends first.
    private void EndGameForScene()
    {
        if (SceneProblem is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        Stop();
    }

    /// <summary>One frame of a paused run.</summary>
    public void Step(float deltaSeconds)
    {
        if (IsPlaying)
        {
            Session.Reload();
            Session.Progress(deltaSeconds);
        }
    }

    /// <summary>Called every frame: a run that is not paused advances; an editing session lets assets that changed on disk reload.</summary>
    public void Update(float deltaSeconds)
    {
        ApplyPendingStop();
        TakeReimport();

        // The reloader imports what changed, on this thread; an import job imports on its own. Never both: while the job holds the gate the reloader waits (what it noticed is kept for later).
        if (ImportGate.TryEnter())
        {
            try
            {
                ReloadReport? report = Session.Reload();
                if (report is { Any: true })
                {
                    _behavioursStale |= report.Modules.Count > 0;
                    NotifyAssetsChanged();   // files changed: what the pickers and the browser list is looked at again
                }
                else if (report is { Changes: > 0 })
                {
                    ListingVersion++;
                }
            }
            finally
            {
                ImportGate.Exit();
            }
        }

        AutoImport.Update();
        _navigationBaker?.Update();
        ApplyPrefabUpdatesToAllWorlds();
        RefreshBehaviours();

        if (IsPlaying && !IsPaused)
        {
            Session.Progress(deltaSeconds);
            ApplyPendingStop(); // a stop that was asked for while the game was stopped in the debugger
        }
        else if (!IsPlaying)
        {
            // Editing: the transform system keeps WorldTransform up to date for picking and the gizmo, what is attached to a joint is put on it, and nothing else runs.
            World.Progress(0f);
            PlaceAttachments();
            EffectPreview.Update(deltaSeconds);   // after the transforms: the system reads where the emitters are
        }
    }

    private (World World, AttachmentSystem System)? _attachments;

    // Nothing is animated while editing: the joints are where they are at rest, which is how the viewport draws the models.
    private void PlaceAttachments()
    {
        World world = World;
        if (_attachments is not { } current || !ReferenceEquals(current.World, world))
        {
            _attachments?.System.Dispose();
            _attachments = current = (world, new AttachmentSystem(world, Session.Models));
        }

        current.System.Update();
    }

    private bool _behavioursStale;

    /// <summary>
    /// While editing, makes the behaviour components of the open world match their scripts (a property added in the script shows in the inspector, one that the script dropped is gone) when a scene was read
    /// or a script changed. A game that runs does this itself.
    /// </summary>
    private void RefreshBehaviours()
    {
        if (!_behavioursStale || IsPlaying)
        {
            return;
        }

        _behavioursStale = false;
        Session.RefreshBehaviours();
        if (ActiveStage is { } stage)
        {
            Session.BehaviourModules.Refresh(stage.Stage.World);
        }

        _behavioursStale = false;   // the refresh itself defines components
    }

    // ---- Edits: each is a command, so each can be undone ----

    private Entity EffectiveParent(Entity parent) => ActiveStage is { } stage && parent.IsNull ? stage.Stage.Root : parent;

    /// <summary>A name that no sibling under <paramref name="parent"/> has: <paramref name="baseName"/>, then "baseName 2", "baseName 3".</summary>
    public string UniqueName(string baseName, Entity parent = default) => World.UniqueName(baseName, EffectiveParent(parent));

    private Entity Make(string name, Entity parent, Double3 at, Action<Entity>? configure = null)
    {
        Entity entity = World.CreateEntity(name: null);
        if (!parent.IsNull)
        {
            World.SetParent(entity, parent);
        }

        World.SetName(entity, name);
        World.Set(entity, Transform.At(at));
        configure?.Invoke(entity);
        return entity;
    }

    private Entity Create(string commandName, string name, Entity parent, Double3 at, Action<Entity>? configure = null)
    {
        Entity under = EffectiveParent(parent);
        string unique = World.UniqueName(name, under);
        var command = new CreateEntityCommand(WorldRef, commandName, () => Make(unique, under, at, configure));
        History.Execute(command);
        History.Seal();
        Selection = command.Entity;
        return command.Entity;
    }

    public Entity CreateEmpty(Entity parent = default, Double3 at = default) => Create("Create Empty", "Empty", parent, at);

    public Entity CreatePointLight(Entity parent = default, Double3 at = default) =>
        Create("Create Point Light", "Point Light", parent, at, e => World.Set(e, Light.Point(Vector3.One, 80f, 12f)));

    /// <summary>A spot light that shines down, from 3 metres up when <paramref name="at"/> does not say where.</summary>
    public Entity CreateSpotLight(Entity parent = default, Double3 at = default) =>
        Create("Create Spot Light", "Spot Light", parent, at, e =>
        {
            World.Set(e, new Transform(at == default ? new Double3(0, 3, 0) : at, Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f), Vector3.One));
            World.Set(e, Light.Spot(Vector3.One, 400f, MathF.PI / 9f, MathF.PI / 6f, 12f, castsShadows: true));
        });

    public Entity CreateSun(Entity parent = default) =>
        Create("Create Sun", "Sun", parent, default, e => ScenePresets.Sun(World, e));

    /// <summary>A <see cref="SkyEnvironment"/>: the atmosphere, lit by the sun of the scene. Selected, as one step.</summary>
    public Entity CreateSky(Entity parent = default) =>
        Create("Create Sky", "Sky", parent, default, e => ScenePresets.Sky(World, e));

    /// <summary>A <see cref="Fog"/>: a mist near the ground, and the haze of the air. Selected, as one step.</summary>
    public Entity CreateFog(Entity parent = default) =>
        Create("Create Fog", "Fog", parent, default, e => ScenePresets.Fog(World, e));

    public Entity CreateCamera(Entity parent = default, Double3 at = default) =>
        Create("Create Camera", "Camera", parent, at == default ? new Double3(0, 2, 6) : at, e => ScenePresets.Camera(World, e));

    /// <summary>
    /// An entity with the physics components of <paramref name="preset"/> (a <see cref="Weft.Physics.Collider"/>, and a <see cref="Weft.Physics.Rigidbody"/> for the ones that move), at <paramref name="at"/>, selected, as
    /// one step. A body that moves has no model to see: it is outlined in the viewport while it is selected.
    /// </summary>
    public Entity CreatePhysics(PhysicsPreset preset, Entity parent = default, Double3 at = default) =>
        Create("Create " + PhysicsPresets.LabelOf(preset), PhysicsPresets.LabelOf(preset), parent, at, e =>
        {
            World.Set(e, PhysicsPresets.ColliderOf(preset));
            if (PhysicsPresets.HasRigidbody(preset))
            {
                World.Set(e, Weft.Physics.Rigidbody.Default);
            }

            if (PhysicsPresets.HasForceZone(preset))
            {
                World.Set(e, Weft.Physics.ForceZone.Default);
            }
        });

    /// <summary>
    /// An entity with a <see cref="Weft.Navigation.NavMeshVolume"/> (20 by 10 by 20 metres, the usual agent) at <paramref name="at"/>, selected, as one step. Fit it to the ground in the inspector, then bake it.
    /// </summary>
    public Entity CreateNavigationVolume(Entity parent = default, Double3 at = default) =>
        Create("Create Navigation volume", "Navigation volume", parent, at, e => World.Set(e, Weft.Navigation.NavMeshVolume.Default));

    /// <summary>An entity with a <see cref="Weft.Navigation.NavArea"/> (a 4 metre cut) at <paramref name="at"/>, selected, as one step.</summary>
    public Entity CreateNavigationArea(Entity parent = default, Double3 at = default) =>
        Create("Create Navigation area", "Navigation area", parent, at, e => World.Set(e, Weft.Navigation.NavArea.Default));

    /// <summary>An entity with a <see cref="Weft.Navigation.NavObstacle"/> (a cylinder of 0.5 metres radius and 2 high) at <paramref name="at"/>, selected, as one step.</summary>
    public Entity CreateNavigationObstacle(Entity parent = default, Double3 at = default) =>
        Create("Create Navigation obstacle", "Navigation obstacle", parent, at, e => World.Set(e, Weft.Navigation.NavObstacle.Default));

    /// <summary>
    /// An entity with a <see cref="Weft.Navigation.NavLink"/> at <paramref name="at"/>, selected, and a child <i>Link end</i> 3 metres in front of it that the link leads to, as one step: both ends are moved in the viewport like
    /// any other entity.
    /// </summary>
    public Entity CreateNavigationLink(Entity parent = default, Double3 at = default) =>
        Create("Create Navigation link", "Navigation link", parent, at, e =>
        {
            Entity end = Make("Link end", e, (Double3)Weft.Navigation.NavLink.DefaultEnd);
            World.Set(e, Weft.Navigation.NavLink.Default with { Target = end });
        });

    /// <summary>The first particle effect (<c>.wfx</c> file) selected in the Assets panel, or null: what Create, Effects, Particle emitter plays.</summary>
    public string? SelectedEffectAsset => _browser?.Selected.FirstOrDefault(static path => AssetFormats.Effect.Matches(path));

    /// <summary>
    /// An entity with a <see cref="Weft.Rendering.ParticleEmitter"/> at <paramref name="at"/>, selected, as one step. With <paramref name="effectPath"/> (a <c>.wfx</c> file as a virtual path) it plays that effect and is named
    /// after the file; without, or when the file is not an effect that exists, it has none yet (pick one in the Inspector).
    /// </summary>
    public Entity CreateEffectEmitter(string? effectPath = null, Entity parent = default, Double3 at = default)
    {
        uint id = 0;
        string name = "Particle emitter";
        if (effectPath is not null && AssetFormats.Effect.Matches(effectPath) && Session.Files is { } files && files.FileExists(Session.World.Assets?.ResolvePath(effectPath) ?? effectPath))
        {
            id = Session.Effects.Load(effectPath);
            name = VfsPath.FileName(effectPath) is { } file ? Path.GetFileNameWithoutExtension(file) : name;
        }

        return Create("Create " + name, name, parent, at, e => World.Set(e, new Weft.Rendering.ParticleEmitter { Effect = id }));
    }

    /// <summary>The first UI document (<c>.html</c> file) selected in the Assets panel, or null: what Create, UI panel shows.</summary>
    public string? SelectedUiDocument => _browser?.Selected.FirstOrDefault(static path => AssetFormats.Html.Matches(path));

    /// <summary>
    /// An entity with a <see cref="Weft.UI.UiPanel"/> at <paramref name="at"/>, selected, as one step. With <paramref name="documentPath"/> (an <c>.html</c> file as a virtual path) it shows that document and is
    /// named after the file; without, or when there is no such file, it shows none yet (pick one in the Inspector).
    /// </summary>
    public Entity CreateUiPanel(string? documentPath = null, Entity parent = default, Double3 at = default)
    {
        uint id = 0;
        string name = "UI panel";
        if (documentPath is not null && AssetFormats.Html.Matches(documentPath) && Session.Files is { } files && files.FileExists(Session.World.Assets?.ResolvePath(documentPath) ?? documentPath))
        {
            id = Session.Ui.LoadPanel(documentPath);
            name = VfsPath.FileName(documentPath) is { } file ? Path.GetFileNameWithoutExtension(file) : name;
        }

        return Create("Create " + name, name, parent, at, e => World.Set(e, new Weft.UI.UiPanel
        {
            Document = id,
            Width = 512,
            Height = 256,
            PixelsPerMeter = 256f,
            Interactive = true,
            Reach = 3f,
        }));
    }

    /// <summary>
    /// Makes a terrain next to the open scene (in <c>res://</c> when the scene has no file yet): a <c>.wter</c> document and its flat heightmap, under a name no file has yet (<c>Terrain.wter</c>, <c>Terrain 2.wter</c>),
    /// then an entity (<c>Ground</c>, <c>Ground 2</c>: not named like the component) with a <see cref="Weft.Rendering.Terrain"/> that uses it, selected. The two files are written at once (not an undo step: files are not); the entity is one.
    /// </summary>
    /// <returns>The entity, or none when the files could not be written (the log says why).</returns>
    public Entity CreateTerrain(Entity parent = default, Double3 at = default)
    {
        if (Session.Files is not { } files)
        {
            return default;
        }

        string folder = ScenePath is { } scene && VfsPath.ParentOf(scene) is { } parentFolder ? parentFolder : "res://";
        string target = "";
        string name = "Terrain";
        try
        {
            for (int n = 1; n < 1000; n++)
            {
                name = n == 1 ? "Terrain" : $"Terrain {n}";
                target = VfsPath.Combine(folder, name + AssetFormats.Terrain.Extension);
                if (!files.FileExists(target) && !files.FileExists(Weft.Content.Terrain.TerrainMaps.HeightsOf(target)))
                {
                    break;
                }
            }

            AssetTemplates.Find("terrain")!.Write(new TemplateContext(this), target, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ContentException or ArgumentException or InvalidOperationException)
        {
            Log.Error("Editor", $"Could not make the terrain {target}: {e.Message}");
            return default;
        }

        NoteWritten(target, Weft.Content.Terrain.TerrainMaps.HeightsOf(target));
        uint id = Session.Terrain.Load(target);

        return Create("Create " + name, name, parent, at, e => World.Set(e, new Weft.Rendering.Terrain { Asset = id }));
    }

    /// <summary>An entity that draws the model file at <paramref name="path"/> (a virtual path), at <paramref name="at"/>.</summary>
    public Entity CreateModel(string path, Double3 at, Entity parent = default)
    {
        uint id = Session.Models.Load(path);
        string name = UniqueName(VfsPath.FileName(path) is { } file ? Path.GetFileNameWithoutExtension(file) : "Model", parent);
        return Create("Add " + name, name, parent, at, e => World.Set(e, new ModelRenderer { Model = id }));
    }

    /// <summary>
    /// Duplicates <paramref name="entity"/> with its branch next to it (see <see cref="Duplicate(IReadOnlyList{Entity})"/>), and selects the copy. Returns the copy, or none when nothing was duplicated
    /// (the entity is gone, or the editor is playing).
    /// </summary>
    public Entity Duplicate(Entity entity) => Duplicate([entity]) is [var copy, ..] ? copy : default;

    /// <summary>
    /// Duplicates <paramref name="entities"/> as one step ("Duplicate Cube", "Duplicate 3 entities"): each top-level one is cloned with its branch under the same parent, and the copies become the selection.
    /// An entity under another one of the list is carried by that one. What a component of a copy names among the originals it names among the copies, and any other entity it names it keeps, unlike a paste,
    /// which drops what points outside. Nothing happens while playing.
    /// </summary>
    public IReadOnlyList<Entity> Duplicate(IReadOnlyList<Entity> entities)
    {
        IReadOnlyList<Entity> top = Editing.Selection.TopLevelOf(World, entities);
        if (ActiveStage is { } stage)
        {
            top = [.. top.Where(e => e != stage.Stage.Root)];
        }

        if (top.Count == 0 || IsPlaying)
        {
            return [];
        }

        string name = top.Count == 1 ? "Duplicate " + (World.GetName(top[0]) ?? "entity") : $"Duplicate {top.Count} entities";
        var command = new CreateEntitiesCommand(WorldRef, name, () => World.Clone(top));
        History.Execute(command);
        History.Seal();
        Selected.Set(command.Entities);
        return command.Entities;
    }

    // ---- The clipboard: scene text, so a paste works across projects and editor instances ----

    /// <summary>
    /// Puts the selected entities (the top-level ones, each with its branch) on <paramref name="clipboard"/> as scene text. Works while playing (it copies the running state). Returns how many trees were
    /// copied: 0 when nothing is selected, or the text is too long to paste back (said on the console).
    /// </summary>
    public int Copy(IClipboard clipboard)
    {
        IReadOnlyList<Entity> top = Selected.TopLevel();
        if (top.Count == 0)
        {
            return 0;
        }

        string text;
        try
        {
            text = ClipboardScene.Copy(World, top);
        }
        catch (ContentException e)
        {
            Log.Warn("Editor", $"Nothing copied: {e.Message}");
            return 0;
        }

        if (text.Length > ClipboardScene.MaxLength)
        {
            Log.Warn("Editor", $"Nothing copied: the scene text of the selection is longer than {ClipboardScene.MaxLength / (1024 * 1024)} MB");
            return 0;
        }

        clipboard.SetText(text);
        return top.Count;
    }

    /// <summary>Copies the selection (<see cref="Copy"/>) and deletes it as one step. Nothing happens while playing, or when nothing was copied. Returns how many trees were cut.</summary>
    public int Cut(IClipboard clipboard)
    {
        if (IsPlaying)
        {
            return 0;
        }

        int copied = Copy(clipboard);
        if (copied > 0)
        {
            Delete(Selected.TopLevel());
        }

        return copied;
    }

    /// <summary>
    /// Makes the entities of the scene text on <paramref name="clipboard"/> as one step ("Paste Cube", "Paste 3 entities") and selects them. They go next to the active entity (under its parent; the
    /// root with no selection), or under <paramref name="parent"/> when one is given (<c>default</c> is the root). Names that a sibling has are made unique ("Cube 2"); entity references among the pasted
    /// entities are kept and the ones to anything else are empty; assets are found again by their path and UID. Text that is not a scene changes nothing and says why on the console. Nothing happens
    /// while playing. Returns the new top-level entities.
    /// </summary>
    public IReadOnlyList<Entity> Paste(IClipboard clipboard, Entity? parent = null)
    {
        if (IsPlaying)
        {
            return [];
        }

        if (!ClipboardScene.TryRead(clipboard.GetText(), out XmlNode scene, out string problem))
        {
            Log.Warn("Editor", $"Nothing pasted: {problem}");
            return [];
        }

        List<XmlNode> tops = [.. scene.Children.Where(node => node.Name == "Entity")];
        if (tops.Count == 0)
        {
            Log.Warn("Editor", "Nothing pasted: the scene on the clipboard has no entities");
            return [];
        }

        Entity under = parent ?? (Selected.Active is { } active ? World.GetParent(active) : default);
        if (!under.IsNull && !World.IsAlive(under))
        {
            under = default;
        }

        under = EffectiveParent(under);

        string name = tops.Count == 1 ? "Paste " + (tops[0].Attribute("name") ?? "entity") : $"Paste {tops.Count} entities";
        // The loader gives each pasted root a name that is free among the siblings that were there and the roots before it.
        var command = new CreateEntitiesCommand(WorldRef, name, () => ClipboardScene.RootsOf(World, World.LoadScene(scene, under), under));
        try
        {
            History.Execute(command);
        }
        catch (FormatException e)
        {
            Log.Warn("Editor", $"Nothing pasted: {e.Message}");
            return [];
        }

        History.Seal();
        Selected.Set(command.Entities);
        return command.Entities;
    }

    /// <summary>
    /// Makes one entity per model file, each at its position, as one step ("Add car", "Add 3 models"), and selects them. A model that does not load is left out with a message on the console. Nothing
    /// happens while playing. Returns the new entities.
    /// </summary>
    public IReadOnlyList<Entity> CreateModels(IReadOnlyList<(string Path, Double3 At)> models)
    {
        if (IsPlaying)
        {
            return [];
        }

        var loaded = new List<(uint Id, string Name, Double3 At)>();
        foreach ((string path, Double3 at) in models)
        {
            try
            {
                loaded.Add((Session.Models.Load(path), VfsPath.FileName(path) is { } file ? Path.GetFileNameWithoutExtension(file) : "Model", at));
            }
            catch (Exception e) when (e is ContentException or IOException)
            {
                Log.Error("Editor", $"{path} could not be loaded: {e.Message}");
            }
        }

        if (loaded.Count == 0)
        {
            return [];
        }

        Entity under = EffectiveParent(default);
        string name = loaded.Count == 1 ? "Add " + loaded[0].Name : $"Add {loaded.Count} models";
        var command = new CreateEntitiesCommand(WorldRef, name, () => [.. loaded.Select(m => Make(World.UniqueName(m.Name, under), under, m.At, e => World.Set(e, new ModelRenderer { Model = m.Id })))]);
        History.Execute(command);
        History.Seal();
        Selected.Set(command.Entities);
        return command.Entities;
    }

    /// <summary>
    /// Instantiates the prefab at <paramref name="path"/> under <paramref name="parent"/> (or the stage root in prefab mode) as one undoable step, optionally moving it to <paramref name="at"/>.
    /// </summary>
    public bool TryInstantiatePrefab(string path, Entity parent, Double3? at, out Entity created, out string? error)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        created = default;
        if (IsPlaying)
        {
            error = "Stop the game before instantiating a prefab.";
            return false;
        }

        Entity under = EffectiveParent(parent);
        try
        {
            if (at is { } position)
            {
                string label = "Instantiate " + VfsPath.FileName(path);
                var cmd = new CreateEntitiesCommand(WorldRef, label, () =>
                {
                    Entity e = World.Instantiate(path, under);
                    if (World.TryGet(e, out Transform t))
                    {
                        t.Position = position;
                        World.Set(e, t);
                    }
                    else
                    {
                        World.Set(e, Transform.At(position));
                    }

                    return [e];
                });
                History.Execute(cmd);
                History.Seal();
                created = cmd.Entities[0];
            }
            else
            {
                InstantiatePrefabCommand cmd = PrefabCommands.Instantiate(WorldRef, path, under);
                History.Execute(cmd);
                History.Seal();
                created = cmd.Instance;
            }

            Selected.Set(created);
            error = null;
            return true;
        }
        catch (Exception e) when (IsFileProblem(e) || e is InvalidOperationException)
        {
            Log.Error("Editor", $"Could not instantiate {path}: {e.Message}");
            error = $"The prefab {path} could not be instantiated:\n{e.Message}";
            return false;
        }
    }

    /// <summary>Updates instances in the scene and every open prefab stage when their source prefab changed.</summary>
    internal void ApplyPrefabUpdatesToAllWorlds()
    {
        if (SceneWorld.HasPendingPrefabUpdates)
        {
            SceneWorld.ApplyPrefabUpdates();
        }

        foreach (PrefabStageEntry stage in _stages)
        {
            if (stage.Stage.World.HasPendingPrefabUpdates)
            {
                stage.Stage.World.ApplyPrefabUpdates();
            }
        }
    }

    /// <summary>Saves <paramref name="root"/> as a prefab at <paramref name="path"/> and turns it into an instance of that prefab as one undoable step.</summary>
    public bool TryCreatePrefab(Entity root, string path, out string? error)
    {
        path = (path ?? "").Trim();
        if (path.Length == 0)
        {
            error = "Enter a path for the prefab.";
            return false;
        }

        if (ActiveStage is { } stage && root == stage.Stage.Root)
        {
            error = "The root of a prefab being edited cannot be turned into a prefab instance.";
            return false;
        }

        if (IsPlaying)
        {
            error = "Stop the game before creating a prefab.";
            return false;
        }

        if (!AssetFormats.Prefab.Matches(path))
        {
            path += AssetFormats.Prefab.Extension;
        }

        try
        {
            History.Execute(PrefabCommands.CreatePrefab(WorldRef, root, path));
            History.Seal();
            NotifyAssetsChanged();
            error = null;
            return true;
        }
        catch (Exception e) when (IsFileProblem(e) || e is InvalidOperationException || e is ArgumentException)
        {
            Log.Error("Editor", $"Could not create prefab {path}: {e.Message}");
            error = $"The prefab could not be created at {path}:\n{e.Message}";
            return false;
        }
    }

    /// <summary>Breaks the prefab link of the instance at <paramref name="root"/> as one undoable step.</summary>
    public bool TryUnpackPrefab(Entity root, bool completely, out PrefabLinkReport? report, out string? error)
    {
        report = null;
        if (IsPlaying)
        {
            error = "Stop the game before unpacking a prefab.";
            return false;
        }

        try
        {
            UnpackPrefabCommand command = PrefabCommands.BreakLink(WorldRef, root, completely);
            History.Execute(command);
            History.Seal();
            report = command.Report;
            error = null;
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            Log.Error("Editor", $"Could not unpack prefab: {e.Message}");
            error = e.Message;
            return false;
        }
    }

    public void Delete(Entity entity) => Delete([entity]);

    /// <summary>
    /// Deletes <paramref name="entities"/> with their branches as one step ("Delete 3 entities"; a single one is "Delete Cube"). An entity whose ancestor is in the list goes with that ancestor, once. What
    /// was deleted leaves the selection.
    /// </summary>
    public void Delete(IReadOnlyList<Entity> entities)
    {
        IReadOnlyList<Entity> top = Editing.Selection.TopLevelOf(World, entities);
        if (ActiveStage is { } stage)
        {
            top = [.. top.Where(e => e != stage.Stage.Root)];
        }

        if (top.Count == 0)
        {
            return;
        }

        foreach (Entity root in top)
        {
            foreach (Entity gone in World.Subtree(root))
            {
                Selected.Remove(gone);
            }
        }

        if (top.Count == 1)
        {
            History.Execute(new DestroyEntityCommand(WorldRef, top[0]));
        }
        else
        {
            History.Execute(new CompositeCommand($"Delete {top.Count} entities", [.. top.Select(e => new DestroyEntityCommand(WorldRef, e))]));
        }

        History.Seal();
    }

    public bool Rename(Entity entity, string name)
    {
        if (name.Length == 0 || name == World.GetName(entity) || !RenameCommand.IsFree(World, entity, name))
        {
            return false;
        }

        History.Execute(new RenameCommand(WorldRef, entity, name));
        History.Seal();
        return true;
    }

    public bool Reparent(Entity entity, Entity parent) => Reparent([entity], parent);

    /// <summary>
    /// Makes <paramref name="entities"/> children of <paramref name="parent"/> (none: roots), after its other children, as one step. An entity under another one of the list moves with it, an entity that
    /// cannot go there (under itself) or is there already is left out; false when none moves. Names that a sibling under the new parent has (or that another moved entity just took) are made unique in the same step.
    /// </summary>
    public bool Reparent(IReadOnlyList<Entity> entities, Entity parent) =>
        Move([.. entities.Where(entity => World.GetParent(entity) != parent)], parent, default, out _);

    /// <summary>
    /// Whether <paramref name="entities"/> may be put under <paramref name="parent"/> (none: roots) before its child <paramref name="before"/> (none: last), as <see cref="Move"/> does it. When not,
    /// <paramref name="refusal"/> is the reason for the person who asked when there is one (nothing to say when the entities are there already).
    /// </summary>
    public bool CanMove(IEnumerable<Entity> entities, Entity parent, Entity before, out string? refusal)
    {
        refusal = null;
        if (IsPlaying || (ActiveStage is not null && parent.IsNull))
        {
            return false;
        }

        return SiblingMoves.Plan(World, WithoutStageRoot(entities), parent, before, out refusal) is not null;
    }

    private IEnumerable<Entity> WithoutStageRoot(IEnumerable<Entity> entities) =>
        ActiveStage is { } stage ? entities.Where(entity => entity != stage.Stage.Root) : entities;

    /// <summary>
    /// Puts <paramref name="entities"/> (an entity under another one of the list goes with it) under <paramref name="parent"/> (none: roots), before its child <paramref name="before"/> (none: after the last),
    /// in the order the hierarchy lists them, as one step. Entities that change parents keep their place in the world, and a name that a sibling under the new parent has is made unique in the same step.
    /// False when nothing moves; <paramref name="refusal"/> says why when the move is refused.
    /// </summary>
    public bool Move(IReadOnlyList<Entity> entities, Entity parent, Entity before, out string? refusal)
    {
        refusal = null;
        if (IsPlaying || (ActiveStage is not null && parent.IsNull) || SiblingMoves.Plan(World, WithoutStageRoot(entities), parent, before, out refusal) is not { } plan)
        {
            return false;
        }

        // What hangs from a joint goes to the same joint of the other character, held as it was.
        List<IEditCommand> steps = StepsOf(plan, parent, entity => !(World.Has<Attachment>(entity) && !parent.IsNull && World.Has<ModelRenderer>(parent)));
        string label = plan.Moved.Count == 1 ? "Move " + (World.GetName(plan.Moved[0]) ?? "entity") : $"Move {plan.Moved.Count} entities";
        History.Execute(new CompositeCommand(label, steps));
        History.Seal();
        return true;
    }

    /// <summary>
    /// Hangs <paramref name="entities"/> from a joint or a socket of the model on <paramref name="character"/> (its place in <see cref="ModelLibrary.JointsOf"/>), as one step: they become its children, get an <see cref="Attachment"/>, and
    /// their <see cref="Transform"/> is put at the joint, with the size they had. They are selected. False when nothing was done; <paramref name="refusal"/> says why when it cannot be.
    /// </summary>
    public bool Attach(IReadOnlyList<Entity> entities, Entity character, int joint, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(entities);
        refusal = null;
        List<Entity> attached = [.. WithoutStageRoot(entities).Where(World.IsAlive)];
        if (IsPlaying || attached.Count == 0 || !World.TryGet(character, out ModelRenderer renderer) || joint < 0 || joint >= Session.Models.JointsOf(renderer.Model).Count)
        {
            return false;
        }

        var steps = new List<IEditCommand>();
        if (attached.Exists(entity => World.GetParent(entity) != character))
        {
            if (SiblingMoves.Plan(World, attached, character, default, out refusal) is not { } plan)
            {
                return false;
            }

            steps.AddRange(StepsOf(plan, character, static _ => false));
        }

        string name = Session.Models.JointsOf(renderer.Model)[joint].Name;
        ComponentInfo info = TypeRegistry.GetComponent<Attachment>();
        Entity id = World.RegisterComponent(info);
        byte[] value = BitConverter.GetBytes(Session.Models.Joints.IdOf(name));
        string label = $"Attach {(attached.Count == 1 ? World.GetName(attached[0]) ?? "entity" : $"{attached.Count} entities")} to {name}";
        steps.AddRange(attached.Where(entity => !World.Has(entity, id)).Select(entity => new AddComponentCommand(WorldRef, entity, id, value)));
        if (FieldEditCommands.SetRegions(WorldRef, [.. attached.Where(entity => World.Has(entity, id))], id, [(0, value)], label) is { } change)
        {
            steps.Add(change);
        }

        foreach (Entity entity in attached.Where(World.Has<Transform>))
        {
            Transform held = Transform.Identity with { Scale = World.Get<Transform>(entity).Scale };
            byte[] bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<Transform>(in held)).ToArray();
            if (FieldEditCommands.SetRegions(WorldRef, [entity], World.Component<Transform>(), [(0, bytes)], label) is { } place)
            {
                steps.Add(place);
            }
        }

        if (steps.Count == 0)
        {
            return false;
        }

        History.Execute(new CompositeCommand(label, steps));
        History.Seal();
        Selected.Set(attached, attached[^1]);
        return true;
    }

    private List<IEditCommand> StepsOf(SiblingMove plan, Entity parent, Func<Entity, bool> keepsPlace)
    {
        List<Entity> reparented = [.. plan.Reparented(World)];
        var steps = new List<IEditCommand>();

        // What is taken out of a parent forgets its place there: the order the parents had is remembered, to be put back by an undo.
        foreach (Entity from in reparented.Select(World.GetParent).Distinct())
        {
            steps.Add(new ChildOrderCommand(WorldRef, from, null, "Order"));
        }

        IEnumerable<Entity> siblings = parent.IsNull ? World.Roots() : World.Children(parent);
        HashSet<string?> taken = [.. siblings.Select(World.GetName)];
        foreach (Entity entity in reparented)
        {
            // A name that a sibling under the new parent already has is made unique first.
            string? name = World.GetName(entity);
            if (name is not null && taken.Contains(name))
            {
                int n = 2;
                while (taken.Contains($"{name} {n}"))
                {
                    n++;
                }

                steps.Add(new RenameCommand(WorldRef, entity, $"{name} {n}"));
                name = $"{name} {n}";
            }

            taken.Add(name);
            steps.Add(new ReparentCommand(WorldRef, entity, parent, keepsPlace(entity)));
        }

        steps.Add(new ChildOrderCommand(WorldRef, parent, plan.Order, "Order"));
        return steps;
    }

    /// <summary>
    /// Moves the selected entities one place up (<paramref name="delta"/> -1) or down (1) among their siblings, as one step: each goes past the sibling beside it that is not moving, and the ones at the end stay.
    /// False when nothing moves; <paramref name="refusal"/> says why when the order is refused.
    /// </summary>
    public bool MoveSelection(int delta, out string? refusal)
    {
        refusal = null;
        if (IsPlaying)
        {
            return false;
        }

        List<(Entity Parent, List<Entity> Order)> plans = SiblingMoves.PlanStep(World, WithoutStageRoot(Selected.TopLevel()), delta, out refusal);
        if (plans.Count == 0)
        {
            return false;
        }

        List<IEditCommand> steps = [.. plans.Select(p => (IEditCommand)new ChildOrderCommand(WorldRef, p.Parent, p.Order, "Order"))];
        int count = Selected.TopLevel().Count;
        History.Execute(new CompositeCommand(count == 1 ? "Move " + (World.GetName(Selected.TopLevel()[0]) ?? "entity") + (delta < 0 ? " up" : " down") : $"Move {count} entities {(delta < 0 ? "up" : "down")}", steps));
        History.Seal();
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        EndClients();
        _navigationBaker?.Dispose();
        ExitPrefabMode();
        ReleaseCatalog();
        var inUse = new List<Task>();
        if (_externalFiles is { IsCompleted: false } exporting)
        {
            inUse.Add(exporting);   // an export that could not be stopped in time (see KeepFilesUntil)
        }

        if (Job is { } job)
        {
            // The worker uses the project's files: it is stopped (at its next file or its next chunk of a big one) and waited for before the session goes. One thing it cannot be stopped in is a texture
            // compression, so the wait is bounded, and what the worker reads is not closed under it: the session ends without its packages and packs (the files), which are closed when the worker has ended. The
            // worker still holds the folder's gate (see ImportGate.ForFolder) until then, so nothing else imports in that folder meanwhile.
            job.Cancel();
            if (!job.Wait(DisposeWait))
            {
                Log.Warn("Editor", "The import is still working on a file that cannot be interrupted: the project is closed, and its files are closed when the import ends.");
                inUse.Add(job.Completion);
            }
        }

        if (inUse.Count > 0)
        {
            FilesReleased = Session.DisposeAfter(Task.WhenAll(inUse));
            return;
        }

        Session.Dispose();
        FilesReleased = Task.CompletedTask;
    }

    private Task? _externalFiles;

    /// <summary>
    /// Says that a worker of another part of the editor (an export that did not stop in time when its window was closed with the project) still reads this project's files until <paramref name="task"/> ends: the project's
    /// <see cref="Dispose"/> then closes its files only after it, like it does for an import that cannot be stopped. Called before the project is disposed.
    /// </summary>
    /// <param name="task">The worker's task; null or ended already: nothing is kept.</param>
    internal void KeepFilesUntil(Task? task) => _externalFiles = task;

    /// <summary>How long <see cref="Dispose"/> waits for an import that was told to stop, before it lets the import finish on its own (a test shortens it).</summary>
    internal TimeSpan DisposeWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>After <see cref="Dispose"/>: ends when the project's files were closed, which is later than the disposal while an import that cannot be stopped is still reading them; null before it.</summary>
    internal Task? FilesReleased { get; private set; }
}

/// <summary>How a re-import of one asset ended.</summary>
/// <param name="Path">The asset (a virtual path).</param>
/// <param name="Success">It was imported.</param>
/// <param name="Message">What to tell the person: the asset was imported again, or the importer's own reason it was not (the artifact the asset had stays).</param>
/// <param name="Number">1 for the first re-import of the project, 2 for the next, and so on: whoever looks at the outcome knows whether it is a new one.</param>
/// <param name="Elapsed">How long it took.</param>
public sealed record ReimportOutcome(string Path, bool Success, string Message, int Number, TimeSpan Elapsed);
