using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Packs;
using Weft.Core.Logging;
using Weft.Export;
using Weft.DevTools;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Platform;
using Weft.Rendering.Shaders;
using Weft.Host;
using Weft.Scripting;

namespace Weft.Runtime;

/// <summary>What the runtime does for each of its commands. Exit codes: 0 fine, 1 bad arguments or failed tests, 2 a script or the engine failed.</summary>
internal static class Commands
{
    public static int LuauTest(RuntimeOptions options)
    {
        ScriptSession.RegisterLibraries();
        if (!Directory.Exists(options.Path))
        {
            Console.Error.WriteLine($"{options.Path} is not a folder.");
            return 1;
        }

        // The tests that read assets have a fixture folder beside them (Tests/Luau/fixture): the global `assets` is over it.
        TestRunResult run = LuauTestRunner.Run(options.Path, options.Filter, Console.Out, prepare: (vm, root) =>
        {
            string fixture = System.IO.Path.Combine(root, "fixture");
            if (Directory.Exists(fixture))
            {
                ScriptSession.InstallTestAssets(vm, fixture);
            }
        });
        return run.Success ? 0 : 1;
    }

    public static int Run(RuntimeOptions options)
    {
        bool game = options.Command == RuntimeCommand.Game;
        if (game ? !Directory.Exists(options.Path) : !File.Exists(options.Path))
        {
            Console.Error.WriteLine($"{options.Path} does not exist.");
            return 1;
        }

        string path = System.IO.Path.GetFullPath(options.Path).Replace('\\', '/');
        string name = System.IO.Path.GetFileName(path);
        GameManifest? manifest = null;
        if (game && !TryLoadManifest(path, out manifest))
        {
            return 2;
        }

        return Execute(options, game ? path : null, manifest, name,
            () => game
                ? ScriptSession.StartGame(new GameStart { Folder = options.Path, UserFolder = options.UserFolder, Watch = options.Watch, RealAudio = !options.Headless, RealSteam = !options.Headless, DedicatedServer = options.Server, Debug = DebugStartOf(options), HostPort = options.HostPort, JoinAddress = options.Connect, Scene = SceneText(options) })
                : ScriptSession.Start(path, realAudio: !options.Headless));
    }

    /// <summary>
    /// Runs the game that is next to the program: <paramref name="root"/> holds its <c>game.wgam</c> and its <c>data/*.wpak</c>, and nothing else of the folder is the game's (<see cref="GameStart.PacksOnly"/>).
    /// The window is the manifest's.
    /// </summary>
    /// <param name="key">The key of the packs; null: the one an export wrote into the executable, else the environment's.</param>
    public static int Launch(RuntimeOptions options, string root, PackKey? key = null)
    {
        if (!TryLoadManifest(root, out GameManifest? manifest))
        {
            return 2;
        }

        if (manifest is null)
        {
            Console.Error.WriteLine($"No {GameManifest.FileName} in {root}.");
            return 1;
        }

        // The key an export wrote into the executable (PackKeySlot); without one the session asks the environment (WEFT_PACK_KEY).
        PackKey? packKey;
        try
        {
            packKey = key ?? PackKeySlot.TryRead();
        }
        catch (System.IO.InvalidDataException e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }

        return Execute(options, root, manifest, manifest.Name,
            () => ScriptSession.StartGame(new GameStart { Folder = root, UserFolder = options.UserFolder, RealAudio = !options.Headless, RealSteam = !options.Headless, PacksOnly = true, Key = packKey, DedicatedServer = options.Server, Debug = DebugStartOf(options), HostPort = options.HostPort, JoinAddress = options.Connect, Scene = SceneText(options) }), shipped: true);
    }

    private static string? SceneText(RuntimeOptions options) => options.SceneFile is { } file ? File.ReadAllText(file) : null;

    /// <summary>The debugger of a run that was asked for one (<c>--debug</c>, <c>--debug-port</c>, <c>--debug-wait</c>); null without.</summary>
    private static DebugStart? DebugStartOf(RuntimeOptions options) =>
        options.DebugPort is { } port ? new DebugStart { Port = port, WaitForClient = options.DebugWait, PauseHost = new RuntimePauseHost() } : null;

    /// <summary>The manifest of a game folder (null when there is none); false, with the problems on stderr, when it is wrong.</summary>
    private static bool TryLoadManifest(string folder, out GameManifest? manifest)
    {
        manifest = GameManifest.Load(folder, out IReadOnlyList<string> problems);
        if (problems.Count == 0)
        {
            // A game that names the engines it runs on is refused on any other (game.wgam: engine=">=0.2").
            if (manifest?.CheckEngine() is { } engineProblem)
            {
                Console.Error.WriteLine($"{GameManifest.FileName} of {folder}: {engineProblem}");
                manifest = null;
                return false;
            }

            return true;
        }

        Console.Error.WriteLine($"{GameManifest.FileName} of {folder} is wrong:{Environment.NewLine}{string.Join(Environment.NewLine, problems)}");
        return false;
    }

    /// <summary>The loops of <c>--run</c>, <c>--game</c> and a launch: the window is the manifest's (its name for the title, its size unless <c>--size</c> was given), or the old title of a game without one.</summary>
    private static int Execute(RuntimeOptions options, string? root, GameManifest? manifest, string name, Func<ScriptSession> start, bool shipped = false)
    {
        if (manifest is not null)
        {
            options.ApplyWindow(manifest.Window);
        }

        FileLogSink? logFile = null;
        try
        {
            // A game writes its log into its user folder; a single script (--run) is a dev tool and has none.
            logFile = root is null ? null : RunDiagnostics.Start(ScriptSession.UserDirectoryFor(root, options.UserFolder, manifest), manifest?.Name ?? name, manifest?.Version.ToString());
            ScriptSession.RegisterLibraries();
            using var host = new ImGuiHost();
            using ScriptSession session = start();
            if (session.Steam.RestartRequested)
            {
                return 0; // Steam starts the game again, through itself
            }

            if (options.NetLag != 0 || options.NetLoss != 0)
            {
                _ = session.Net.Simulate(options.NetLag, options.NetLoss);
            }

            if (options.ExitOnDisconnect)
            {
                _ = session.Replication.Left.Connect((_, reason) =>
                {
                    if (!session.Replication.IsServer)
                    {
                        Log.Info("Runtime", $"The server is gone ({reason}): quitting.");
                        GameLibrary.Quit();
                    }
                });
            }

            int frames;
            int result;
            bool recording = options.Screenshot is not null || options.RecordFolder is not null;
            if (options.Server || (options.Headless && !recording && (options.Connect is not null || options.HostPort is not null)))
            {
                result = RuntimeLoop.Server(options, session, out frames);
            }
            else if (!options.Headless)
            {
                result = RuntimeLoop.Windowed(options, host, session, manifest?.Name ?? "Weft: " + name, out frames, manifest, root, shipped);
            }
            else if (options.Screenshot is not null || options.RecordFolder is not null)
            {
                result = RuntimeLoop.Offscreen(options, host, session, out frames);
            }
            else
            {
                result = RuntimeLoop.Headless(options, host, session, out frames);
            }

            Log.Info("Runtime", $"{name}: {frames} frames, {session.World.Frame} run");
            return result;
        }
        catch (ScriptException e)
        {
            return Fail(e, logFile);
        }
        catch (System.Net.Sockets.SocketException e) when (options.DebugPort is { } port)
        {
            return Fail(new IOException($"The Luau debugger could not listen on port {port}: {e.Message} (another game or the editor may use it: choose another with --debug-port)", e), logFile);
        }
        catch (Exception e) when (e is Weft.Graphics.GraphicsException or ShaderCompileException or ContentException or PlatformException or IOException or FormatException)
        {
            return Fail(e, logFile);
        }
        finally
        {
            logFile?.Dispose();
        }
    }

    /// <summary>Says why the run failed, on stderr and in the run's log file (which is still open).</summary>
    private static int Fail(Exception e, FileLogSink? logFile)
    {
        Console.Error.WriteLine(e.Message);
        logFile?.Write(new LogEntry(DateTimeOffset.Now, LogLevel.Error, "Runtime", e.Message));
        return 2;
    }

    /// <summary>
    /// Publishes a mod folder as a Workshop item of the game in <c>./steam_appid.txt</c> (or updates one). It makes something public under the author's Steam account, so without
    /// <c>--confirm</c> it only says what it would send.
    /// </summary>
    public static int WorkshopUpload(RuntimeOptions options)
    {
        string folder = System.IO.Path.GetFullPath(options.Path);
        var upload = new Weft.Steam.WorkshopUpload
        {
            Folder = folder,
            ItemId = options.WorkshopItem,
            Title = options.WorkshopTitle,
            Description = options.WorkshopDescription,
            Preview = options.WorkshopPreview,
            Tags = options.WorkshopTags,
            ChangeNote = options.WorkshopNote,
            Visibility = options.WorkshopVisibility switch
            {
                "friends" => Weft.Steam.WorkshopVisibility.FriendsOnly,
                "unlisted" => Weft.Steam.WorkshopVisibility.Unlisted,
                "public" => Weft.Steam.WorkshopVisibility.Public,
                _ => Weft.Steam.WorkshopVisibility.Private,
            },
        };

        Console.WriteLine($"Workshop upload of {folder}");
        Console.WriteLine($"  item:       {(upload.ItemId is null ? "a new item" : "update " + upload.ItemId)}");
        Console.WriteLine($"  title:      {upload.Title ?? "(unchanged)"}");
        Console.WriteLine($"  visibility: {options.WorkshopVisibility}");
        Console.WriteLine($"  tags:       {(upload.Tags.Count == 0 ? "(none)" : string.Join(", ", upload.Tags))}");
        if (!File.Exists(System.IO.Path.Combine(folder, PackageManifest.FileName)))
        {
            Console.Error.WriteLine($"{folder} has no {PackageManifest.FileName}: it is not a mod folder.");
            return 1;
        }

        if (!options.Confirm)
        {
            Console.WriteLine("Nothing was sent. Add --confirm to upload (the Steam client must be running, with the game's steam_appid.txt in the current folder).");
            return 0;
        }

        ScriptSession.RegisterLibraries();
        using var steam = new Weft.Steam.SteamSystem(new Weft.Steam.SteamOptions { RestartIfNecessary = false });
        if (!steam.IsActive)
        {
            Console.Error.WriteLine(steam.Status);
            return 2;
        }

        Weft.Steam.WorkshopUploadResult? outcome = null;
        steam.UploadWorkshopItem(upload, result => outcome = result);
        DateTime deadline = DateTime.UtcNow.AddMinutes(30);
        string lastStage = "";
        while (outcome is null && DateTime.UtcNow < deadline)
        {
            steam.Update();
            (string stage, ulong sent, ulong total) = steam.UploadProgress();
            if (stage.Length > 0 && stage != lastStage)
            {
                Console.WriteLine($"  {stage}{(total > 0 ? $" ({sent} of {total} bytes)" : "")}");
                lastStage = stage;
            }

            System.Threading.Thread.Sleep(100);
        }

        if (outcome is not { } done)
        {
            Console.Error.WriteLine("Steam did not answer in 30 minutes.");
            return 2;
        }

        Console.WriteLine(done.Ok ? $"Uploaded: workshop item {done.ItemId} (https://steamcommunity.com/sharedfiles/filedetails/?id={done.ItemId})" : $"Failed: {done.Message}");
        if (done.NeedsLegalAgreement)
        {
            Console.WriteLine("Steam asks you to accept the Workshop legal agreement first: https://steamcommunity.com/sharedfiles/workshoplegalagreement");
        }

        return done.Ok ? 0 : 2;
    }

    /// <summary>
    /// Lists the GPUs of each graphics API, one line each, for people and for CI (which runs the Metal tests only when a line says <c>metal: … ok</c>):
    /// <c>vulkan: Name (Discrete, Vulkan 1.3) ok</c>, <c>metal: Name (Integrated, Metal 3, macOS 15.1.0) unusable: tier 2 argument buffers</c>, or <c>metal: unavailable: reason</c>.
    /// </summary>
    public static int GpuInfo()
    {
        foreach (GraphicsBackend backend in new[] { GraphicsBackend.Vulkan, GraphicsBackend.Metal })
        {
            string name = backend.ToString().ToLowerInvariant();
            try
            {
                Weft.Graphics.GpuInfo[] gpus = GraphicsDevice.EnumerateDevices(new GraphicsDeviceOptions { Backend = backend });
                if (gpus.Length == 0)
                {
                    Console.WriteLine($"{name}: unavailable: no GPU found");
                }

                foreach (Weft.Graphics.GpuInfo gpu in gpus)
                {
                    Console.WriteLine($"{name}: {gpu.Name} ({gpu.Kind}, {gpu.Api}) {(gpu.Suitable ? "ok" : "unusable: " + string.Join("; ", gpu.Reasons))}");
                }
            }
            catch (Exception e) when (e is GraphicsException or DllNotFoundException or EntryPointNotFoundException)
            {
                Console.WriteLine($"{name}: unavailable: {e.Message}");
            }
        }

        return 0;
    }

    /// <summary>
    /// Packs the files of a folder (the paths in the pack are relative to it; names that start with a dot are left out). Encrypted when <c>WEFT_PACK_KEY</c> is set. With <c>--base</c> it is a
    /// patch pack: the packs given (in order, with the same key) are what the game has already, and the new pack holds the files that are new or changed, and a removal for each that is gone.
    /// </summary>
    public static int Pack(RuntimeOptions options)
    {
        PackKey? key;
        try
        {
            key = PackKey.FromEnvironment();
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"{PackKey.EnvironmentVariable}: {e.Message}");
            return 1;
        }

        try
        {
            PackReport report = GamePacker.Pack(new PackRequest
            {
                Folder = options.Path,
                Output = options.Output,
                Cooked = options.Cooked,
                Key = key,
                Bases = options.Bases,
                SplitBytes = options.SplitMegabytes * 1024 * 1024,
                CompressionLevel = options.Level,
            });
            Console.WriteLine($"{System.IO.Path.GetFileName(options.Output)}: {report.Added} files ({report.RawBytes / 1024.0 / 1024.0:F1} MiB) in {report.Parts.Count} part(s), {report.PackedBytes / 1024.0 / 1024.0:F1} MiB{(key is null ? "" : ", encrypted")}"
                + (report.CookedDocuments > 0 ? $", {report.CookedDocuments} cooked" : "")
                + (report.TexturesTranscoded + report.TexturesCached > 0 ? $", {report.TexturesTranscoded + report.TexturesCached} textures for the GPU ({report.TexturesTranscoded} transcoded)" : "")
                + (options.Bases.Count > 0 ? $"; {report.Unchanged} unchanged, {report.Removed} removed" : ""));
            return 0;
        }
        catch (ContentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    public static int Import(RuntimeOptions options)
    {
        string folder = System.IO.Path.GetFullPath(options.Path);
        if (!Directory.Exists(folder))
        {
            Console.Error.WriteLine($"{folder} is not a folder.");
            return 1;
        }

        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder, writable: true));
        try
        {
            var importer = new AssetImporter(files, ScriptSession.Importers) { Progress = detail => Console.WriteLine("  " + detail) }; // a model with dozens of textures takes a while: say which one is done
            ImportReport report = importer.Run(options.Force);
            Console.WriteLine($"Imported {report.Imported.Count}, up to date {report.UpToDate.Count}, removed {report.Removed.Count}, failed {report.Failed.Count}.");
            foreach ((string source, string message) in report.Failed)
            {
                Console.Error.WriteLine($"{source}: {message}");
            }

            return report.Success ? 0 : 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    /// <summary>
    /// Writes an artifact as text on the standard output: a file on the common container as its header, UID, import hash, blocks and <c>META</c>; cooked XML as XML; a pack as its list of files
    /// (an encrypted one needs <c>WEFT_PACK_KEY</c>). With <c>--ktx2</c> a <c>.wtex</c> is written as a KTX 2 file too. 0 fine, 1 the file is missing or not valid, 2 it could not be read.
    /// </summary>
    public static int Dump(RuntimeOptions options)
    {
        if (!File.Exists(options.Path))
        {
            Console.Error.WriteLine($"{options.Path} does not exist.");
            return 1;
        }

        try
        {
            if (AssetFormats.Find(options.Path) == AssetFormats.Pack)
            {
                return DumpPack(options.Path);
            }

            string name = System.IO.Path.GetFileName(options.Path);
            byte[] bytes = File.ReadAllBytes(options.Path);
            Weft.Content.Formats.AssetDumpers.Dump(bytes, name, Console.Out);
            return options.Ktx2Output is null ? 0 : WriteKtx2(options.Path, name, bytes, options.Ktx2Output);
        }
        catch (ContentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    /// <summary>Writes the texture in <paramref name="bytes"/> as a KTX 2 file (<c>--dump x.wtex --ktx2 out.ktx2</c>); 1 when it is not a texture or the output is the input.</summary>
    private static int WriteKtx2(string path, string name, byte[] bytes, string output)
    {
        if (System.IO.Path.GetFullPath(output) == System.IO.Path.GetFullPath(path))
        {
            Console.Error.WriteLine("--ktx2 would overwrite the file that is dumped.");
            return 1;
        }

        if (!Weft.Content.Textures.WtexFile.IsWtex(bytes))
        {
            Console.Error.WriteLine($"{name} is not a .wtex texture: --ktx2 writes one as a KTX 2 file.");
            return 1;
        }

        byte[] ktx2 = Weft.Content.Textures.WtexFile.Read(bytes, name).ToKtx2();
        OutputFile.Write(output, ktx2);
        Console.WriteLine();
        Console.WriteLine($"wrote {output} ({ktx2.Length} bytes)");
        return 0;
    }

    private static int DumpPack(string path)
    {
        // The key is only asked for when the pack is encrypted (a pack with no key starts with the plain magic), so that a bad WEFT_PACK_KEY does not stop a plain pack being listed.
        // Nothing here ever prints the key.
        byte[] magic = new byte[4];
        using (FileStream file = File.OpenRead(path))
        {
            file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        }

        PackKey? key = null;
        if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(magic) != AssetFormats.Pack.Magic)
        {
            try
            {
                key = PackKey.FromEnvironment();
            }
            catch (FormatException)
            {
                Console.Error.WriteLine($"{PackKey.EnvironmentVariable} is not a valid key.");
                return 1;
            }
        }

        PackSource pack;
        try
        {
            pack = PackSource.Open(path, key);
        }
        catch (IOException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        using var _ = pack;
        Console.WriteLine($"pack: {pack.Description}, {pack.FileCount} files in {pack.PartCount} part(s){(pack.IsEncrypted ? ", encrypted" : "")}");
        var pending = new Stack<string>();
        pending.Push("");
        var paths = new List<string>();
        var children = new List<(string Name, FileKind Kind)>();
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            children.Clear();
            pack.List(directory, children);
            foreach ((string childName, FileKind kind) in children)
            {
                string child = directory.Length == 0 ? childName : directory + "/" + childName;
                if (kind == FileKind.Directory)
                {
                    pending.Push(child);
                }
                else
                {
                    paths.Add(kind == FileKind.Removed ? child + " (removed)" : child);
                }
            }
        }

        paths.Sort(StringComparer.Ordinal);
        foreach (string file in paths)
        {
            Console.WriteLine("  " + file);
        }

        return 0;
    }

    public static int LuauDefs(RuntimeOptions options)
    {
        ScriptSession.RegisterLibraries();
        Directory.CreateDirectory(options.Path);
        string definitions = System.IO.Path.Combine(options.Path, "weft.d.luau");
        File.WriteAllText(definitions, DefinitionWriter.Write(HostDefinitions()), new UTF8Encoding(false));

        // luau-lsp resolves require("@engine/…") from copies of the engine's modules next to the definitions.
        string engine = System.IO.Path.Combine(options.Path, "engine");
        Directory.CreateDirectory(engine);
        foreach ((string name, string source) in LuauVm.EngineModules)
        {
            string file = System.IO.Path.Combine(engine, name + ".luau");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllText(file, source, new UTF8Encoding(false));
        }

        Log.Info("Runtime", $"Wrote {definitions} and {LuauVm.EngineModules.Count} engine modules");
        return 0;
    }

    public static int LuauDocs(RuntimeOptions options)
    {
        ScriptSession.RegisterLibraries();
        ReferenceWriter.WriteTo(options.Path, HostDefinitions());
        Log.Info("Runtime", $"Wrote the Luau API reference into {options.Path}");
        return 0;
    }

    /// <summary>The globals the host sets in its VMs and the classes it keeps out of the definitions, which <c>--luau-defs</c> and <c>--luau-docs</c> describe.</summary>
    private static DefinitionOptions HostDefinitions() =>
        new DefinitionOptions
        {
            Globals =
            [
                new HostGlobal("world", "World", "The world the script runs in (--run sets it)."),
                new HostGlobal("physics", "PhysicsWorld", "The physics of the world: give entities bodies with `physics:add_body`, ask what is where with `physics:raycast`. It is stepped before the world each frame."),
                new HostGlobal("audio", "AudioSystem", "The game's sound: `audio:load_sound` and the sounds it plays need OpenAL Soft installed (`audio.is_active` says); an entity with the AudioListener component is the ear."),
                new HostGlobal("steam", "SteamSystem", "The game's connection to Steam (the base game only; mods cannot use it): achievements, stats, leaderboards, rich presence, the overlay, cloud saves and Workshop mods. `steam.is_active` says whether Steam is running; when it is not every call does nothing."),
                new HostGlobal("net", "NetSystem", "The game's network (the base game only; mods cannot use it): `net:listen(port)` and `net:connect(address)` make `NetConnection`s, `connection:send(text)` sends, and the signals `connection_requested`, `connected`, `message` and `disconnected` say what happened. `net.is_active` says whether the network library is installed; when it is not every call does nothing."),
                new HostGlobal("replication", "ReplicationSystem", "The game's replication (the base game only; mods cannot use it): the server's world shown to its clients. `replication:host(port)` makes this program the server and `replication:join(address)` a client; an entity with the `Replicated` component on the server appears, with its components, in every client's world. `replication:on(name, fn)` and `replication:call_server`, `call_client` and `call_all` call functions of the other side, `replication:set_owner(entity, peer)` lets a client move an entity. `replication.is_server`, `replication.is_client`, `replication.connections` and the signals `joined`, `left`, `spawned` and `despawned` say what happened; `net:simulate(lag_ms, loss)` tries it on a bad network. When the network library is not installed every call does nothing."),
                new HostGlobal("models", "ModelLibrary", "The models entities draw: `models:load(path)` returns the id to put in a `ModelRenderer` component (the same id for the same path, 0 means none). `models:set_material_slot(world, entity, slot, material)` replaces one material of an entity's model, the slot by name or by index (see `MaterialSlots`). A game with an entity that has the `MainCamera` component is drawn through it; `Light` entities light it."),
                new HostGlobal("materials", "MaterialLibrary", "The `.wmat` materials entities can override on a `ModelRenderer`: `materials:load(path)` returns the id to put in `ModelRenderer.material` (0 uses the model's own materials). `MaterialSlots` overrides them one at a time."),
                new HostGlobal("animation", "AnimationSystem", "Skeletal animation playback and cross-fading: `animation:play(entity, clip)` and `animation:cross_fade(entity, clip, duration)` drive `Animator` components on skinned models."),
                new HostGlobal("loc", "LocalizationLibrary", "Runtime localization and string tables: `loc:tr(id)`, `loc:tr_plural(id, count)`, `loc:tr_format(id, key, value)`, and `loc.language`."),
                new HostGlobal("saves", "SaveSystem", "Save-game slots (`.wsav`): `saves:set(key, val)`, `saves:get(key)`, `saves:save(slot, title)`, `saves:load(slot)`, and slot metadata queries."),
                new HostGlobal("environments", "EnvironmentLibrary", "The environment maps of skies: `environments:load(path)` returns the id to put in the `map` field of a `SkyEnvironment` component with `source` 1 (the same id for the same path, 0 means none). A `SkyEnvironment` with `source` 0 is the atmosphere, coloured by the sun."),
                new HostGlobal("ui", "UiSystem", "The game's user interface: `ui:load_document(path)` loads RML from a file, `ui:create_document()` makes an empty one; documents can carry `<script>`s, `on*` attributes and data models (`ui:open_data_model`); elements are `UiElement`s you make, move and listen to. It is sized to the screen, fed the player's input, and drawn over the picture."),
                new HostGlobal("input", "InputActionRouter", "The player's input as actions: define them on `input.map`, set `input.contexts` each frame, read `input:get_strength(action)` and connect `input.action_fired`."),
                new HostGlobal("settings", "Settings", "The player's settings, kept in `user://settings.xml`: `settings:define(key, spec)` the ones your game or mod needs, `settings:get` and `settings:set` them, and connect `settings.changed`. The engine's own (`window.*`, `graphics.vsync`, `audio.volume`) are defined; a mod can change only `mod.<its id>.*`."),
            ],
            HiddenClasses = [nameof(SmokeActor)],
        };
}
