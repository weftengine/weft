using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;

namespace Weft.Runtime;

internal enum RuntimeCommand
{
    /// <summary>No command: run the game next to the program (its <c>game.wgam</c> and <c>data/*.wpak</c>).</summary>
    Launch,

    /// <summary><c>--smoke</c>: load every native library and run the smoke tests.</summary>
    Smoke,
    Help,

    /// <summary><c>--version</c>: print the engine's version and exit.</summary>
    Version,

    /// <summary>Run the <c>*.test.luau</c> files under a folder.</summary>
    LuauTest,

    /// <summary>Run a script in a world, for some frames.</summary>
    Run,

    /// <summary>Run a game folder: its packages and mods, in a world.</summary>
    Game,

    /// <summary>Write the Luau type definitions.</summary>
    LuauDefs,

    /// <summary>Write the Luau API as Markdown pages.</summary>
    LuauDocs,

    /// <summary>Pack the files of a folder.</summary>
    Pack,

    /// <summary>Import the assets of a folder into the engine's formats.</summary>
    Import,

    /// <summary>List the GPUs of every graphics API and whether the engine can use each.</summary>
    GpuInfo,

    /// <summary>Publish a mod folder as a Steam Workshop item (or update one).</summary>
    WorkshopUpload,

    /// <summary>Write a binary artifact, a cooked XML file or a pack as text.</summary>
    Dump,

    /// <summary>Export a game folder: the runtime for a platform, the game's packs and its manifest, in a folder that runs on its own.</summary>
    Export,
}

/// <summary>The command line of the runtime, parsed by hand so that it stays trim- and AOT-safe.</summary>
internal sealed class RuntimeOptions
{
    public const string Usage = """
        Usage: Weft.Runtime [command]

          (no command)                         run the game next to the program: the game.wgam and data/*.wpak beside it (in ../Resources of a macOS app); other arguments it does not know are ignored
                                               it takes --user, --headless, --frames, --size, --gpu, --screenshot, --overlay and --path-trace as --game does
          --smoke                              load the native libraries and run the smoke tests
          --luau-test <folder> [--luau-filter <text>]
                                               run the *.test.luau files under the folder; exit code 1 if any fails
          --run <file.luau> [--frames <n>]     run a script with a `world` global, in a window until it is closed (Esc), or for n frames
          --game <folder> [--user <folder>]    run a game: the folder is res://, its packages (res://packages/*) and the player's mods (user://mods) load and their scripts
                                               run in a world, then as --run does (--user: the folder of the player's files, default: the platform's for the game's name)
          --watch                              with --game: reload what changes while it runs (scripts that were required, definitions, assets); res:// becomes writable for re-imports
          --debug                              with --game: start the Luau debugger's server, on 127.0.0.1:4711 (Debug Adapter Protocol: VS Code, Neovim, Zed, JetBrains attach to it). Off unless asked for; local only
          --debug-port <n>                     with --game: the same, on port n (0: any free port, printed in the log)
          --debug-wait                         with --game: the same, and the game's first script waits until a debugger has attached and finished its setup (so a breakpoint in startup code stops)
          --headless                           with --run or --game: no window and no GPU, n frames (default 1) of the world and the scripts' gui functions
          --server                             with --game: a dedicated server: no window, no GPU, no sound, no Steam, and no end until Ctrl+C or game.quit() (or --frames n); the game's scripts see game.is_dedicated_server() and host the session
                                               with replication:host(port) (implies --headless)
          --host <port>                        with --game: ask the game to host a replication session on the port (0: any free one): game.host_port(); the engine hosts if no script does
          --connect <host:port>                with --game: ask the game to join a replication server: game.join_address(); the engine joins if no script does. With --headless it runs in real time until stopped
          --scene <file.wscn>                  with --game: start from this scene file instead of the entry scene of game.wgam
          --net-lag <ms> / --net-loss <0-1>    with --game: delay or drop what this program sends, to try a bad network
          --exit-on-disconnect                 with --connect: quit when the server is gone
          --screenshot <file.png>              with --headless (--run or --game): render the last frame, over the cleared background, to this image (its folder is created)
          --record <folder> [--record-every <n>]
                                               with --headless (--run or --game): render every n-th frame (default 1) as frame-000000.png, frame-000001.png and so on in this folder (created), for video or GIFs; --screenshot still writes the last frame
          --path-trace <samples>               with --headless --screenshot: render the image with the path tracer, a reference of the scene's light (ray-traced global illumination, soft shadows): the game's time stops once the
                                               models are loaded and the frames add samples until every pixel has this many (--frames is then the most frames it runs; default: samples + 32); needs a GPU with ray queries
          --size <w>x<h>                       the window or the image (default 1280x720)
          --overlay                            draw the dev overlay in --screenshot images; in the window, a game run with --game or --run always has it (F1 toggles it) and an exported game has it only with this
          --gpu <name>                         prefer the GPU whose name contains this (WEFT_GPU)
          --pack <folder> <out.wpak> [--split-mb <n>] [--level <1-22>] [--base <pack>]...
                                               pack the files of a folder (encrypted when WEFT_PACK_KEY is set); with --base a patch pack: only what is new or changed, and removals
                                               --cooked: pack the imported artifacts instead of the sources they replace (run --import first)
          --export <game folder> <out folder> --target <rid> [--cooked] [--runtime <dir>] [--console]
                                               export the game (it has a game.wgam) as a folder that runs on its own: the runtime published for the target (linux-x64, win-x64, osx-arm64, osx-x64),
                                               its native libraries, and the game's files in data/game.wpak (encrypted when WEFT_PACK_KEY is set, which is then also written into the executable)
                                               --cooked: pack the imported artifacts and cooked documents instead of the sources; --runtime: the folder the runtime was published to (default: Bin/publish/runtime); --console: Windows, keep the console window
          --import <folder> [--force]          import the models, images and sounds of a game folder into imported/ (only what changed, unless --force)
          --luau-defs <folder>                 write weft.d.luau, weft-ui.d.ts (game global in JS pages) and the engine's Luau modules
          --luau-docs <folder>                 write the Luau API as Markdown pages (the Manual's API reference)
          --workshop-upload <mod folder> [--item <id>] [--title <text>] [--description <text>] [--preview <image>] [--visibility private|friends|unlisted|public] [--tags <a,b>] [--note <text>] [--confirm]
                                               publish a mod folder (it has a mod.wmod) as a Steam Workshop item of the game in ./steam_appid.txt, or update --item; without --confirm it only says what it would do
          --dump <file> [--ktx2 <out.ktx2>]    write an artifact as text: a .wmdl, .wshd, .wtex, .wsnd or any other file on the common container (header, UID, import hash, blocks with their CRCs, META), cooked XML as XML, a .wpak as its list of files; for a .wtex, --ktx2 also writes it as a KTX 2 file
          --gpu-info                           list the GPUs of Vulkan and Metal, one line each: `vulkan: <name> (<kind>, <api>) ok` or `... unusable: <reasons>`
          --version                            print the engine's version, the commit it was built from, the platform and whether the program is CoreCLR or NativeAOT
          --help

        Exit codes: 0 fine, 1 bad arguments or failed tests, 2 a script or the engine failed, 3 Vulkan validation errors.
        """;

    public RuntimeCommand Command { get; private set; } = RuntimeCommand.Launch;

    /// <summary>With no command, when the game is next to the program: the arguments the runtime does not know (Steam passes <c>+connect_lobby 1</c>), which are left alone.</summary>
    public List<string> Ignored { get; } = [];

    /// <summary>True when <c>--size</c> was given, which wins over the window of <c>game.wgam</c>.</summary>
    public bool SizeGiven { get; private set; }

    /// <summary>The window starts fullscreen (from <c>game.wgam</c>).</summary>
    public bool Fullscreen { get; private set; }

    /// <summary>The window can be resized (from <c>game.wgam</c>).</summary>
    public bool Resizable { get; private set; } = true;

    /// <summary>Takes the window of <c>game.wgam</c> as the defaults: the size unless <c>--size</c> was given, and whether it is fullscreen and resizable.</summary>
    public void ApplyWindow(Weft.Content.Packages.GameWindow window)
    {
        if (!SizeGiven)
        {
            Width = window.Width;
            Height = window.Height;
        }

        Fullscreen = window.Fullscreen;
        Resizable = window.Resizable;
    }

    /// <summary>The folder or file the command works on.</summary>
    public string Path { get; private set; } = "";

    /// <summary>With --pack: the pack to write.</summary>
    public string Output { get; private set; } = "";

    /// <summary>With --dump of a <c>.wtex</c>: the KTX 2 file to write as well (null writes none).</summary>
    public string? Ktx2Output { get; private set; }

    /// <summary>With --pack: the size at which a pack continues in a new part, in megabytes.</summary>
    public long SplitMegabytes { get; private set; } = 1536;

    /// <summary>With --pack: the zstd level.</summary>
    public int Level { get; private set; } = 12;

    /// <summary>With --pack: the packs the game has already, for a patch pack.</summary>
    public List<string> Bases { get; } = [];

    /// <summary>With --host: the port the game is asked to host on (null: not asked).</summary>
    public int? HostPort { get; private set; }

    /// <summary>With --connect: the server the game is asked to join.</summary>
    public string? Connect { get; private set; }

    /// <summary>With --scene: the scene file the game starts from.</summary>
    public string? SceneFile { get; private set; }

    /// <summary>With --net-lag: milliseconds added to what this program sends.</summary>
    public int NetLag { get; private set; }

    /// <summary>With --net-loss: the fraction of what this program sends that is dropped.</summary>
    public float NetLoss { get; private set; }

    /// <summary>With --exit-on-disconnect: quit when the server is gone.</summary>
    public bool ExitOnDisconnect { get; private set; }

    /// <summary>With --game: reload files that change while the game runs.</summary>
    public bool Watch { get; private set; }

    /// <summary>With --debug, --debug-port or --debug-wait: the port of the Luau debugger's server (null: no debugger).</summary>
    public int? DebugPort { get; private set; }

    /// <summary>With --debug-wait: the game's first script waits for a debugger.</summary>
    public bool DebugWait { get; private set; }

    /// <summary>The default port of the debugger's server.</summary>
    public const int DefaultDebugPort = 4711;

    /// <summary>With --export: the runtime identifier to export for.</summary>
    public string? Target { get; private set; }

    /// <summary>With --export: the folder of the runtime published for the target (null looks for one).</summary>
    public string? RuntimeDirectory { get; private set; }

    /// <summary>With --export: Windows keeps the console subsystem.</summary>
    public bool Console { get; private set; }

    /// <summary>With --pack or --export: pack imported artifacts instead of their sources.</summary>
    public bool Cooked { get; private set; }

    /// <summary>With --import: import everything again.</summary>
    public bool Force { get; private set; }

    /// <summary>With --game: where user:// is.</summary>
    public string? UserFolder { get; private set; }

    public string? Filter { get; private set; }

    /// <summary>How many frames to run; null runs a window until it is closed and one frame without.</summary>
    public int? Frames { get; private set; }

    public bool Headless { get; private set; }

    /// <summary>A dedicated server (<c>--server</c>): headless, in real time, until it is stopped.</summary>
    public bool Server { get; private set; }

    public int Width { get; private set; } = 1280;

    public int Height { get; private set; } = 720;

    public string? Screenshot { get; private set; }

    /// <summary>With --headless: the folder every <see cref="RecordEvery"/>-th frame is written to, as numbered PNGs; null records nothing.</summary>
    public string? RecordFolder { get; private set; }

    /// <summary>With --record: how many frames pass between two images (1 writes every frame).</summary>
    public int RecordEvery { get; private set; } = 1;

    private bool RecordEveryGiven { get; set; }

    public string? Gpu { get; private set; }

    public bool Overlay { get; private set; }

    /// <summary>Whether a window has the dev overlay, and F1 its key: while a game is made, always; in an exported one, where a player would meet it and F1 is the game's own key, only with --overlay.</summary>
    public bool WindowHasOverlay => Overlay || Command != RuntimeCommand.Launch;

    /// <summary>With --headless --screenshot: the samples per pixel the path tracer renders the image with; null renders it as the game is drawn.</summary>
    public int? PathTraceSamples { get; private set; }

    /// <summary>The most samples per pixel --path-trace takes.</summary>
    public const int MaxPathTraceSamples = 1 << 24;

    /// <summary>With --workshop-upload: the item to update (null makes a new one), its title, description, preview image, visibility, tags and change note.</summary>
    public string? WorkshopItem { get; private set; }

    public string? WorkshopTitle { get; private set; }

    public string? WorkshopDescription { get; private set; }

    public string? WorkshopPreview { get; private set; }

    public string? WorkshopVisibility { get; private set; }

    public List<string> WorkshopTags { get; } = [];

    public string? WorkshopNote { get; private set; }

    /// <summary>With --workshop-upload: really upload (otherwise the command only describes the upload).</summary>
    public bool Confirm { get; private set; }

    /// <summary>Reads the command line.</summary>
    /// <param name="gameNextToProgram">A game (a <c>game.wgam</c>) is next to the program. Then, with no command, arguments that are not the runtime's are collected in <see cref="Ignored"/> instead of being an error: Steam appends <c>+connect_lobby</c> to the command line of a game it starts for an invitation, and an old macOS adds <c>-psn_…</c>.</param>
    public static bool TryParse(string[] args, out RuntimeOptions options, out string? problem, bool gameNextToProgram = false)
    {
        options = new RuntimeOptions();
        problem = null;
        string? firstUnknown = null;
        var unknown = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            switch (argument)
            {
                case "--help" or "-h" or "/?":
                    options.Command = RuntimeCommand.Help;
                    break;
                case "--version":
                    options.Command = RuntimeCommand.Version;
                    break;
                case "--smoke":
                    options.Command = RuntimeCommand.Smoke;
                    break;
                case "--luau-test":
                    options.Command = RuntimeCommand.LuauTest;
                    if (!TryValue(args, ref i, out string folder, out problem))
                    {
                        return false;
                    }

                    options.Path = folder;
                    break;
                case "--luau-filter":
                    if (!TryValue(args, ref i, out string filter, out problem))
                    {
                        return false;
                    }

                    options.Filter = filter;
                    break;
                case "--run":
                    options.Command = RuntimeCommand.Run;
                    if (!TryValue(args, ref i, out string file, out problem))
                    {
                        return false;
                    }

                    options.Path = file;
                    break;
                case "--game":
                    options.Command = RuntimeCommand.Game;
                    if (!TryValue(args, ref i, out string game, out problem))
                    {
                        return false;
                    }

                    options.Path = game;
                    break;
                case "--pack":
                    options.Command = RuntimeCommand.Pack;
                    if (i + 2 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || args[i + 2].StartsWith("--", StringComparison.Ordinal))
                    {
                        problem = "--pack needs a folder and the pack file to write.";
                        return false;
                    }

                    options.Path = args[++i];
                    options.Output = args[++i];
                    break;
                case "--export":
                    options.Command = RuntimeCommand.Export;
                    if (i + 2 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || args[i + 2].StartsWith("--", StringComparison.Ordinal))
                    {
                        problem = "--export needs the game folder and the folder to export into.";
                        return false;
                    }

                    options.Path = args[++i];
                    options.Output = args[++i];
                    break;
                case "--target":
                    if (!TryValue(args, ref i, out string exportTarget, out problem))
                    {
                        return false;
                    }

                    options.Target = exportTarget;
                    break;
                case "--runtime":
                    if (!TryValue(args, ref i, out string runtimeFolder, out problem))
                    {
                        return false;
                    }

                    options.RuntimeDirectory = runtimeFolder;
                    break;
                case "--console":
                    options.Console = true;
                    break;
                case "--import":
                    options.Command = RuntimeCommand.Import;
                    if (!TryValue(args, ref i, out string importFolder, out problem))
                    {
                        return false;
                    }

                    options.Path = importFolder;
                    break;
                case "--workshop-upload":
                    options.Command = RuntimeCommand.WorkshopUpload;
                    if (!TryValue(args, ref i, out string modFolder, out problem))
                    {
                        return false;
                    }

                    options.Path = modFolder;
                    break;
                case "--item":
                    if (!TryValue(args, ref i, out string item, out problem))
                    {
                        return false;
                    }

                    options.WorkshopItem = item;
                    break;
                case "--title":
                    if (!TryValue(args, ref i, out string title, out problem))
                    {
                        return false;
                    }

                    options.WorkshopTitle = title;
                    break;
                case "--description":
                    if (!TryValue(args, ref i, out string description, out problem))
                    {
                        return false;
                    }

                    options.WorkshopDescription = description;
                    break;
                case "--preview":
                    if (!TryValue(args, ref i, out string preview, out problem))
                    {
                        return false;
                    }

                    options.WorkshopPreview = preview;
                    break;
                case "--visibility":
                    if (!TryValue(args, ref i, out string visibility, out problem))
                    {
                        return false;
                    }

                    if (visibility is not ("private" or "friends" or "unlisted" or "public"))
                    {
                        problem = $"--visibility expects private, friends, unlisted or public, not '{visibility}'.";
                        return false;
                    }

                    options.WorkshopVisibility = visibility;
                    break;
                case "--tags":
                    if (!TryValue(args, ref i, out string tags, out problem))
                    {
                        return false;
                    }

                    options.WorkshopTags.AddRange(tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--note":
                    if (!TryValue(args, ref i, out string note, out problem))
                    {
                        return false;
                    }

                    options.WorkshopNote = note;
                    break;
                case "--confirm":
                    options.Confirm = true;
                    break;
                case "--watch":
                    options.Watch = true;
                    break;
                case "--debug":
                    options.DebugPort ??= DefaultDebugPort;
                    break;
                case "--debug-wait":
                    options.DebugPort ??= DefaultDebugPort;
                    options.DebugWait = true;
                    break;
                case "--debug-port":
                    if (!TryValue(args, ref i, out string debugPort, out problem))
                    {
                        return false;
                    }

                    if (!int.TryParse(debugPort, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port > 65535)
                    {
                        problem = $"--debug-port expects a port from 0 to 65535, not '{debugPort}'.";
                        return false;
                    }

                    options.DebugPort = port;
                    break;
                case "--cooked":
                    options.Cooked = true;
                    break;
                case "--force":
                    options.Force = true;
                    break;
                case "--split-mb":
                    if (!TryValue(args, ref i, out string split, out problem))
                    {
                        return false;
                    }

                    if (!long.TryParse(split, NumberStyles.None, CultureInfo.InvariantCulture, out long megabytes) || megabytes == 0)
                    {
                        problem = $"--split-mb expects a number of megabytes, not '{split}'.";
                        return false;
                    }

                    options.SplitMegabytes = megabytes;
                    break;
                case "--level":
                    if (!TryValue(args, ref i, out string level, out problem))
                    {
                        return false;
                    }

                    if (!int.TryParse(level, NumberStyles.None, CultureInfo.InvariantCulture, out int zstdLevel) || zstdLevel is < 1 or > 22)
                    {
                        problem = $"--level expects 1 to 22, not '{level}'.";
                        return false;
                    }

                    options.Level = zstdLevel;
                    break;
                case "--base":
                    if (!TryValue(args, ref i, out string basePack, out problem))
                    {
                        return false;
                    }

                    options.Bases.Add(basePack);
                    break;
                case "--user":
                    if (!TryValue(args, ref i, out string user, out problem))
                    {
                        return false;
                    }

                    options.UserFolder = user;
                    break;
                case "--dump":
                    options.Command = RuntimeCommand.Dump;
                    if (!TryValue(args, ref i, out string dumpFile, out problem))
                    {
                        return false;
                    }

                    options.Path = dumpFile;
                    break;
                case "--ktx2":
                    if (!TryValue(args, ref i, out string ktx2Output, out problem))
                    {
                        return false;
                    }

                    options.Ktx2Output = ktx2Output;
                    break;
                case "--gpu-info":
                    options.Command = RuntimeCommand.GpuInfo;
                    break;
                case "--luau-defs":
                    options.Command = RuntimeCommand.LuauDefs;
                    if (!TryValue(args, ref i, out string target, out problem))
                    {
                        return false;
                    }

                    options.Path = target;
                    break;
                case "--luau-docs":
                    options.Command = RuntimeCommand.LuauDocs;
                    if (!TryValue(args, ref i, out string docsTarget, out problem))
                    {
                        return false;
                    }

                    options.Path = docsTarget;
                    break;
                case "--frames":
                    if (!TryValue(args, ref i, out string count, out problem))
                    {
                        return false;
                    }

                    if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int frames))
                    {
                        problem = $"--frames expects a number of frames, not '{count}'.";
                        return false;
                    }

                    options.Frames = frames;
                    break;
                case "--host":
                    if (!TryValue(args, ref i, out string hostPort, out problem))
                    {
                        return false;
                    }

                    if (!int.TryParse(hostPort, NumberStyles.None, CultureInfo.InvariantCulture, out int asked) || asked > 65535)
                    {
                        problem = "--host takes a port from 0 to 65535.";
                        return false;
                    }

                    options.HostPort = asked;
                    break;
                case "--connect":
                    if (!TryValue(args, ref i, out string address, out problem))
                    {
                        return false;
                    }

                    options.Connect = address;
                    break;
                case "--scene":
                    if (!TryValue(args, ref i, out string scene, out problem))
                    {
                        return false;
                    }

                    options.SceneFile = scene;
                    break;
                case "--net-lag":
                    if (!TryValue(args, ref i, out string lag, out problem))
                    {
                        return false;
                    }

                    if (!int.TryParse(lag, NumberStyles.None, CultureInfo.InvariantCulture, out int milliseconds) || milliseconds > 5000)
                    {
                        problem = "--net-lag takes milliseconds from 0 to 5000.";
                        return false;
                    }

                    options.NetLag = milliseconds;
                    break;
                case "--net-loss":
                    if (!TryValue(args, ref i, out string loss, out problem))
                    {
                        return false;
                    }

                    if (!float.TryParse(loss, NumberStyles.Float, CultureInfo.InvariantCulture, out float fraction) || fraction is not (>= 0 and <= 1))
                    {
                        problem = "--net-loss takes a fraction from 0 to 1.";
                        return false;
                    }

                    options.NetLoss = fraction;
                    break;
                case "--exit-on-disconnect":
                    options.ExitOnDisconnect = true;
                    break;
                case "--headless":
                    options.Headless = true;
                    break;
                case "--server":
                    options.Server = true;
                    options.Headless = true;
                    break;
                case "--overlay":
                    options.Overlay = true;
                    break;
                case "--path-trace":
                    if (!TryValue(args, ref i, out string traced, out problem))
                    {
                        return false;
                    }

                    if (!int.TryParse(traced, NumberStyles.None, CultureInfo.InvariantCulture, out int samples) || samples < 1 || samples > MaxPathTraceSamples)
                    {
                        problem = $"--path-trace expects a number of samples from 1 to {MaxPathTraceSamples}, not '{traced}'.";
                        return false;
                    }

                    options.PathTraceSamples = samples;
                    break;
                case "--screenshot":
                    if (!TryValue(args, ref i, out string screenshot, out problem))
                    {
                        return false;
                    }

                    options.Screenshot = screenshot;
                    break;
                case "--record":
                    if (!TryValue(args, ref i, out string record, out problem))
                    {
                        return false;
                    }

                    options.RecordFolder = record;
                    break;
                case "--record-every":
                    if (!TryValue(args, ref i, out string every, out problem))
                    {
                        return false;
                    }

                    if (!int.TryParse(every, NumberStyles.None, CultureInfo.InvariantCulture, out int step) || step < 1)
                    {
                        problem = $"--record-every expects a number of frames of at least 1, not '{every}'.";
                        return false;
                    }

                    options.RecordEvery = step;
                    options.RecordEveryGiven = true;
                    break;
                case "--gpu":
                    if (!TryValue(args, ref i, out string gpu, out problem))
                    {
                        return false;
                    }

                    options.Gpu = gpu;
                    break;
                case "--size":
                    if (!TryValue(args, ref i, out string size, out problem))
                    {
                        return false;
                    }

                    string[] parts = size.Split('x');
                    if (parts.Length != 2
                        || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width)
                        || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height)
                        || width < 16 || height < 16)
                    {
                        problem = "--size needs <width>x<height>, at least 16x16.";
                        return false;
                    }

                    options.Width = width;
                    options.Height = height;
                    options.SizeGiven = true;
                    break;
                default:
                    firstUnknown ??= argument;
                    unknown.Add(argument);
                    break;
            }
        }

        if (unknown.Count > 0)
        {
            if (options.Command != RuntimeCommand.Launch || !gameNextToProgram)
            {
                problem = $"Unknown argument '{firstUnknown}'.";
                return false;
            }

            options.Ignored.AddRange(unknown);
        }

        if (options.Filter is not null && options.Command != RuntimeCommand.LuauTest)
        {
            problem = "--luau-filter goes with --luau-test.";
            return false;
        }

        if (options.Watch && options.Command != RuntimeCommand.Game)
        {
            problem = "--watch goes with --game.";
            return false;
        }

        if (options.DebugPort is not null && options.Command is not (RuntimeCommand.Game or RuntimeCommand.Launch))
        {
            problem = "--debug, --debug-port and --debug-wait go with --game, or with no command.";
            return false;
        }

        if (options.Cooked && options.Command is not (RuntimeCommand.Pack or RuntimeCommand.Export))
        {
            problem = "--cooked goes with --pack or --export.";
            return false;
        }

        if (options.Command == RuntimeCommand.Export && options.Target is null)
        {
            problem = $"--export needs --target <rid>: {Weft.Export.ExportTarget.SupportedList}.";
            return false;
        }

        if (options.Command != RuntimeCommand.Export && (options.Target is not null || options.RuntimeDirectory is not null || options.Console))
        {
            problem = "--target, --runtime and --console go with --export.";
            return false;
        }

        if (options.Ktx2Output is not null && options.Command != RuntimeCommand.Dump)
        {
            problem = "--ktx2 goes with --dump.";
            return false;
        }

        if (options.Force && options.Command != RuntimeCommand.Import)
        {
            problem = "--force goes with --import.";
            return false;
        }

        if (options.Command != RuntimeCommand.Pack && (options.Bases.Count > 0 || args.Contains("--split-mb") || args.Contains("--level")))
        {
            problem = "--split-mb, --level and --base go with --pack.";
            return false;
        }

        if (options.UserFolder is not null && options.Command is not (RuntimeCommand.Game or RuntimeCommand.Launch))
        {
            problem = "--user goes with --game, or with no command.";
            return false;
        }

        if (options.Command != RuntimeCommand.WorkshopUpload && (options.WorkshopItem is not null || options.WorkshopTitle is not null || options.WorkshopDescription is not null || options.WorkshopPreview is not null
            || options.WorkshopTags.Count > 0 || options.WorkshopNote is not null || options.Confirm || args.Contains("--visibility")))
        {
            problem = "--item, --title, --description, --preview, --visibility, --tags, --note and --confirm go with --workshop-upload.";
            return false;
        }

        bool networked = options.HostPort is not null || options.Connect is not null || options.SceneFile is not null || options.NetLag != 0 || options.NetLoss != 0 || options.ExitOnDisconnect;
        if (networked && options.Command != RuntimeCommand.Game && options.Command != RuntimeCommand.Launch)
        {
            problem = "--host, --connect, --scene, --net-lag, --net-loss and --exit-on-disconnect go with --game (or no command).";
            return false;
        }

        if (options.Server && (options.Command is not (RuntimeCommand.Game or RuntimeCommand.Launch) || options.Screenshot is not null || options.RecordFolder is not null || options.Overlay || options.PathTraceSamples is not null))
        {
            problem = "--server goes with --game (or no command), and takes none of --screenshot, --record, --overlay and --path-trace.";
            return false;
        }

        if (options.Screenshot is not null && !options.Headless)
        {
            problem = "--screenshot goes with --headless.";
            return false;
        }

        if ((options.RecordFolder is not null || options.RecordEveryGiven) && (!options.Headless || options.RecordFolder is null))
        {
            problem = "--record <folder> and --record-every go together, with --headless.";
            return false;
        }

        if (options.PathTraceSamples is not null && (!options.Headless || options.Screenshot is null))
        {
            problem = "--path-trace goes with --headless and --screenshot.";
            return false;
        }

        if (options.Command is not (RuntimeCommand.Run or RuntimeCommand.Game or RuntimeCommand.Launch) && (options.Headless || options.Screenshot is not null || options.RecordFolder is not null || options.Overlay || options.Gpu is not null || options.Frames is not null || options.PathTraceSamples is not null))
        {
            problem = "--headless, --frames, --screenshot, --record, --overlay, --path-trace and --gpu go with --run, --game or no command.";
            return false;
        }

        return true;
    }

    private static bool TryValue(string[] args, ref int index, out string value, out string? problem)
    {
        problem = null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = "";
            problem = $"{args[index]} needs a value.";
            return false;
        }

        value = args[++index];
        return true;
    }
}
