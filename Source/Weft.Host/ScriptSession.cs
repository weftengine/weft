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
    public static void RegisterLibraries()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(ImGuiLibrary).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Weft.Input.InputActionMap).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(PhysicsWorld).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(NavigationSystem).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(AudioSystem).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(SteamSystem).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(NetSystem).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(ModelLibrary).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(MaterialLibrary).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(AnimationSystem).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(UiSystem).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(GameLibrary).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(LocalizationLibrary).Module.ModuleHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(SaveSystem).Module.ModuleHandle);
    }

    /// <summary>The globals a session gives its scripts, each with its class and what it is for: what the Luau definitions and the reference say of them.</summary>
    public static IReadOnlyList<HostGlobal> Globals { get; } =
    [
        new HostGlobal("world", "World", "The world the script runs in."),
        new HostGlobal("assets", "AssetLibrary", "The game's asset files by path or UID: `assets:resolve(reference)` gives the path, `assets:ref_of(path)` the reference that survives a rename, and `assets:load_data`, `assets:load_curve`, `assets:load_strings` and the others read the ones that scripts use as values."),
        new HostGlobal("physics", "PhysicsWorld", "The physics of the world: give entities bodies with `physics:add_body`, ask what is where with `physics:raycast`. It is stepped before the world each frame."),
        new HostGlobal("audio", "AudioSystem", "The game's sound: `audio:load_sound` and the sounds it plays need OpenAL Soft installed (`audio.is_active` says); an entity with the AudioListener component is the ear."),
        new HostGlobal("steam", "SteamSystem", "The game's connection to Steam (the base game only; mods cannot use it): achievements, stats, leaderboards, rich presence, the overlay, cloud saves and Workshop mods. `steam.is_active` says whether Steam is running; when it is not every call does nothing."),
        new HostGlobal("net", "NetSystem", "The game's network (the base game only; mods cannot use it): `net:listen(port)` and `net:connect(address)` make `NetConnection`s, `connection:send(text)` sends, and the signals `connection_requested`, `connected`, `message` and `disconnected` say what happened. `net.is_active` says whether the network library is installed; when it is not every call does nothing."),
        new HostGlobal("replication", "ReplicationSystem", "The game's replication (the base game only; mods cannot use it): the server's world shown to its clients. `replication:host(port)` makes this program the server and `replication:join(address)` a client; an entity with the `Replicated` component on the server appears, with its components, in every client's world. `replication:on(name, fn)` and `replication:call_server`, `call_client` and `call_all` call functions of the other side, `replication:set_owner(entity, peer)` lets a client move an entity. `replication.is_server`, `replication.is_client`, `replication.connections` and the signals `joined`, `left`, `spawned` and `despawned` say what happened; `net:simulate(lag_ms, loss)` tries it on a bad network. When the network library is not installed every call does nothing."),
        new HostGlobal("models", "ModelLibrary", "The models entities draw: `models:load(path)` returns the id to put in a `ModelRenderer` component (the same id for the same path, 0 means none). `models:set_material_slot(world, entity, slot, material)` replaces one material of an entity's model, the slot by name or by index (see `MaterialSlots`). A game with an entity that has the `MainCamera` component is drawn through it; `Light` entities light it."),
        new HostGlobal("materials", "MaterialLibrary", "The `.wmat` materials entities can override on a `ModelRenderer`: `materials:load(path)` returns the id to put in `ModelRenderer.material` (0 uses the model's own materials). `MaterialSlots` overrides them one at a time."),
        new HostGlobal("animation", "AnimationSystem", "Skeletal animation playback and cross-fading: `animation:play(entity, clip)` and `animation:cross_fade(entity, clip, duration)` drive `Animator` components on skinned models."),
        new HostGlobal("effects", "EffectLibrary", "The `.wfx` particle effects: `effects:load(path)` returns the id to put in a `ParticleEmitter`, and `effects:play(effect, position)` plays one there and gives the entity that plays it."),
        new HostGlobal("terrain", "TerrainLibrary", "The `.wter` terrains: `terrain:load(path)` returns the id to put in a `Terrain` component, and `terrain:height_at(x, z)`, `terrain:normal_at(x, z)` and `terrain:layer_at(x, z)` say what the ground is like there."),
        new HostGlobal("navigation", "NavigationSystem", "The navigation meshes of the world: `navigation:find_path(from, to)`, `navigation:raycast` and `navigation:nearest_point` ask them, `navigation:set_destination(entity, position)` sends a `NavAgent` somewhere, and `navigation:bake(volume)` makes one again."),
        new HostGlobal("loc", "LocalizationLibrary", "Runtime localization and string tables: `loc:tr(id)`, `loc:tr_plural(id, count)`, `loc:tr_format(id, key, value)`, and `loc.language`."),
        new HostGlobal("saves", "SaveSystem", "Save-game slots (`.wsav`): `saves:set(key, val)`, `saves:get(key)`, `saves:save(slot, title)`, `saves:load(slot)`, and slot metadata queries."),
        new HostGlobal("environments", "EnvironmentLibrary", "The environment maps of skies: `environments:load(path)` returns the id to put in the `map` field of a `SkyEnvironment` component with `source` 1 (the same id for the same path, 0 means none). A `SkyEnvironment` with `source` 0 is the atmosphere, coloured by the sun."),
        new HostGlobal("textures", "TextureLibrary", "The textures components name directly (such as the `lut` colour lookup table on `PostProcess`): `textures:load(path)` returns the id to put in a texture field (the same id for the same path, 0 means none)."),
        new HostGlobal("ui", "UiSystem", "The game's user interface: `ui:load_document(path)` loads an HTML page, `ui:create_document()` makes an empty one; documents can carry `<script>`s, `on*` attributes and data models (`ui:open_data_model`); elements are `UiElement`s you make, move and listen to. It is sized to the screen, fed the player's input, and drawn over the picture."),
        new HostGlobal("input", "InputActionRouter", "The player's input as actions: define them on `input.map`, set `input.contexts` each frame, read `input:get_strength(action)` and connect `input.action_fired`."),
        new HostGlobal("settings", "Settings", "The player's settings, kept in `user://settings.xml`: `settings:define(key, spec)` the ones your game or mod needs, `settings:get` and `settings:set` them, and connect `settings.changed`. The engine's own (`window.*`, `graphics.vsync`, `audio.volume`) are defined; a mod can change only `mod.<its id>.*`."),
    ];

    /// <summary>A scene holds a model's or an environment map's path and UID, not its number in this run's library; and a physics body only exists in the run that made it (scripts make them again).</summary>
    private static void RegisterSceneSupport(World world, VirtualFileSystem files, ModelLibrary models, MaterialLibrary materials, EnvironmentLibrary environments, TextureLibrary textures, EffectLibrary effects, TerrainLibrary terrain, NavigationSystem navigation, UiSystem ui, AssetDatabase assets)
    {
        world.Files = files;
        world.Assets = assets;
        world.RegisterAssetType("model", id => models.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? models.Load(path) : 0);
        world.RegisterAssetType("animation", id => models.Animations.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? models.Animations.Load(path) : 0);
        world.RegisterAssetType("animationgraph", id => models.AnimationGraphs.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? models.AnimationGraphs.Load(path) : 0);
        world.RegisterAssetType("joint", id => models.Joints.NameOf(id) is { } name && AssetRef.TryParse("#" + name, out AssetRef named) ? named : null, reference => reference.HasPath && reference.Path[0] == '#' ? models.Joints.IdOf(reference.Path[1..]) : 0);
        world.RegisterAssetType("material", id => materials.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? materials.Load(path) : 0);
        world.RegisterAssetType("environment", id => environments.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? environments.Load(path) : 0);
        world.RegisterAssetType("texture", id => textures.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? textures.Load(path) : 0);
        world.RegisterAssetType("effect", id => effects.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? effects.Load(path) : 0);
        world.RegisterAssetType("terrain", id => terrain.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? terrain.Load(path) : 0);
        world.RegisterAssetType("navmesh", id => navigation.PathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? navigation.Load(path) : 0);
        world.RegisterAssetType("uidocument", id => ui.PanelPathOf(id) is { } path ? assets.RefOf(path) : null, reference => assets.Resolve(reference) is { } path ? ui.LoadPanel(path) : 0);
        world.IgnoreInScenes("Body");
    }

    /// <summary>The interface's panels in the world: the physics of the world is in the way of the pointer. The interface owns them.</summary>
    private static void InstallPanels(World world, UiSystem ui, PhysicsWorld physics) =>
        _ = new UiPanels(world, ui)
        {
            Blocked = (from, direction, distance, panel) => distance > 0f && physics.Raycast(from, direction, distance, ignore: panel).Hit,
        };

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

    /// <summary>Lets the physics world see the models and physics materials that <c>Collider</c> components name and the ragdolls of models, and the scene read and write the materials as files; connects <c>Ragdoll</c> components, characters and agents to the animation.</summary>
    private static void InstallPhysicsAssets(World world, PhysicsWorld physics, NavigationSystem navigation, ModelLibrary models, AssetLibrary assets, AnimationSystem animation)
    {
        assets.RegisterPhysicsMaterialType(world);
        physics.Assets = new SessionPhysicsAssets(world, models, assets);
        animation.PoseModifier = new RagdollAnimation(physics, world); // a Ragdoll's bodies and the skin: each gives the other its pose
        animation.RootMotionMover = new CharacterMotion(world, physics, navigation);
        animation.FootGround = new PhysicsGround(world, physics);
    }

    /// <summary>Makes the <c>assets</c> global (the engine owns it). The packages that load (in load order, after <c>res://</c>) are where a UID is looked for.</summary>
    private static AssetLibrary InstallAssets(LuauVm vm, ContentLoader content, PackageSet? packages = null)
    {
        foreach (SolvedPackage package in packages?.LoadOrder ?? [])
        {
            content.Assets.Roots.Add($"mod://{package.Id}/");
        }

        var assets = new AssetLibrary(content.Assets, () => vm.Defs?.Schemas);
        assets.Adopt();
        vm.SetGlobal("assets", assets);
        return assets;
    }

    /// <summary>
    /// Gives a script test the global <c>assets</c> over a folder, read-only: the folder is <c>res://</c>, and the schemas in its <c>schemas</c> folder declare the types of the data assets in it. For tests that run
    /// without a game (<see cref="LuauTestRunner"/>), which have no packages to take them from.
    /// </summary>
    /// <param name="vm">The test's VM.</param>
    /// <param name="folder">The folder of the fixture.</param>
    public static void InstallTestAssets(LuauVm vm, string folder)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder, writable: false));
        var schemas = new Weft.Content.Xml.SchemaSet();
        if (Directory.Exists(Path.Combine(folder, "schemas")))
        {
            schemas.LoadFolder(files, "res://schemas");
        }

        var assets = new AssetLibrary(new ContentLoader(files).Assets, () => schemas);
        assets.Adopt();
        vm.SetGlobal("assets", assets);
    }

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
    private static SettingsStore InstallSettings(LuauVm vm, SettingsStore settings, InputActionRouter input, AudioSystem audio, EngineSettingDefaults defaults)
    {
        settings.Adopt();
        EngineSettings.Register(settings, defaults);
        settings.Bindings = input.Map;
        EngineSettings.ConnectAudio(settings, audio);
        vm.SetGlobal("settings", settings);
        return settings;
    }

    /// <summary>The game's user interface, the scripts' <c>ui</c> global. The loops size it to the screen, feed it input, step it with the world and draw it over the picture.</summary>
    public UiSystem Ui { get; }

    /// <summary>Makes the UI system scripts see as <c>ui</c> (the engine owns it: it lives until the session ends). RmlUi has one state per process, so there is one session at a time.</summary>
    private static UiSystem InstallUi(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var ui = new UiSystem(files, content);
        ui.Adopt();
        ui.ScriptEnvironments = vm; // <script> and onclick in documents run as the script that loaded them
        vm.SetGlobal("ui", ui);
        return ui;
    }

    /// <summary>The models entities draw, the scripts' <c>models</c> global. The loops attach a renderer to it when there is a GPU.</summary>
    public ModelLibrary Models { get; }

    /// <summary>Asset paths and UIDs, the scripts' <c>assets</c> global.</summary>
    public AssetLibrary Assets { get; }

    /// <summary>Makes the model library scripts see as <c>models</c> (the engine owns it: it lives until the session ends). Its ids exist before there is a GPU.</summary>
    private static ModelLibrary InstallModels(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var models = new ModelLibrary(files, content);
        models.Adopt();
        vm.SetGlobal("models", models);
        return models;
    }

    /// <summary>The <c>.wmat</c> materials entities can override on <see cref="ModelRenderer"/>, the scripts' <c>materials</c> global.</summary>
    public MaterialLibrary Materials { get; }

    /// <summary>Makes the material library scripts see as <c>materials</c> (the engine owns it: it lives until the session ends).</summary>
    private static MaterialLibrary InstallMaterials(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var materials = new MaterialLibrary(files, content);
        materials.Adopt();
        vm.SetGlobal("materials", materials);
        return materials;
    }

    /// <summary>The save-game slot manager, the scripts' <c>saves</c> global.</summary>
    public SaveSystem Saves { get; }

    private static SaveSystem InstallSaves(LuauVm vm, VirtualFileSystem files, World world, IReadOnlyList<string>? activeMods = null)
    {
        var saves = new SaveSystem(files, world, activeMods);
        saves.Adopt();
        vm.SetGlobal("saves", saves);
        return saves;
    }

    /// <summary>The runtime localization library, the scripts' <c>loc</c> global.</summary>
    public LocalizationLibrary Localization { get; }

    private static LocalizationLibrary InstallLocalization(LuauVm vm, StringTables tables)
    {
        var loc = new LocalizationLibrary(tables);
        loc.Adopt();
        vm.SetGlobal("loc", loc);
        return loc;
    }

    /// <summary>The skeletal animation system, the scripts' <c>animation</c> global.</summary>
    public AnimationSystem Animation { get; }

    /// <summary>Makes the animation system scripts see as <c>animation</c> (the engine owns it: it lives until the session ends).</summary>
    private static AnimationSystem InstallAnimation(LuauVm vm, World world, ModelLibrary models)
    {
        var animation = new AnimationSystem(world, models);
        animation.Adopt();
        vm.SetGlobal("animation", animation);
        return animation;
    }

    /// <summary>The particle effects entities and scripts play, the scripts' <c>effects</c> global.</summary>
    public EffectLibrary Effects { get; }

    /// <summary>The terrains entities have (<see cref="Weft.Rendering.Terrain"/> components) and scripts ask the ground of, the scripts' <c>terrain</c> global.</summary>
    public TerrainLibrary Terrain { get; }

    private readonly TerrainPhysics _terrainPhysics;

    /// <summary>The effects that are playing in the world: <see cref="Progress"/> updates it, and a renderer that draws the world takes what it did.</summary>
    public ParticleSystem Particles { get; }

    /// <summary>Makes the effect library scripts see as <c>effects</c> (the engine owns it: it lives until the session ends).</summary>
    private static EffectLibrary InstallEffects(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var effects = new EffectLibrary(files, content);
        effects.Adopt();
        vm.SetGlobal("effects", effects);
        return effects;
    }

    /// <summary>Makes the terrain library scripts see as <c>terrain</c> (the engine owns it: it lives until the session ends).</summary>
    private static TerrainLibrary InstallTerrain(LuauVm vm, World world, VirtualFileSystem files, ContentLoader content)
    {
        var terrain = new TerrainLibrary(files, content) { World = world };
        terrain.Adopt();
        vm.SetGlobal("terrain", terrain);
        return terrain;
    }

    /// <summary>Makes the system that plays the world's effects; <paramref name="effects"/> (the scripts' <c>effects</c>) reaches it.</summary>
    private static ParticleSystem InstallParticles(World world, EffectLibrary effects)
    {
        var particles = new ParticleSystem(world, effects);
        particles.Adopt();
        return particles;
    }

    /// <summary>The environment maps a sky shows, the scripts' <c>environments</c> global.</summary>
    public EnvironmentLibrary Environments { get; }

    /// <summary>Makes the library scripts see as <c>environments</c> (the engine owns it: it lives until the session ends).</summary>
    private static EnvironmentLibrary InstallEnvironments(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var environments = new EnvironmentLibrary(files, content);
        environments.Adopt();
        vm.SetGlobal("environments", environments);
        return environments;
    }

    /// <summary>The textures components name directly (such as <see cref="PostProcess.Lut"/>), the scripts' <c>textures</c> global.</summary>
    public TextureLibrary Textures { get; }

    /// <summary>Makes the library scripts see as <c>textures</c> (the engine owns it: it lives until the session ends).</summary>
    private static TextureLibrary InstallTextures(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var textures = new TextureLibrary(files, content);
        textures.Adopt();
        vm.SetGlobal("textures", textures);
        return textures;
    }

    /// <summary>The game's Steam connection, the scripts' <c>steam</c> global; inactive when Steam is not running or this run does not use it.</summary>
    public SteamSystem Steam { get; }

    /// <summary>
    /// Makes the Steam system scripts see as <c>steam</c>. Only a game that really runs (<paramref name="options"/> enabled) connects to Steam; a script or a test gets an inactive one, whose
    /// calls do nothing.
    /// </summary>
    private static SteamSystem InstallSteam(LuauVm vm, SteamOptions options)
    {
        var steam = new SteamSystem(options);
        steam.Adopt();
        vm.SetGlobal("steam", steam);
        return steam;
    }

    /// <summary>The game's network, the scripts' <c>net</c> global; inactive when GameNetworkingSockets is not installed.</summary>
    public NetSystem Net { get; }

    /// <summary>The game's replication, the scripts' <c>replication</c> global: the server's world shown to its clients. It takes what arrived into the world before the world steps and sends the server's snapshots after.</summary>
    public ReplicationSystem Replication { get; }

    /// <summary>Makes the replication scripts see as <c>replication</c> (the engine owns it: it lives until the session ends). It opens nothing until a script hosts or joins.</summary>
    private static ReplicationSystem InstallReplication(LuauVm vm, World world, NetSystem net, string gameVersion)
    {
        var replication = new ReplicationSystem(world, net, new ReplicationOptions { GameVersion = gameVersion });
        replication.Adopt();
        vm.SetGlobal("replication", replication);
        return replication;
    }

    /// <summary>The step of a session's prediction: the behaviours that have <c>on_net_tick</c>.</summary>
    private sealed class BehaviourSimulation(BehaviourHost behaviours) : INetSimulation
    {
        public bool Simulates(Entity entity) => behaviours.HasNetTick(entity);

        public void Simulate(Entity entity, ScriptRecord input, float dt) => behaviours.NetTick(entity, input, dt);
    }

    /// <summary>
    /// Makes the behaviours of a world the step of its replication (<c>on_net_tick</c>), and the dynamic physics bodies of a client's replicated entities kinematic, so that only the server simulates them. A session
    /// does it; a program that makes these objects itself calls it.
    /// </summary>
    public static void ConnectPrediction(World world, ReplicationSystem replication, BehaviourHost behaviours)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(behaviours);
        replication.Simulation = new BehaviourSimulation(behaviours);
        _ = replication.Spawned.Connect(entity =>
        {
            if (replication.IsClient && world.TryGet(entity, out Rigidbody body) && body.Motion == RigidbodyMotion.Dynamic)
            {
                body.Motion = RigidbodyMotion.Kinematic;
                world.Set(entity, in body);
            }
        });
    }

    // A run that was asked to host or join and whose scripts did neither.
    private static void JoinOrHost(ReplicationSystem replication, GameStart start)
    {
        if (!start.RunScripts || replication.IsServer || replication.IsClient)
        {
            return;
        }

        if (start.JoinAddress is { } address)
        {
            if (!replication.Join(address))
            {
                Log.Error("Replication", $"Cannot join {address}.");
            }
        }
        else if (start.HostPort is { } port && replication.Host(port) == 0)
        {
            Log.Error("Replication", $"Cannot host on port {port}.");
        }
    }

    /// <summary>Makes the network system scripts see as <c>net</c> (the engine owns it: it lives until the session ends). It opens no socket until a script listens or connects.</summary>
    private static NetSystem InstallNet(LuauVm vm)
    {
        var net = new NetSystem();
        net.Adopt();
        vm.SetGlobal("net", net);
        return net;
    }

    /// <summary>The game's sound, the scripts' <c>audio</c> global; inactive when OpenAL Soft is not installed.</summary>
    public AudioSystem Audio { get; }

    /// <summary>
    /// Makes the audio system scripts see as <c>audio</c>. It plays on the sound device only when a game is really running (<paramref name="realAudio"/>): headless runs and tests mix into nowhere.
    /// </summary>
    private static AudioSystem InstallAudio(LuauVm vm, World world, PhysicsWorld physics, VirtualFileSystem? files, bool realAudio)
    {
        var audio = new AudioSystem(world, new AudioOptions { Output = realAudio ? AudioOutput.Default : AudioOutput.None }, files) { Physics = physics };
        audio.Adopt();
        vm.SetGlobal("audio", audio);
        return audio;
    }

    public World World { get; }

    /// <summary>
    /// Runs the behaviours (the script modules attached to entities) of <see cref="World"/>; null for a session that only edits (<c>runScripts: false</c>): nothing runs while a scene is edited.
    /// </summary>
    public BehaviourHost? Behaviours { get; }

    /// <summary>Starts the behaviours of the world and connects them to the physics: <c>on_fixed_update</c> before each step, the contact and sensor callbacks as they are reported.</summary>
    private static BehaviourHost StartBehaviours(LuauVm vm, World world, PhysicsWorld physics)
    {
        var host = new BehaviourHost(vm, world);
        _ = physics.Stepping.Connect(host.FixedUpdate);
        _ = physics.Collided.Connect((first, second, contact) => host.ContactBegan(first, second, contact.Point, contact.Normal, contact.Speed, contact.FirstSurface, contact.SecondSurface));
        _ = physics.ContactEnded.Connect(host.ContactEnded);
        _ = physics.SensorEntered.Connect(host.SensorEntered);
        _ = physics.SensorExited.Connect(host.SensorExited);

        // Bodies of Rigidbody and Collider components report their contacts only when a behaviour listens (a trigger always reports).
        physics.EventInterest = host.WantsContactEvents;
        host.ContactInterestChanged += physics.RefreshEvents;
        return host;
    }

    /// <summary>
    /// Makes the behaviour components of the world match their modules (the modules are loaded to read their properties): what an editor does after it opened a scene and when a module's file changed, so that the
    /// Inspector shows the properties the module declares now. Nothing runs. Returns how many components were looked at.
    /// </summary>
    public int RefreshBehaviours() => BehaviourModules.Refresh(World);

    /// <summary>
    /// The behaviour modules: loaded to show their properties, and by <see cref="Behaviours"/> to run them. A session that only edits reads them in a VM of its own that has no world, physics, audio, UI or saves
    /// (<see cref="BehaviourModules.Bare"/>): the top-level code of a module must not act on what is being edited.
    /// </summary>
    public BehaviourModules BehaviourModules => DeclarationVm?.Behaviours ?? _vm.Behaviours;

    /// <summary>The VM that reads behaviour declarations in a session that only edits, or null (the game's own VM reads them when scripts run).</summary>
    internal LuauVm? DeclarationVm { get; }

    /// <summary>The physics of <see cref="World"/>, the scripts' <c>physics</c> global.</summary>
    public PhysicsWorld Physics { get; }

    /// <summary>Makes the physics world scripts see as <c>physics</c> (the engine owns it: it lives until the session ends).</summary>
    private static PhysicsWorld InstallPhysics(LuauVm vm, World world)
    {
        var physics = new PhysicsWorld(world);
        physics.Adopt();
        vm.SetGlobal("physics", physics);
        return physics;
    }

    /// <summary>The navigation meshes of <see cref="World"/>, the scripts' <c>navigation</c> global.</summary>
    public NavigationSystem Navigation { get; }

    /// <summary>Makes the navigation system scripts see as <c>navigation</c> (the engine owns it: it lives until the session ends). It bakes from <paramref name="physics"/> and reads <c>.wnav</c> files from <paramref name="files"/>.</summary>
    private static NavigationSystem InstallNavigation(LuauVm vm, World world, PhysicsWorld physics, VirtualFileSystem files, ContentLoader content)
    {
        var navigation = new NavigationSystem(world, physics, files, content);
        navigation.Adopt();
        vm.SetGlobal("navigation", navigation);
        return navigation;
    }

    /// <summary>The router behind the scripts' <c>input</c> global: <see cref="InputDevices"/> feeds it, the scripts define the actions on its map.</summary>
    public InputActionRouter Input { get; }

    /// <summary>Makes the router and map that scripts see as <c>input</c> (the engine owns them: they live until the session ends).</summary>
    private static InputActionRouter InstallInput(LuauVm vm)
    {
        var router = new InputActionRouter { Map = new InputActionMap() };
        router.Adopt();
        vm.SetGlobal("input", router);
        return router;
    }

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

                // A model whose file changed is read again by the renderer (the importer ran first: the loader looks at its index again).
                ModelLibrary library = models;
                reloader.AssetsChanged += paths =>
                {
                    content.Refresh();
                    foreach (string changed in paths)
                    {
                        try
                        {
                            if (library.Reload(changed))
                            {
                                Log.Info("HotReload", $"model {changed} reloaded");
                            }
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            Log.Error("HotReload", $"model {changed} not reloaded, the old one stays: {e.Message}");
                        }

                        try
                        {
                            if (environments.Reload(changed))
                            {
                                Log.Info("HotReload", $"environment map {changed} reloaded");
                            }
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            Log.Error("HotReload", $"environment map {changed} not reloaded, the old one stays: {e.Message}");
                        }

                        try
                        {
                            if (textures.Reload(changed))
                            {
                                Log.Info("HotReload", $"texture {changed} reloaded");
                            }
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            Log.Error("HotReload", $"texture {changed} not reloaded, the old one stays: {e.Message}");
                        }

                        ReloadEffect(effects, changed);
                        ReloadTerrain(terrain, changed);
                        try
                        {
                            int updatedMaterials = materials.ReloadByTexture(changed);
                            if (updatedMaterials > 0)
                            {
                                Log.Info("HotReload", $"reloaded {updatedMaterials} material(s) using {changed}");
                            }
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            Log.Error("HotReload", $"material texture {changed} not reloaded, the old one stays: {e.Message}");
                        }
                    }
                };
                // A prefab file that changed is read again, and its instances in the world follow it (in place, with what they changed kept): this runs where the reload is polled, a frame boundary.
                World followed = world;
                reloader.DocumentsChanged += paths =>
                {
                    content.Refresh();
                    ReloadPrefabs(followed, paths);
                    foreach (string changed in paths)
                    {
                        ReloadEffect(effects, changed);
                        ReloadTerrain(terrain, changed);
                        if (models.Skeletons.Reload(changed))
                        {
                            Log.Info("HotReload", $"skeleton {changed} reloaded");
                        }

                        if (models.AnimationGraphs.Reload(changed))
                        {
                            Log.Info("HotReload", $"animation graph {changed} reloaded");
                        }

                        try
                        {
                            if (materials.Reload(changed))
                            {
                                Log.Info("HotReload", $"material {changed} reloaded");
                            }
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            Log.Error("HotReload", $"material {changed} not reloaded, the old one stays: {e.Message}");
                        }
                    }
                };
                reloader.PagesChanged += parts.Ui.ReloadPages;
                Log.Info("Runtime", "Watching for changes: scripts that were required, UI pages, definitions and assets are reloaded when their files change.");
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
