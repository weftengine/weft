using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core;
using Weft.Core.Diagnostics;
using Weft.Core.Graphics;
using Weft.Content.Import;
using Weft.Content.Localization;
using Weft.Content.Packages;
using Weft.Content.Packs;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Rendering.Shaders;
using Weft.Ecs;
using Weft.Audio;
using Weft.Network;
using Weft.Network.Replication;
using Weft.Input;
using Weft.Navigation;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;
using Weft.UI;
using Weft.Steam;
using Weft.Graphics.Shaders;
using Weft.Scripting;
using Weft.Scripting.Debugging;
using Weft.Scripting.Debugging.Dap;

namespace Weft.Host;

/// <summary>A script running in a world: the entry script has been executed and its callbacks are registered; the loops step it frame by frame.</summary>
public sealed partial class ScriptSession : IDisposable
{
    private readonly LuauVm _vm;

    internal LuauVm Vm => _vm; // for the tests


    // What the scripts of a game and its mods may take together: each mod has a limit of its own, but one operation may go far past it (a string of a gigabyte), and running the machine out of memory ends the process.
    private const long ScriptMemoryLimit = 4L * 1024 * 1024 * 1024;
    private readonly IDisposable? _owned;

    /// <summary>Makes sure the libraries scripts see are registered: they register from their assemblies' module initializers, at startup under NativeAOT and on first use otherwise.</summary>
    public static void RegisterLibraries() => SessionBootstrap.RegisterLibraries();

    /// <summary>The globals a session gives its scripts, each with its class and what it is for: what the Luau definitions and the reference say of them.</summary>
    public static IReadOnlyList<HostGlobal> Globals => SessionBootstrap.Globals;

    private static void RegisterSceneSupport(World world, VirtualFileSystem files, ModelLibrary models, MaterialLibrary materials, EnvironmentLibrary environments, TextureLibrary textures, EffectLibrary effects, TerrainLibrary terrain, NavigationSystem navigation, UiSystem ui, AssetDatabase assets) =>
        SessionBootstrap.RegisterSceneSupport(world, files, models, materials, environments, textures, effects, terrain, navigation, ui, assets);

    private static void InstallPanels(World world, UiSystem ui, PhysicsWorld physics) =>
        SessionBootstrap.InstallPanels(world, ui, physics);

    private readonly List<World> _editingWorlds = [];
    private bool _disposed;

    /// <summary>
    /// Makes another world for a tool to edit in, next to <see cref="World"/>: the same files, asset database, models and prefab library (so that a model or a prefab has one number in both, and a prefab
    /// saved in one is read by the other), and nothing else of the session. Scripts do not see it (it is not the <c>world</c> global, and no scripts, physics or audio run on it), <see cref="Progress"/>
    /// does not step it (a tool steps it, with <c>Progress(0)</c> to compose transforms), and it is disposed with the session. A tool that is done with it disposes it sooner.
    /// </summary>
    /// <returns>An empty world: <see cref="Editing.PrefabStage.Open"/> fills one with a prefab.</returns>
    /// <exception cref="ObjectDisposedException">The session is disposed.</exception>
    public World CreateEditingWorld()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _editingWorlds.RemoveAll(static world => world.IsDestroyed); // the ones a tool has finished with
        var editing = new World();
        try
        {
            RegisterSceneSupport(editing, World.Files!, Models, Materials, Environments, Textures, Effects, Terrain, Navigation, Ui, World.Assets!);
            Assets.RegisterPhysicsMaterialType(editing);
            editing.Prefabs = World.Prefabs;
        }
        catch
        {
            editing.Dispose();
            throw;
        }

        _editingWorlds.Add(editing);
        return editing;
    }

    private static void InstallPhysicsAssets(World world, PhysicsWorld physics, NavigationSystem navigation, ModelLibrary models, AssetLibrary assets, AnimationSystem animation) =>
        SessionBootstrap.InstallPhysicsAssets(world, physics, navigation, models, assets, animation);

    private static AssetLibrary InstallAssets(LuauVm vm, ContentLoader content, PackageSet? packages = null) =>
        SessionBootstrap.InstallAssets(vm, content, packages);

    /// <summary>Gives a script test the global <c>assets</c> over a folder, read-only.</summary>
    public static void InstallTestAssets(LuauVm vm, string folder) => SessionBootstrap.InstallTestAssets(vm, folder);

    /// <summary>Everything a session can import: models, images and shaders.</summary>
    public static IReadOnlyList<IAssetImporter> Importers { get; } = [.. AssetImporter.Defaults, new ShaderImporter()];

    /// <summary>What a session is made of, filled in one by one while it starts, and ended in one place whether the session ran or did not get that far.</summary>
    private sealed class Parts : IDisposable
    {
        /// <summary>From the start on what the scripts draw and choose to see goes here: the first of them run before the session is made.</summary>
        public Parts()
        {
            DebugDrawLibrary.Target = DebugDraw;
            DebugDrawLibrary.ViewTarget = DebugView;
        }

        public DebugDraw DebugDraw { get; } = new();

        public DebugViewOptions DebugView { get; } = new();

        public World? World;
        public LuauVm? Vm;
        public LuauVm? DeclarationVm;
        public DapServer? DebugServer;
        public BehaviourHost? Behaviours;
        public SettingsStore? Settings;
        public InputActionRouter? Input;
        public ReplicationSystem? Replication;
        public NetSystem? Net;
        public SteamSystem? Steam;
        public UiSystem? Ui;
        public AnimationSystem? Animation;
        public ParticleSystem? Particles;
        public TerrainPhysics? TerrainPhysics;
        public TerrainLibrary? Terrain;
        public EffectLibrary? Effects;
        public ModelLibrary? Models;
        public MaterialLibrary? Materials;
        public EnvironmentLibrary? Environments;
        public TextureLibrary? Textures;
        public LocalizationLibrary? Localization;
        public SaveSystem? Saves;
        public AssetLibrary? Assets;
        public AudioSystem? Audio;
        public NavigationSystem? Navigation;
        public PhysicsWorld? Physics;

        public void Dispose()
        {
            DebugServer?.Dispose();
            Behaviours?.Dispose(); // on_destroy for what is still alive, while the scripts and the world are
            DeclarationVm?.Dispose();
            Vm?.Dispose();
            Settings?.Destroy();
            Input?.Destroy();
            Replication?.Dispose(); // before the network (it says goodbye on its connections) and the world (it has an observer and a query in it)
            Net?.Dispose();
            Steam?.Dispose();
            Ui?.Dispose();      // after the scripts (their elements are handles into it), before RmlUi's files go
            Animation?.Dispose();
            Particles?.Dispose(); // before the world: it holds a query on it
            TerrainPhysics?.Dispose();
            Terrain?.Dispose();
            Effects?.Dispose();
            Models?.Dispose();
            Materials?.Dispose();
            Environments?.Dispose();
            Textures?.Dispose();
            Localization?.Destroy();
            Saves?.Destroy();
            Assets?.Destroy();
            Audio?.Dispose();   // before the world: it holds queries on it
            Navigation?.Dispose(); // before the world and the physics: it holds queries on the first and bakes from the second
            Physics?.Dispose(); // before the world: it has an observer in it
            World?.Dispose();
            if (ReferenceEquals(DebugDrawLibrary.Target, DebugDraw))
            {
                DebugDrawLibrary.Target = null;
                DebugDrawLibrary.ViewTarget = null;
            }
        }
    }

    private readonly Parts _parts;

    private ScriptSession(Parts parts, IDisposable? owned = null)
    {
        _parts = parts;
        _owned = owned;
        World = parts.World!;
        _vm = parts.Vm!;
        Settings = parts.Settings!;
        Ui = parts.Ui!;
        Models = parts.Models!;
        Materials = parts.Materials!;
        Environments = parts.Environments!;
        Textures = parts.Textures!;
        Animation = parts.Animation!;
        Effects = parts.Effects!;
        Terrain = parts.Terrain!;
        Particles = parts.Particles!;
        Assets = parts.Assets!;
        Localization = parts.Localization!;
        Saves = parts.Saves!;
        Input = parts.Input!;
        Physics = parts.Physics!;
        Navigation = parts.Navigation!;
        Audio = parts.Audio!;
        Steam = parts.Steam!;
        Net = parts.Net!;
        Replication = parts.Replication!;
        Behaviours = parts.Behaviours;
        DeclarationVm = parts.DeclarationVm;
        DebugServer = parts.DebugServer;
        parts.TerrainPhysics = _terrainPhysics = new TerrainPhysics(World, Physics, Terrain);
        DebugDraw = parts.DebugDraw;
        DebugView = parts.DebugView;
    }

    /// <summary>
    /// The debug lines and shapes of this frame: scripts add to it (<c>debug_draw</c>), and so does the physics world when its <see cref="PhysicsWorld.DebugDraw"/> is on. The loops draw it with the world and
    /// <see cref="EndFrame"/> clears it.
    /// </summary>
    public DebugDraw DebugDraw { get; }

    /// <summary>What the person at this session chose to see of how the picture is made: the scripts change it (<c>debug_draw.set_view</c>), and so do the dev overlay and the editor's menu. The renderers of the session read it.</summary>
    public DebugViewOptions DebugView { get; }

    /// <summary>
    /// The player's settings, the scripts' <c>settings</c> global: <c>user://settings.xml</c> of a game, in memory for a single script. The engine's keys (window, graphics, audio) are defined, and the
    /// volumes and the input bindings follow them. It is saved a second after a change, and when the session ends.
    /// </summary>
    public SettingsStore Settings { get; }

    /// <summary>
    /// Makes the settings scripts see as <c>settings</c> (the engine owns them: they live until the session ends): the engine's keys defined with the window <paramref name="defaults"/>, the input map's
    /// rebindings kept in them, and the audio volumes following them.
    /// </summary>
    private static SettingsStore InstallSettings(LuauVm vm, SettingsStore settings, InputActionRouter input, AudioSystem audio, EngineSettingDefaults defaults) => SessionBootstrap.InstallSettings(vm, settings, input, audio, defaults);
    public UiSystem Ui { get; }
    private static UiSystem InstallUi(LuauVm vm, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallUi(vm, files, content);
    public ModelLibrary Models { get; }
    public AssetLibrary Assets { get; }
    private static ModelLibrary InstallModels(LuauVm vm, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallModels(vm, files, content);
    public MaterialLibrary Materials { get; }
    private static MaterialLibrary InstallMaterials(LuauVm vm, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallMaterials(vm, files, content);
    public SaveSystem Saves { get; }
    private static SaveSystem InstallSaves(LuauVm vm, VirtualFileSystem files, World world, IReadOnlyList<string>? activeMods = null) => SessionBootstrap.InstallSaves(vm, files, world, activeMods);
    public LocalizationLibrary Localization { get; }
    private static LocalizationLibrary InstallLocalization(LuauVm vm, StringTables tables) => SessionBootstrap.InstallLocalization(vm, tables);
    public AnimationSystem Animation { get; }
    private static AnimationSystem InstallAnimation(LuauVm vm, World world, ModelLibrary models) => SessionBootstrap.InstallAnimation(vm, world, models);
    public EffectLibrary Effects { get; }
    public TerrainLibrary Terrain { get; }
    private readonly TerrainPhysics _terrainPhysics;
    public ParticleSystem Particles { get; }
    private static EffectLibrary InstallEffects(LuauVm vm, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallEffects(vm, files, content);
    private static TerrainLibrary InstallTerrain(LuauVm vm, World world, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallTerrain(vm, world, files, content);
    private static ParticleSystem InstallParticles(World world, EffectLibrary effects) => SessionBootstrap.InstallParticles(world, effects);
    public EnvironmentLibrary Environments { get; }
    private static EnvironmentLibrary InstallEnvironments(LuauVm vm, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallEnvironments(vm, files, content);
    public TextureLibrary Textures { get; }
    private static TextureLibrary InstallTextures(LuauVm vm, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallTextures(vm, files, content);
    public SteamSystem Steam { get; }
    private static SteamSystem InstallSteam(LuauVm vm, SteamOptions options) => SessionBootstrap.InstallSteam(vm, options);
    public NetSystem Net { get; }
    public ReplicationSystem Replication { get; }
    private static ReplicationSystem InstallReplication(LuauVm vm, World world, NetSystem net, string gameVersion) => SessionBootstrap.InstallReplication(vm, world, net, gameVersion);
    public static void ConnectPrediction(World world, ReplicationSystem replication, BehaviourHost behaviours) => SessionBootstrap.ConnectPrediction(world, replication, behaviours);
    private static void JoinOrHost(ReplicationSystem replication, GameStart start) => SessionBootstrap.JoinOrHost(replication, start);
    private static NetSystem InstallNet(LuauVm vm) => SessionBootstrap.InstallNet(vm);
    public AudioSystem Audio { get; }
    private static AudioSystem InstallAudio(LuauVm vm, World world, PhysicsWorld physics, VirtualFileSystem? files, bool realAudio) => SessionBootstrap.InstallAudio(vm, world, physics, files, realAudio);
    public World World { get; }
    public BehaviourHost? Behaviours { get; }
    private static BehaviourHost StartBehaviours(LuauVm vm, World world, PhysicsWorld physics) => SessionBootstrap.StartBehaviours(vm, world, physics);
    public int RefreshBehaviours() => BehaviourModules.Refresh(World);
    public BehaviourModules BehaviourModules => DeclarationVm?.Behaviours ?? _vm.Behaviours;
    internal LuauVm? DeclarationVm { get; }
    public PhysicsWorld Physics { get; }
    private static PhysicsWorld InstallPhysics(LuauVm vm, World world) => SessionBootstrap.InstallPhysics(vm, world);
    public NavigationSystem Navigation { get; }
    private static NavigationSystem InstallNavigation(LuauVm vm, World world, PhysicsWorld physics, VirtualFileSystem files, ContentLoader content) => SessionBootstrap.InstallNavigation(vm, world, physics, files, content);
    public InputActionRouter Input { get; }
    private static InputActionRouter InstallInput(LuauVm vm) => SessionBootstrap.InstallInput(vm);

    /// <summary>The game's files (<c>res://</c>, <c>mod://</c>, the engine's shaders as <c>shaders://</c>), or null for a single script.</summary>
    public VirtualFileSystem? Files { get; private init; }

    /// <summary>The game's <c>game.wgam</c> as it was when the session started, or null for a game without one.</summary>
    public GameManifest? Manifest { get; private init; }

    /// <summary>The scripts the loaded packages run once at start (their manifests' <c>Script</c> entries), at their <c>mod://</c> addresses: not modules, so not behaviours.</summary>
    public IReadOnlyList<string> EntryScripts { get; private init; } = [];

    /// <summary>
    /// The address scripts load a file by: <c>mod://id/x.luau</c> for a file of a package's folder (<c>res://packages/id/x.luau</c> is the same file), the path itself otherwise. Scripts can only load from the
    /// packages, so a behaviour module is named this way.
    /// </summary>
    public string ModulePathOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (Files is not { } files || path.StartsWith("mod://", StringComparison.Ordinal))
        {
            return path;
        }

        foreach (string view in files.ViewsOf(path).Reverse())
        {
            if (view.StartsWith("mod://", StringComparison.Ordinal))
            {
                return view;
            }
        }

        return path;
    }

    /// <summary>
    /// The shaders for this session's renderers. A game's come from its own file system, so that its mods' compiled shaders are found, and when it is watched a change to a shader
    /// file rebuilds the pipelines made from it; a single script gets the engine's shaders next to the program.
    /// </summary>
    public ShaderLibrary CreateShaderLibrary(string? cacheDirectory)
    {
        if (Files is null)
        {
            return ShaderLibrary.Standard(cacheDirectory);
        }

        var library = new ShaderLibrary(Files, new ShaderCompilerOptions { CacheDirectory = cacheDirectory });
        _ = WatchShaders(library);   // for the session's life
        return library;
    }

    /// <summary>
    /// Makes a change to a shader file that the hot reloader reports (<see cref="HotReloader.ShadersChanged"/>) reach <paramref name="library"/> (<see cref="ShaderLibrary.NotifyChanged"/>): the pipelines made from the file are
    /// rebuilt, and so are the materials whose shader it is. This is the one connection, for every renderer of the session: the runtime's library (<see cref="CreateShaderLibrary"/>) and the editor's, which is not made by the
    /// session. A session that is not watched has nothing to connect.
    /// </summary>
    /// <returns>What to dispose to disconnect (a renderer that goes away before the session does).</returns>
    public IDisposable WatchShaders(ShaderLibrary library)
    {
        ArgumentNullException.ThrowIfNull(library);
        HotReloader? reloader = Reloader;
        if (reloader is null)
        {
            return NoWatch.Instance;
        }

        reloader.ShadersChanged += library.NotifyChanged;
        return new ShaderWatch(reloader, library);
    }

    private sealed class NoWatch : IDisposable
    {
        public static readonly NoWatch Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class ShaderWatch(HotReloader reloader, ShaderLibrary library) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                reloader.ShadersChanged -= library.NotifyChanged;
            }
        }
    }

    /// <summary>
    /// Reads the prefab files among <paramref name="paths"/> again and makes the instances in the world follow the ones that changed (<see cref="World.ApplyPrefabUpdates"/>), unless the host
    /// holds updates (<see cref="World.HoldPrefabUpdates"/>: it applies them itself). A file that is not usable keeps the version the world has, and says why in the log.
    /// </summary>
    private static void ReloadPrefabs(World world, IReadOnlyList<string> paths)
    {
        string[] changed = [.. paths.Where(AssetFormats.Prefab.Matches)];
        IReadOnlyList<PrefabReload> results = world.Prefabs.Reload(changed, world.MaxLoadEntities);
        for (int i = 0; i < changed.Length; i++)
        {
            if (results[i].Status == PrefabReloadStatus.Failed)
            {
                Log.Error("HotReload", $"prefab {changed[i]} not reloaded, the old version stays: {results[i].Error}");
            }
            else if (results[i].Status == PrefabReloadStatus.Reloaded)
            {
                Log.Info("HotReload", $"prefab {changed[i]} reloaded");
            }
        }

        if (!world.HoldPrefabUpdates)
        {
            world.ApplyPrefabUpdates();
        }
    }

    /// <summary>Reloads what changed on disk (a game started with watching), or null.</summary>
    public HotReloader? Reloader { get; private init; }

    /// <summary>
    /// The folders of the loaded packages' definitions, as virtual paths (<c>res://data</c>, <c>mod://id/content</c>): the <c>.xml</c> files in them are documents that can name assets, so a tool that looks for
    /// references (<see cref="AssetReferences.Find"/>, <see cref="AssetDatabase.Move"/>) is given them. Empty for a session that loaded no packages.
    /// </summary>
    public IReadOnlyList<string> DefFolders { get; private init; } = [];

    /// <summary>
    /// The schemas the loaded packages declare, which say what types of data assets (<c>.wdat</c>) exist: null before the definitions are loaded or when the session has none. It is the current set (a reload of the
    /// definitions replaces it), so ask again each time.
    /// </summary>
    public Weft.Content.Xml.SchemaSet? Schemas => _vm.Defs?.Schemas;

    /// <summary>Applies the changes to files since the last frame, if the game is being watched. What it reloaded, or null when the game is not watched.</summary>
    public ReloadReport? Reload() => Reloader?.Poll();

    /// <summary>Runs the script at <paramref name="path"/> (a full path with forward slashes) in a new world, which it sees as the <c>world</c> global.</summary>
    public static ScriptSession Start(string path, bool realAudio = false)
    {
        ScriptGui.Clear();
        GameLibrary.Reset();
        var parts = new Parts();
        try
        {
            World world = parts.World = new World();
            LuauVm vm = parts.Vm = new LuauVm(new LuauVmOptions { TimeBudgetMilliseconds = 5000, MemoryLimit = ScriptMemoryLimit });
            vm.AddRoot(Path.GetDirectoryName(path)!.Replace('\\', '/'));
            vm.SetGlobal("world", world);
            InputActionRouter input = parts.Input = InstallInput(vm);
            PhysicsWorld physics = parts.Physics = InstallPhysics(vm, world);
            AudioSystem audio = parts.Audio = InstallAudio(vm, world, physics, null, realAudio);
            parts.Steam = InstallSteam(vm, new SteamOptions { Enabled = false });
            NetSystem net = parts.Net = InstallNet(vm);
            ReplicationSystem replication = parts.Replication = InstallReplication(vm, world, net, "");
            var nothing = new VirtualFileSystem(); // a single script has no game folder, so there are no model files for it to name
            var nothingContent = new ContentLoader(nothing);
            NavigationSystem navigation = parts.Navigation = InstallNavigation(vm, world, physics, nothing, nothingContent);
            ModelLibrary models = parts.Models = InstallModels(vm, nothing, nothingContent);
            EnvironmentLibrary environments = parts.Environments = InstallEnvironments(vm, nothing, nothingContent);
            TextureLibrary textures = parts.Textures = InstallTextures(vm, nothing, nothingContent);
            MaterialLibrary materials = parts.Materials = InstallMaterials(vm, nothing, nothingContent);
            AnimationSystem animation = parts.Animation = InstallAnimation(vm, world, models);
            EffectLibrary effects = parts.Effects = InstallEffects(vm, nothing, nothingContent);
            TerrainLibrary terrain = parts.Terrain = InstallTerrain(vm, world, nothing, nothingContent);
            ParticleSystem particles = parts.Particles = InstallParticles(world, effects);
            parts.Ui = InstallUi(vm, nothing, nothingContent);
            RegisterSceneSupport(world, nothing, models, materials, environments, textures, effects, terrain, navigation, parts.Ui, nothingContent.Assets);
            AssetLibrary assets = parts.Assets = InstallAssets(vm, nothingContent);
            InstallPhysicsAssets(world, physics, navigation, models, assets, animation);
            InstallPanels(world, parts.Ui, physics);
            parts.Localization = InstallLocalization(vm, new StringTables());
            parts.Saves = InstallSaves(vm, nothing, world);
            parts.Settings = InstallSettings(vm, new SettingsStore(), input, audio, new EngineSettingDefaults()); // a single script keeps no settings between runs
            BehaviourHost behaviours = parts.Behaviours = StartBehaviours(vm, world, physics);
            ConnectPrediction(world, replication, behaviours);
            vm.Execute(vm.BaseOwner, "@" + path, File.ReadAllText(path, Encoding.UTF8));
            return new ScriptSession(parts);
        }
        catch
        {
            parts.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts a game: <paramref name="folder"/> is <c>res://</c>, <paramref name="userFolder"/> (or the platform's folder for the game's name) is <c>user://</c>. The packages of the game and
    /// the player's mods are found and solved, their definitions loaded, and their scripts run in a world, as <see cref="PackageLoader"/> describes. A mod that fails is logged and left out; a
    /// base package that fails is an error of the game (<see cref="ScriptException"/>).
    /// </summary>
    /// <param name="runScripts">False makes everything a game has (the world, the file system, the models, physics, audio, the UI) without running the packages' scripts: what an editor edits before Play.</param>
    /// <param name="scene">Scene text (<see cref="World.SaveScene()"/>) loaded into the world before the scripts run: what Play starts from.</param>
    public static ScriptSession StartGame(string folder, string? userFolder, bool watch = false, bool realAudio = false, bool realSteam = false, bool runScripts = true, string? scene = null) =>
        StartGame(new GameStart { Folder = folder, UserFolder = userFolder, Watch = watch, RealAudio = realAudio, RealSteam = realSteam, RunScripts = runScripts, Scene = scene });

    /// <summary>
    /// The folder of the player's files (<c>user://</c>) of the game in <paramref name="folder"/>: <paramref name="userFolder"/> when one is given, else the one <paramref name="manifest"/> names
    /// (<see cref="GameManifest.UserDirectory"/>), else one named after the game folder.
    /// </summary>
    /// <param name="manifest">The game's <c>game.wgam</c>; null when it has none.</param>
    /// <exception cref="IOException">No folder was given and the system has none for the user's files (see <see cref="UserFolders.LocalApplicationData"/>).</exception>
    public static string UserDirectoryFor(string folder, string? userFolder, GameManifest? manifest)
    {
        if (userFolder is not null)
        {
            return userFolder;
        }

        // UserFolders: never a path relative to the current folder, even when the local application data folder does not exist yet.
        return manifest is not null
            ? manifest.UserDirectory(UserFolders.LocalApplicationData)
            : Path.Combine(UserFolders.LocalApplicationData, "Weft", Path.GetFileName(Path.GetFullPath(folder).TrimEnd('/', '\\')));
    }

    /// <summary>
    /// Starts a game as <see cref="StartGame(string, string?, bool, bool, bool, bool, string?)"/> does, and reads its <c>game.wgam</c> if it has one: the user folder (unless one is given),
    /// the Steam app id and the version that the packages' <c>gameVersion</c> are checked against come from it, and so does the entry scene.
    /// </summary>
    /// <exception cref="ContentException">The game's <c>game.wgam</c> is wrong, or its entry scene is missing.</exception>
    public static ScriptSession StartGame(GameStart start)
    {
        string folder = start.Folder;
        bool watch = start.Watch;
        if (start.PacksOnly && watch)
        {
            throw new ArgumentException("A game that is only its packs cannot be watched: there are no loose files to watch.", nameof(start));
        }

        GameManifest? manifest;
        try
        {
            manifest = GameManifest.Load(folder, out IReadOnlyList<string> manifestProblems);
            if (manifestProblems.Count > 0)
            {
                throw new ContentException($"{GameManifest.FileName} of {folder} is wrong:{Environment.NewLine}{string.Join(Environment.NewLine, manifestProblems)}");
            }
        }
        catch (Exception e) when (start.Resume && e is ContentException or IOException or UnauthorizedAccessException)
        {
            Log.Error("Runtime", $"{e.Message}{Environment.NewLine}The game goes on with what the file said before.");
            manifest = start.LastManifest;
        }

        RegisterLibraries();
        ScriptGui.Clear();
        GameLibrary.Reset();
        GameLibrary.DedicatedServer = start.DedicatedServer;
        GameLibrary.HostAtPort = start.HostPort;
        GameLibrary.JoinAt = start.JoinAddress;
        var files = new VirtualFileSystem();
        if (!start.PacksOnly)
        {
            files.Mount("res://", new DirectorySource(folder, writable: watch)); // a watching run imports changed assets into res://imported
        }

        ShaderLibrary.MountEngineShaders(files, sources: watch); // the engine's shaders: compiled next to the program, or when watching the source files, so that editing them rebuilds the pipelines
        var owned = new Owned();
        var parts = new Parts();
        try
        {
            PackKey? key = start.Key ?? PackKey.FromEnvironment();
            foreach (string pack in FindPacks(folder))
            {
                PackSource source;
                try
                {
                    source = PackSource.Open(pack, key);
                }
                catch (Exception e) when (start.Resume && e is ContentException or IOException or UnauthorizedAccessException)
                {
                    Log.Error("Packs", $"{Path.GetFileName(pack)} is left out: {e.Message}");
                    continue;
                }

                owned.Packs.Add(source);
                files.Mount("res://", source);
                Log.Info("Packs", $"{Path.GetFileName(pack)}: {source.FileCount} files in {source.PartCount} part(s){(source.IsEncrypted ? ", encrypted" : "")}");
            }

            string user = UserDirectoryFor(folder, start.UserFolder, manifest);
            if (start.UserFolder is null && manifest is null)
            {
                Log.Info("Runtime", $"No {GameManifest.FileName} in {folder}: the player's files go in {user}, named after the folder.");
            }

            Directory.CreateDirectory(user);
            files.Mount("user://", new DirectorySource(user, writable: true, noLinksIn: "mods/*"));

            // Steam first: the cloud and the Workshop's mods are file sources, and the mods are found with the others. A game that Steam relaunches (SteamSystem.RestartRequested) runs nothing.
            uint appId = SteamAppIdFor(manifest, folder, out string? appIdWarning);
            if (appIdWarning is not null)
            {
                Log.Warn("Steam", appIdWarning);
            }

            var steamOptions = new SteamOptions { Enabled = start.RealSteam, AppId = appId, RestartIfNecessary = !watch };
            SteamSystem steamSystem = parts.Steam = new SteamSystem(steamOptions);
            if (steamSystem.RestartRequested)
            {
                start = start with { RunScripts = false, Scene = null, Debug = null }; // the host ends this process at once: a script that ran here would run twice, and without Steam
            }

            files.Mount("cloud://", steamSystem.CreateCloudSource(Path.Combine(user, "cloud")));
            var packageOptions = new PackageOptions { GameVersion = manifest?.Version };
            if (steamSystem.IsActive)
            {
                files.Mount("workshop://", new WorkshopSource(steamSystem.InstalledWorkshopItems()));
                packageOptions = packageOptions with { ExtraUserModsPaths = ["workshop://"] };
            }

            PackageSet packages = owned.Packages = PackageSet.Load(files, packageOptions);

            foreach (SolvedPackage package in packages.Packages)
            {
                Log.Info("Packages", package.Enabled ? $"{package.Id} {package.Manifest.Version} ({package.Kind.ToString().ToLowerInvariant()}, {package.Location})" : $"{package.Id} {package.Manifest.Version} does not load: {package.Reason}");
            }

            foreach (string problem in packages.Problems)
            {
                Log.Warn("Packages", problem);
            }

            Weft.Content.Xml.DefDatabase defs = packages.LoadDefs();
            foreach (Weft.Content.Xml.SchemaProblem problem in defs.Problems)
            {
                if (problem.Severity == Weft.Content.Xml.ProblemSeverity.Error)
                {
                    Log.Error("Content", problem.ToString());
                }
                else
                {
                    Log.Warn("Content", problem.ToString());
                }
            }

            var loader = new PackageLoader(files, packages);
            World world = parts.World = new World();
            LuauVm vm = parts.Vm = new LuauVm(new LuauVmOptions
            {
                TimeBudgetMilliseconds = 5000,
                MemoryLimit = ScriptMemoryLimit,
                Files = new VfsScriptFiles(files),
                FileSystem = files,
                OwnerOfModule = loader.OwnerOfModule,
                CanLoadModule = loader.CanLoadModule,
                CanAccessFile = loader.CanAccessFile,
            });
            vm.Defs = defs;
            vm.SetGlobal("world", world);
            parts.DebugServer = StartDebugging(vm, files, start.Debug);
            InputActionRouter input = parts.Input = InstallInput(vm);
            PhysicsWorld physics = parts.Physics = InstallPhysics(vm, world);
            AudioSystem audio = parts.Audio = InstallAudio(vm, world, physics, files, start.RealAudio);
            steamSystem.Adopt();
            vm.SetGlobal("steam", steamSystem);
            NetSystem net = parts.Net = InstallNet(vm);
            ReplicationSystem replication = parts.Replication = InstallReplication(vm, world, net, manifest?.Version.ToString() ?? "");
            var content = new ContentLoader(files);
            NavigationSystem navigation = parts.Navigation = InstallNavigation(vm, world, physics, files, content);
            navigation.AutoBake = start.RunScripts; // a session that only edits bakes nothing by itself
            audio.Content = content; // a sound loads from its imported artifact when it has one
            ModelLibrary models = parts.Models = InstallModels(vm, files, content);
            EnvironmentLibrary environments = parts.Environments = InstallEnvironments(vm, files, content);
            TextureLibrary textures = parts.Textures = InstallTextures(vm, files, content);
            MaterialLibrary materials = parts.Materials = InstallMaterials(vm, files, content);
            AnimationSystem animation = parts.Animation = InstallAnimation(vm, world, models);
            EffectLibrary effects = parts.Effects = InstallEffects(vm, files, content);
            TerrainLibrary terrain = parts.Terrain = InstallTerrain(vm, world, files, content);
            ParticleSystem particles = parts.Particles = InstallParticles(world, effects);
            parts.Ui = InstallUi(vm, files, content);
            RegisterSceneSupport(world, files, models, materials, environments, textures, effects, terrain, navigation, parts.Ui, content.Assets);
            AssetLibrary assets = parts.Assets = InstallAssets(vm, content, packages);
            InstallPhysicsAssets(world, physics, navigation, models, assets, animation);
            InstallPanels(world, parts.Ui, physics);
            parts.Localization = InstallLocalization(vm, StringTables.Load(files, packages));
            parts.Saves = InstallSaves(vm, files, world, [.. packages.LoadOrder.Select(p => p.Id)]);

            // The player's settings before any script runs: scripts define their keys at load and find the saved values waiting. The window of game.wgam is what the engine's window keys default to.
            GameWindow window = manifest?.Window ?? GameWindow.Default;
            parts.Settings = InstallSettings(vm, SettingsStore.Open(files), input, audio, new EngineSettingDefaults(window.Width, window.Height, window.Fullscreen));
            BehaviourHost? behaviours = null;
            if (start.RunScripts)
            {
                behaviours = parts.Behaviours = StartBehaviours(vm, world, physics);   // before the scene loads, so that the behaviours it holds are seen
            }

            if (start.Scene is not null)
            {
                world.LoadScene(start.Scene);
            }
            else if (start.RunScripts && manifest?.EntryScene is { } entryScene)
            {
                string entryPath = "res://" + entryScene;
                if (!files.FileExists(entryPath))
                {
                    throw new ContentException($"The entry scene {entryPath} of {GameManifest.FileName} does not exist.");
                }

                world.LoadSceneFile(entryPath);
            }

            LuauVm? declarations = null;
            if (!start.RunScripts)
            {
                // Nothing runs, but a behaviour's properties are read by running its module's top level: in a VM of its own with the packages' roots and owners and no world, physics, audio, UI or saves,
                // so that what a module does at its top level cannot reach what is being edited.
                var declarationLoader = new PackageLoader(files, packages);
                declarations = parts.DeclarationVm = new LuauVm(new LuauVmOptions
                {
                    TimeBudgetMilliseconds = 5000,
                    MemoryLimit = ScriptMemoryLimit,
                    Files = new VfsScriptFiles(files),
                    OwnerOfModule = declarationLoader.OwnerOfModule,
                    CanLoadModule = declarationLoader.CanLoadModule,
                    CanAccessFile = declarationLoader.CanAccessFile,
                });
                declarationLoader.Prepare(declarations);
                declarations.Behaviours.Bare = true;
            }
            else
            {
                foreach (PackageRunResult result in loader.Load(vm))
                {
                    if (result.Package.Kind == PackageKind.Base && !result.Ran)
                    {
                        throw new ScriptException(ScriptErrorKind.Runtime, $"the base package '{result.Package.Id}' {result.Error}");
                    }
                }
            }

            HotReloader? reloader = null;
            if (watch)
            {
                reloader = new HotReloader(files, vm, packages, importers: Importers);
                owned.Add(reloader);
                if (declarations is { } reading)
                {
                    // A script that changed is read again where its declarations are read (the game's VM has not loaded it).
                    reloader.ScriptChanged += path =>
                    {
                        if (reading.IsModuleLoaded(path))
                        {
                            ModuleReload result = reading.ReloadModule(path);
                            if (!result.Success)
                            {
                                Log.Error("HotReload", $"{path}: not read again, the old properties stay: {result.Message}");
                            }
                        }
                    };
                }

                SessionReloader.Attach(reloader, content, models, environments, textures, effects, terrain, materials, world, parts.Ui, ReloadEffect, ReloadTerrain, ReloadPrefabs);
            }

            replication.SmoothSteps = !start.DedicatedServer;
            if (behaviours is not null)
            {
                ConnectPrediction(world, replication, behaviours);
                JoinOrHost(replication, start);
            }

            return new ScriptSession(parts, owned) { Reloader = reloader, Files = files, Manifest = manifest, DefFolders = [.. packages.ContentFolders.Select(f => f.Path)], EntryScripts = [.. packages.Scripts.Select(script => script.Path)] };
        }
        catch
        {
            parts.Dispose();
            owned.Dispose();
            throw;
        }
    }

    // An effect file, or a file one names (a curve, a texture), that changed: the library reads the effects that depend on it again (it logs what it cannot), and the instances playing them begin again.
    private static void ReloadEffect(EffectLibrary effects, string changed)
    {
        if (effects.Reload(changed))
        {
            Log.Info("HotReload", $"effects using {changed} reloaded");
        }
    }

    // A terrain file, or a map or a material one names, that changed: the library reads the terrains that depend on it again (it logs what it cannot), and what was made from them (their bodies) is made again.
    private static void ReloadTerrain(TerrainLibrary terrain, string changed)
    {
        if (terrain.Reload(changed))
        {
            Log.Info("HotReload", $"terrains using {changed} reloaded");
        }
    }

    /// <summary>
    /// The game's Steam app id: the one in its <c>game.wgam</c> (when it names one); else the number in <c>steam_appid.txt</c> in the game's folder, with a warning that the file is deprecated;
    /// else 0.
    /// </summary>
    /// <param name="manifest">The game's <c>game.wgam</c>, or null.</param>
    /// <param name="folder">The game's folder.</param>
    /// <param name="warning">What to tell the developer, or null.</param>
    public static uint SteamAppIdFor(GameManifest? manifest, string folder, out string? warning)
    {
        warning = null;
        if (manifest is { SteamAppId: not 0 })
        {
            return manifest.SteamAppId;
        }

        string file = Path.Combine(folder, "steam_appid.txt");
        if (!File.Exists(file))
        {
            return 0;
        }

        warning = "steam_appid.txt in the game folder is deprecated: put steamAppId in game.wgam.";
        return uint.TryParse(File.ReadAllText(file).Trim(), out uint id) ? id : 0;
    }

    /// <summary>
    /// The packs of a game: the <c>.wpak</c> files in its <c>data</c> folder, by name, so that a later one (a patch) is mounted over an earlier one. The parts of a split pack
    /// (<c>game_001.wpak</c>) are found by their first part and are not packs of their own.
    /// </summary>
    private static List<string> FindPacks(string folder)
    {
        string data = Path.Combine(folder, "data");
        if (!Directory.Exists(data))
        {
            return [];
        }

        return [.. Directory.EnumerateFiles(data, "*" + AssetFormats.Pack.Extension)
            .Where(f => !(Regex.Match(Path.GetFileName(f), "^(.*)_\\d{3}" + Regex.Escape(AssetFormats.Pack.Extension) + "$") is { Success: true } part && File.Exists(Path.Combine(data, part.Groups[1].Value + AssetFormats.Pack.Extension))))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>What a game session has to close: its packages (and their mounts) and its packs.</summary>
    private sealed class Owned : IDisposable
    {
        private readonly List<IDisposable> _more = [];

        public List<PackSource> Packs { get; } = [];

        public PackageSet? Packages { get; set; }

        public void Add(IDisposable disposable) => _more.Add(disposable);

        public void Dispose()
        {
            foreach (IDisposable disposable in _more)
            {
                disposable.Dispose();
            }

            Packages?.Dispose();
            foreach (PackSource pack in Packs)
            {
                pack.Dispose();
            }
        }
    }

    /// <summary>The server of the Luau debugger when the game was started with one (<see cref="GameStart.Debug"/>), else null.</summary>
    public DapServer? DebugServer { get; private set; }

    /// <summary>
    /// Closes the debugger's port while the game goes on: the client is told the game ended and disconnected, its breakpoints are forgotten and a game that was stopped at one continues. The debugger itself
    /// stays on the VM (a port cannot be opened again for a game that is running: the scripts that loaded before had no debugger to tell). Nothing happens when there is no server.
    /// </summary>
    public void StopDebugServer()
    {
        if (DebugServer is not { } server)
        {
            return;
        }

        DebugServer = null;
        _vm.Debugger?.Detach();
        server.Terminate();
        server.Dispose();
    }

    /// <summary>The debugger of the game's VM, or null.</summary>
    public LuauDebugger? Debugger => _vm.Debugger;

    // Attaches the debugger and opens its port; with a client to wait for, the first script waits for it.
    private static DapServer? StartDebugging(LuauVm vm, VirtualFileSystem files, DebugStart? start)
    {
        if (start is null)
        {
            return null;
        }

        LuauDebugger debugger = vm.AttachDebugger(start.PauseHost, new VfsDebugSourceMap(files));
        var server = new DapServer(debugger, new DapServerOptions { Port = start.Port, Terminate = start.Terminate ?? GameLibrary.Quit }); // throws when the port is taken
        Log.Info("Debugger", $"Luau debugger listening on 127.0.0.1:{server.Port} (Debug Adapter Protocol)");
        start.Started?.Invoke(debugger, server);
        if (start.WaitForClient)
        {
            Log.Info("Debugger", "Waiting for a debugger to attach and finish its setup before the first script runs...");
            _ = debugger.WaitForConfiguration(System.Threading.Timeout.InfiniteTimeSpan);
        }

        return server;
    }

    /// <summary>The tasks scripts started with <c>task</c>, for tests and tools to look at.</summary>
    public ScriptScheduler Tasks => _vm.Scheduler;

    /// <summary>Runs the world's systems for <paramref name="deltaSeconds"/> of real time (the game's time scale applies to the systems, the physics and the tasks).</summary>
    public void Progress(float deltaSeconds)
    {
        _vm.Debugger?.Poll(); // a debugger's requests are served where no script runs
        float scaled = deltaSeconds * (float)GameLibrary.TimeScale(); // game time: what game.set_time_scale changes. Audio, the UI and input go by real time
        using ProfilerZone progress = Profiler.Zone(s_progressZone);
        using (Profiler.Zone(s_platformZone))
        {
            Steam.Update();                 // Steam's callbacks become signals before the scripts run
            Net.Update();                   // so do the network's: connections made, messages arrived
            Replication.Receive(deltaSeconds); // and what the server showed: its entities are in the world before the systems and scripts look
            Input.Update(InputDevices.Now); // holds that came due and taps that timed out fire before the systems and scripts read the actions
            Replication.Simulate();         // a client's prediction: its ticks with the input of now, before the systems look at where its entities are
        }

        _terrainPhysics.Apply();        // the ground of terrains that appeared or changed, as the bodies of colliders are made by the update
        Physics.Update(scaled);         // before the world, so that its systems see the poses it wrote and the transform system composes them
        using (Profiler.Zone(s_navigationZone))
        {
            Navigation.Update(scaled);  // after the physics (agents walk where the bodies they stand on are) and before the world, so that the transform system composes the places the agents were given and the frame shows them
        }

        World.Progress(scaled);

        using (Profiler.Zone(s_animationZone))
        {
            Animation.Gravity = Physics.Gravity; // of what swings on the characters
            Animation.Update(scaled);
        }

        using (Profiler.Zone(s_particlesZone))
        {
            Particles.Update(scaled);       // after the transforms: it reads where the emitters are
        }

        _vm.AdvanceTime(scaled, deltaSeconds); // tasks after the world: they see this frame's physics and transforms, and what they change is heard and laid out below
        using (Profiler.Zone(s_audioZone))
        {
            Audio.Update(deltaSeconds);     // after the world: it reads the entities' world transforms
        }

        using (Profiler.Zone(s_uiZone))
        {
            Ui.Update(deltaSeconds);        // after the world and the scripts: it lays out what they changed
        }

        Replication.Send();                 // last: the server's snapshots are of the frame as it ended
    }

    private static readonly ProfilerSite s_progressZone = Profiler.Site("Session progress");
    private static readonly ProfilerSite s_platformZone = Profiler.Site("Steam, network and input");
    private static readonly ProfilerSite s_animationZone = Profiler.Site("Animation update");
    private static readonly ProfilerSite s_particlesZone = Profiler.Site("Particles update");
    private static readonly ProfilerSite s_navigationZone = Profiler.Site("Navigation update");
    private static readonly ProfilerSite s_audioZone = Profiler.Site("Audio update");
    private static readonly ProfilerSite s_uiZone = Profiler.Site("UI update");
    private static readonly ProfilerSite s_endFrameZone = Profiler.Site("Session end of frame");

    /// <summary>Runs what scripts deferred until the end of the frame.</summary>
    public void EndFrame()
    {
        using ProfilerZone zone = Profiler.Zone(s_endFrameZone);
        ProfilerLibrary.EndFrame(); // a zone a script began and did not end is ended here
        DebugDraw.Clear();
        Input.EndFrame(); // the mouse's motion of the frame has been read
        _vm.RunDeferred(); // what GUI functions, UI handlers and signals deferred after the step
        _vm.ProcessPending();
        Settings.SaveIfDirty(SettingsSaveInterval); // after the scripts: what they changed this frame is written soon, and a slider that is dragged is written once a second
    }

    /// <summary>The least time between two writes of <c>user://settings.xml</c> while the game runs.</summary>
    private static readonly TimeSpan SettingsSaveInterval = TimeSpan.FromSeconds(1);

    /// <summary>Ends the session: its world, scripts, audio and the rest are disposed, and its packages and packs are closed.</summary>
    public void Dispose()
    {
        DisposeEngine();
        _owned?.Dispose();
    }

    /// <summary>
    /// Ends the session like <see cref="Dispose()"/>, except that its packages and packs, the files <see cref="Files"/> reads, stay open until <paramref name="filesInUse"/> has ended: for a worker that is still reading
    /// them (an import that cannot be stopped at once), which must never find them closed under it. They are closed by the thread that ends the task, at once when it has ended already.
    /// </summary>
    /// <param name="filesInUse">The task of the worker that reads the files.</param>
    /// <returns>A task that ends once the files were closed.</returns>
    public Task DisposeAfter(Task filesInUse)
    {
        ArgumentNullException.ThrowIfNull(filesInUse);
        DisposeEngine();
        IDisposable? owned = _owned;
        if (owned is null)
        {
            return Task.CompletedTask;
        }

        return filesInUse.ContinueWith(_ => owned.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void DisposeEngine()
    {
        _disposed = true;
        foreach (World editing in _editingWorlds)
        {
            editing.Dispose(); // the worlds tools made: they follow the prefab library and hold models, so they go first
        }

        _editingWorlds.Clear();
        Settings.Flush(); // what changed in the last second is not lost
        if (DebugServer is { } debugServer)
        {
            debugServer.Terminate(); // the client is told the game ended; a game that is stopped at a breakpoint goes on to its end
        }

        _parts.Dispose();
    }
}
