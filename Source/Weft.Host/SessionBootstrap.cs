using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Weft.Audio;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Localization;
using Weft.Content.Packages;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Ecs;
using Weft.Input;
using Weft.Navigation;
using Weft.Network;
using Weft.Network.Replication;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;
using Weft.Scripting;
using Weft.Steam;
using Weft.UI;

namespace Weft.Host;

/// <summary>Library registration, subsystem installers, and scene asset wiring for <see cref="ScriptSession"/>.</summary>
internal static class SessionBootstrap
{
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

    public static void InstallPhysicsAssets(World world, PhysicsWorld physics, NavigationSystem navigation, ModelLibrary models, AssetLibrary assets, AnimationSystem animation)
    {
        assets.RegisterPhysicsMaterialType(world);
        physics.Assets = new SessionPhysicsAssets(world, models, assets);
        animation.PoseModifier = new RagdollAnimation(physics, world);
        animation.RootMotionMover = new CharacterMotion(world, physics, navigation);
        animation.FootGround = new PhysicsGround(world, physics);
    }

    public static AssetLibrary InstallAssets(LuauVm vm, ContentLoader content, PackageSet? packages = null)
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

    public static void InstallTestAssets(LuauVm vm, string folder)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder, writable: false));
        var schemas = new Weft.Content.Xml.SchemaSet();
        if (System.IO.Directory.Exists(System.IO.Path.Combine(folder, "schemas")))
        {
            schemas.LoadFolder(files, "res://schemas");
        }

        var assets = new AssetLibrary(new ContentLoader(files).Assets, () => schemas);
        assets.Adopt();
        vm.SetGlobal("assets", assets);
    }

    public static void RegisterLibraries()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(ImGuiLibrary).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(InputActionMap).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(PhysicsWorld).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(NavigationSystem).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(AudioSystem).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(SteamSystem).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(NetSystem).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(ModelLibrary).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(MaterialLibrary).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(AnimationSystem).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(UiSystem).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(GameLibrary).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(LocalizationLibrary).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(SaveSystem).Module.ModuleHandle);

        LuauVm.RegisterVariadicValues("UiElement", "post", minArgs: 1, maxArgs: 2, maxDepth: 64, context: "to a UI page", allowBuffer: false,
            declaration: "function post(self, name: string, value: any): ()");
        LuauVm.RegisterVariadicStrings("UiClassList", "add", maxArgs: 64, declaration: "function add(self, ...: string): ()");
        LuauVm.RegisterVariadicStrings("UiClassList", "remove", maxArgs: 64, declaration: "function remove(self, ...: string): ()");
    }

    public static void RegisterSceneSupport(World world, VirtualFileSystem files, ModelLibrary models, MaterialLibrary materials, EnvironmentLibrary environments, TextureLibrary textures, EffectLibrary effects, TerrainLibrary terrain, NavigationSystem navigation, UiSystem ui, AssetDatabase assets)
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

    public static void InstallPanels(World world, UiSystem ui, PhysicsWorld physics) =>
        _ = new UiPanels(world, ui)
        {
            Blocked = (from, direction, distance, panel) => distance > 0f && physics.Raycast(from, direction, distance, ignore: panel).Hit,
        };

    public static SettingsStore InstallSettings(LuauVm vm, SettingsStore settings, InputActionRouter input, AudioSystem audio, EngineSettingDefaults defaults)
    {
        settings.Adopt();
        EngineSettings.Register(settings, defaults);
        settings.Bindings = input.Map;
        EngineSettings.ConnectAudio(settings, audio);
        vm.SetGlobal("settings", settings);
        return settings;
    }

    public static UiSystem InstallUi(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var ui = new UiSystem(files, content);
        ui.Adopt();
        ui.ScriptEnvironments = vm;
        vm.SetGlobal("ui", ui);
        return ui;
    }

    public static ModelLibrary InstallModels(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var models = new ModelLibrary(files, content);
        models.Adopt();
        vm.SetGlobal("models", models);
        return models;
    }

    public static MaterialLibrary InstallMaterials(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var materials = new MaterialLibrary(files, content);
        materials.Adopt();
        vm.SetGlobal("materials", materials);
        return materials;
    }

    public static SaveSystem InstallSaves(LuauVm vm, VirtualFileSystem files, World world, IReadOnlyList<string>? activeMods = null)
    {
        var saves = new SaveSystem(files, world, activeMods);
        saves.Adopt();
        vm.SetGlobal("saves", saves);
        return saves;
    }

    public static LocalizationLibrary InstallLocalization(LuauVm vm, StringTables tables)
    {
        var loc = new LocalizationLibrary(tables);
        loc.Adopt();
        vm.SetGlobal("loc", loc);
        return loc;
    }

    public static AnimationSystem InstallAnimation(LuauVm vm, World world, ModelLibrary models)
    {
        var animation = new AnimationSystem(world, models);
        animation.Adopt();
        vm.SetGlobal("animation", animation);
        return animation;
    }

    public static EffectLibrary InstallEffects(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var effects = new EffectLibrary(files, content);
        effects.Adopt();
        vm.SetGlobal("effects", effects);
        return effects;
    }

    public static TerrainLibrary InstallTerrain(LuauVm vm, World world, VirtualFileSystem files, ContentLoader content)
    {
        var terrain = new TerrainLibrary(files, content) { World = world };
        terrain.Adopt();
        vm.SetGlobal("terrain", terrain);
        return terrain;
    }

    public static ParticleSystem InstallParticles(World world, EffectLibrary effects)
    {
        var particles = new ParticleSystem(world, effects);
        particles.Adopt();
        return particles;
    }

    public static EnvironmentLibrary InstallEnvironments(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var environments = new EnvironmentLibrary(files, content);
        environments.Adopt();
        vm.SetGlobal("environments", environments);
        return environments;
    }

    public static TextureLibrary InstallTextures(LuauVm vm, VirtualFileSystem files, ContentLoader content)
    {
        var textures = new TextureLibrary(files, content);
        textures.Adopt();
        vm.SetGlobal("textures", textures);
        return textures;
    }

    public static SteamSystem InstallSteam(LuauVm vm, SteamOptions options)
    {
        var steam = new SteamSystem(options);
        steam.Adopt();
        vm.SetGlobal("steam", steam);
        return steam;
    }

    public static ReplicationSystem InstallReplication(LuauVm vm, World world, NetSystem net, string gameVersion)
    {
        var replication = new ReplicationSystem(world, net, new ReplicationOptions { GameVersion = gameVersion });
        replication.Adopt();
        vm.SetGlobal("replication", replication);
        return replication;
    }

    private sealed class BehaviourSimulation(BehaviourHost behaviours) : INetSimulation
    {
        public bool Simulates(Entity entity) => behaviours.HasNetTick(entity);
        public void Simulate(Entity entity, ScriptRecord input, float dt) => behaviours.NetTick(entity, input, dt);
    }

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

    public static void JoinOrHost(ReplicationSystem replication, GameStart start)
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

    public static NetSystem InstallNet(LuauVm vm)
    {
        var net = new NetSystem();
        net.Adopt();
        vm.SetGlobal("net", net);
        return net;
    }

    public static AudioSystem InstallAudio(LuauVm vm, World world, PhysicsWorld physics, VirtualFileSystem? files, bool realAudio)
    {
        var audio = new AudioSystem(world, new AudioOptions { Output = realAudio ? AudioOutput.Default : AudioOutput.None }, files) { Physics = physics };
        audio.Adopt();
        vm.SetGlobal("audio", audio);
        return audio;
    }

    public static BehaviourHost StartBehaviours(LuauVm vm, World world, PhysicsWorld physics)
    {
        var host = new BehaviourHost(vm, world);
        _ = physics.Stepping.Connect(host.FixedUpdate);
        _ = physics.Collided.Connect((first, second, contact) => host.ContactBegan(first, second, contact.Point, contact.Normal, contact.Speed, contact.FirstSurface, contact.SecondSurface));
        _ = physics.ContactEnded.Connect(host.ContactEnded);
        _ = physics.SensorEntered.Connect(host.SensorEntered);
        _ = physics.SensorExited.Connect(host.SensorExited);
        physics.EventInterest = host.WantsContactEvents;
        host.ContactInterestChanged += physics.RefreshEvents;
        return host;
    }

    public static PhysicsWorld InstallPhysics(LuauVm vm, World world)
    {
        var physics = new PhysicsWorld(world);
        physics.Adopt();
        vm.SetGlobal("physics", physics);
        return physics;
    }

    public static NavigationSystem InstallNavigation(LuauVm vm, World world, PhysicsWorld physics, VirtualFileSystem files, ContentLoader content)
    {
        var navigation = new NavigationSystem(world, physics, files, content);
        navigation.Adopt();
        vm.SetGlobal("navigation", navigation);
        return navigation;
    }

    public static InputActionRouter InstallInput(LuauVm vm)
    {
        var router = new InputActionRouter { Map = new InputActionMap() };
        router.Adopt();
        vm.SetGlobal("input", router);
        return router;
    }
}
