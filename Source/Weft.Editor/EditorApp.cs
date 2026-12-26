using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core;
using Weft.Core.Diagnostics;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Exporting;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Editor.Panels;
using Weft.Editor.Preview;
using Weft.Editor.Thumbnails;
using Weft.Graphics;
using Weft.Host;
using Weft.Graphics.Shaders;
using Weft.Native.CImGui;
using Weft.Native.ImGuizmo;
using Weft.Platform;
using Weft.Reflection;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;
using Weft.Scripting;
using Weft.UI;
using Weft.Content;

namespace Weft.Editor;

/// <summary>
/// The editor program: a window with a dock space, the panels, the menu and the play controls, over an <see cref="EditorProject"/>. Run as <c>Weft.Editor [game folder] [--user &lt;folder&gt;]</c>; without a
/// folder it shows a start screen, and <b>File &gt; Open project</b> switches to another game in the same process. The layout is saved to <c>imgui.ini</c> in the user's editor folder; the first time (no file) a default one is built.
/// </summary>
public static unsafe class EditorApp
{
    /// <summary>The height of a line of the editor's text in points, before the interface scale of the preferences.</summary>
    internal const float FontSize = 15f;

    public const string Usage = "Usage: Weft.Editor [game folder] [--user <folder>] [--version]";

    /// <summary>The size the window opens at: <paramref name="width"/> by <paramref name="height"/>, or less on a screen that has no room for that (95% of the usable area of the main display), so that the menu bar and the panels are on the screen.</summary>
    private static (int Width, int Height) StartSize(int width, int height)
    {
        Weft.Native.Sdl.Rect usable = default;
        uint display = Weft.Native.Sdl.SDL.GetPrimaryDisplay();
        if (display != 0 && Weft.Native.Sdl.SDL.GetDisplayUsableBounds(display, &usable) && usable.W > 0 && usable.H > 0)
        {
            return (Math.Min(width, usable.W * 95 / 100), Math.Min(height, usable.H * 95 / 100));
        }

        return (width, height);
    }

    public static int Run(string[] args)
    {
        Profiler.Announce("Weft.Editor");
        string? folder = null;
        string? user = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--user" && i + 1 < args.Length)
            {
                user = args[++i];
            }
            else if (args[i] is "-h" or "--help")
            {
                Console.WriteLine(Usage);
                return 0;
            }
            else if (args[i] == "--version")
            {
                Console.WriteLine(Weft.Core.EngineVersion.Describe("Weft Editor"));
                return 0;
            }
            else if (!args[i].StartsWith('-') && folder is null)
            {
                folder = args[i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown argument {args[i]}.\n{Usage}");
                return 1;
            }
        }

        if (folder is not null && !Directory.Exists(folder))
        {
            Console.Error.WriteLine($"{folder} is not a folder.");
            return 1;
        }

        try
        {
            return RunWindow(folder, user);
        }
        catch (Exception e) when (e is ScriptException or ContentException or PlatformException or GraphicsException or ShaderCompileException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    internal static string EditorFolder => Path.Combine(UserFolders.LocalApplicationData, "Weft", "Editor");

    private static int RunWindow(string? gameFolder, string? user)
    {
        Directory.CreateDirectory(EditorFolder);
        var log = new EditorLog { EchoToConsole = true };
        Log.AddSink(log);

        // The editor's own log and crash reports, in its folder (the game being edited has its own when it runs).
        var recent = new RecentLogSink();
        Log.AddSink(recent);
        CrashHandler.Install(Path.Combine(EditorFolder, "crashes"), recent);
        using FileLogSink logFile = RunDiagnostics.Start(EditorFolder, "Weft Editor");
        PlatformHost.Initialize();
        var preferences = EditorPreferences.Open(EditorFolder); // its own file in the editor's folder: never the game's user://settings.xml
        nint ini = Marshal.StringToCoTaskMemUTF8(Path.Combine(EditorFolder, "imgui.ini"));
        try
        {
            (int startWidth, int startHeight) = StartSize(1600, 900);
            using var window = new Window(WindowTitle(gameFolder), startWidth, startHeight, WindowOptions.Resizable | WindowOptions.HighPixelDensity | GraphicsDevice.RequiredWindowOptions());
            _ = EngineIcon.Apply(window); // the Weft mark; a driver without window icons only returns false
            using var device = GraphicsDevice.Create(new GraphicsDeviceOptions { ApplicationName = "Weft editor", Window = window });
            CrashHandler.SetContext("GPU", device.Name);
            using var swapchain = device.CreateSwapchain();
            using var loop = device.CreateFrameLoop(swapchain);
            using var pool = new TransientPool(device);
            ShaderLibrary shaders = ShaderLibrary.Standard(Path.Combine(UserFolders.LocalApplicationData, "Weft", "ShaderCache"));
            using var host = new ImGuiHost();
            host.UseFont(UiSystem.DefaultFontData(), FontSize); // Inter, the font of the game UI; the dev tools inside a game keep ImGui's own
            EditorTheme.Select(preferences.BuildPalette());
            EditorTheme.Apply();
            host.EnableDocking();
            host.Attach(window);
            host.IO->IniFilename = (byte*)ini;
            bool hasLayout = File.Exists(Path.Combine(EditorFolder, "imgui.ini"));
            using var imgui = new ImGuiRenderer(device, shaders);

            // The thumbnail renderer is declared before the projects, so that it is disposed after them: a project frees its thumbnails first, then this one goes, then the device.
            using var thumbnailGpu = new ThumbnailGpuSource(device, shaders);
            using var icons = new EditorIcons(thumbnailGpu.Get); // uploads through the thumbnail renderer: declared after it, so it is disposed first, with the frames done and before the device
            using var projects = new ProjectHost();
            using var app = new Frames(log, window, device, loop, pool, imgui, host, shaders, projects, thumbnailGpu, icons, new SdlFileDialogs(window), preferences, hasLayout);
            if (gameFolder is not null && !projects.TryOpen(gameFolder, user, out string? error))
            {
                Console.Error.WriteLine(error);
                return 2;
            }

            app.ShowStartupProblems();

            app.Loop();
            loop.WaitIdle();
            app.Release();
            return device.ValidationErrorCount == 0 ? 0 : 3;
        }
        finally
        {
            Marshal.FreeCoTaskMem(ini);
            PlatformHost.Shutdown();
        }
    }

    /// <summary>The name in the window's title bar and on the start screen: the program and the engine's version.</summary>
    private static string TitleName => "Weft Editor " + Weft.Core.EngineVersion.Text;

    /// <summary>The window title for the game folder being edited (none: the start screen).</summary>
    private static string WindowTitle(string? gameFolder) =>
        gameFolder is null ? TitleName : TitleName + ": " + Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameFolder)));

    /// <summary>The frame loop and the panels it draws.</summary>
    private sealed class Frames : IDisposable
    {
        private readonly EditorLog _log;
        private readonly Window _window;
        private readonly GraphicsDevice _device;
        private readonly FrameLoop _loop;
        private readonly TransientPool _pool;
        private readonly ImGuiRenderer _imgui;
        private readonly ImGuiHost _host;
        private readonly ShaderLibrary _shaders;
        private readonly ProjectHost _projects;
        private readonly ThumbnailGpuSource _thumbnailGpu;
        private readonly EditorIcons _icons;
        private readonly DialogFlow _dialogFlow;
        private readonly DropFlow _drops;
        private readonly PanelDropSurface _dropSurface = new();
        private bool _clashAsked;
        private readonly EditorPreferences _prefs;
        private readonly Keymap _keymap = new();
        private readonly GizmoSettings _gizmo = new();
        private readonly ImGuiKeyState _keys;
        private readonly PreferencesWindow _prefsWindow;
        private readonly List<string> _startupProblems = [];
        private (string Folder, string? Scene) _recordedScene;
        private readonly ConsolePanel _console = new();
        private readonly RenderGraphPanel _graph = new();
        private readonly MaterialGraphPanel _materialGraph = new();
        private readonly AnimationGraphPanel _animationGraph = new();
        private readonly EngineObjectsPanel _engineObjects = new();
        private readonly ViewportPanel _viewport = new();
        private Func<ulong, int>? _particlesAlive;
        private EditorContext? _context;
        private HierarchyPanel _hierarchy = new();
        private InspectorPanel _inspector = new();
        private AssetBrowserPanel _assets = new();
        private ProjectSettingsWindow _settings = new();
        private readonly PackageDialogs _packageDialogs = new();
        private readonly ExportKey _exportKey = new();   // the pack key of this run of the editor: the environment's, or one typed into the Export dialog; never saved
        private readonly IFileDialogs _dialogs;
        private ExportWindow? _export;
        private bool _openQuitExport;
        private bool _openTracyHelp;
        private bool _quitWhenExportEnds;
        private bool _layoutBuilt;
        private int _selectAssetsFrames;     // frames to wait before the Assets tab is selected: the windows are docked a frame or two after the layout is built
        private string _savePath = "res://scenes/untitled";
        private string _projectPath = "";
        private string? _startMessage;

        // The path entries that stand in for the system's dialogs when it has none.
        private bool _openSaveAs;
        private bool _openOpen;
        private bool _openProjectPath;
        private DialogKind? _openHeightmap;       // the entry for a heightmap file, with the entity it is for
        private Entity _heightmapEntity;
        private string _heightmapPath = "";

        private bool _openQuit;
        private bool _quit;

        /// <summary>The game folder the user chose and the editor will switch to at the start of the next frame (a switch in the middle of a frame would draw half of it for each project).</summary>
        private string? _switchTo;

        /// <summary>A game folder the user chose while the scene has unsaved changes: the prompt is open for it.</summary>
        private string? _confirmSwitch;
        private bool _openConfirmSwitch;

        private enum StageExitAction { None, CloseStages, NewScene, OpenScene }
        private StageExitAction _pendingStageAction;
        private int _pendingStageExit;
        private bool _openUnsavedPrefabs;
        private bool _openPrefabOverwrite;
        private Entity _createPrefabEntity;
        private string _createPrefabPath = "";
        private bool _openCreatePrefab;

        public Frames(EditorLog log, Window window, GraphicsDevice device, FrameLoop loop, TransientPool pool, ImGuiRenderer imgui, ImGuiHost host, ShaderLibrary shaders, ProjectHost projects, ThumbnailGpuSource thumbnailGpu, EditorIcons icons, IFileDialogs dialogs, EditorPreferences prefs, bool hasLayout)
        {
            _log = log;
            _window = window;
            _device = device;
            _loop = loop;
            _pool = pool;
            _imgui = imgui;
            _host = host;
            _shaders = shaders;
            _projects = projects;
            _thumbnailGpu = thumbnailGpu;
            _icons = icons;
            _layoutBuilt = hasLayout;
            _prefs = prefs;
            _dialogs = dialogs;
            _keys = new ImGuiKeyState(host);
            _startupProblems.AddRange(prefs.Problems);
            _startupProblems.AddRange(prefs.AttachKeymap(_keymap));
            prefs.ApplyTo(_gizmo);
            _prefsWindow = new PreferencesWindow(prefs, _keymap, _gizmo, _keys) { Icons = icons };
            _dialogFlow = new DialogFlow(dialogs, () => _projects.Current, Say, RequestProject, UseBuiltIn);
            _drops = new DropFlow(() => _projects.Current, _dropSurface, window.Id, Say);
            PlatformHost.FilesDropped += _drops.Handle;
            projects.Closing += OnClosing;
            projects.Opened += OnOpened;
        }

        /// <summary>The context of the open project; only used while one is open.</summary>
        private EditorContext ctx => _context!;

        private string? Message
        {
            get => _context?.Message ?? _startMessage;
            set
            {
                if (_context is not null)
                {
                    _context.Message = value;
                }

                _startMessage = value;
            }
        }

        private void Say(string text) => Message = text;

        /// <summary>Tells the user once what was wrong with the saved preferences or key bindings (a file that did not read, a binding that collides); called after the first project opened, which clears messages.</summary>
        public void ShowStartupProblems()
        {
            if (_startupProblems.Count > 0)
            {
                Say("Editor preferences:\n" + string.Join("\n", _startupProblems));
                _startupProblems.Clear();
            }
        }

        /// <summary>The system has no file dialog (no backend): the editor's own entry for the same job opens.</summary>
        private void UseBuiltIn(DialogKind kind)
        {
            switch (kind)
            {
                case DialogKind.OpenScene:
                    _openOpen = true;
                    break;
                case DialogKind.SaveSceneAs:
                    _openSaveAs = true;
                    break;
                case DialogKind.ImportHeightmap or DialogKind.ExportHeightmap:
                    _openHeightmap = kind;
                    break;
                default:
                    _openProjectPath = true;
                    break;
            }
        }

        /// <summary>The user chose a game folder to switch to (checked by <see cref="DialogFlow.ChooseProject"/>, whether it came from a dialog or the path entry): after the question about unsaved changes, the switch happens at the start of the next frame.</summary>
        private void RequestProject(string folder)
        {
            if (_export is { Busy: true })
            {
                Say("An export is running: another project is opened when it has ended. Cancel it in the Export window to stop it earlier.");
                return;
            }

            if (_projects.Current is { Dirty: true })
            {
                _confirmSwitch = folder;
                _openConfirmSwitch = true;
            }
            else
            {
                _switchTo = folder;
            }
        }

        /// <summary>Frees what the graph editors hold (the canvases' editor contexts and the material preview).</summary>
        public void Dispose()
        {
            _materialGraph.Dispose();
            _animationGraph.Dispose();
        }

        private void OnClosing(EditorProject project)
        {
            // The GPU may still be reading what the last frames drew from this project: wait before its models and renderer go.
            if (_export is { } export)
            {
                // An export that still runs is cancelled and waited for a few seconds: its worker reads this project's files. One that is in a step it cannot be stopped in goes on, and the project keeps its files open until
                // it has ended (the importer gate is held meanwhile).
                export.Model.Dispose();
                project.KeepFilesUntil(export.Model.FilesInUse);
                export.Close();   // what was typed as a key is wiped from the field's state
            }

            _export = null;
            _pendingStageAction = StageExitAction.None;
            _openUnsavedPrefabs = false;
            _openPrefabOverwrite = false;
            _openCreatePrefab = false;
            _loop.WaitIdle();
            ctx.Viewport?.Dispose();
            ctx.Viewport = null;

            // The thumbnails are made from this project's files and sampled by the frames just waited for: they go before the project does (the renderer that made them lives on, until the editor ends).
            ctx.Thumbnails?.Dispose();
            ctx.Thumbnails = null;
            ctx.Preview?.Dispose();
            ctx.Preview = null;
            ctx.PreviewModels?.Dispose();
            ctx.PreviewModels = null;
            _materialGraph.Close();
            _animationGraph.Close();
        }

        private void OnOpened(EditorProject project)
        {
            if (_context is null)
            {
                _context = new EditorContext(project, new EditorCamera(), _log, _host) { Preferences = _prefs, Keymap = _keymap, Gizmo = _gizmo, Keys = _keys, Drops = _drops, Icons = _icons };
            }
            else
            {
                _context.Project = project;
                _context.Camera.Reset();
                _context.Message = null;
            }

            _startMessage = null;

            // Panels keep what they looked at (a rename in progress, the folder shown): a new project starts them afresh.
            _hierarchy = new HierarchyPanel();
            _inspector = new InspectorPanel();
            _assets = new AssetBrowserPanel();
            _settings = new ProjectSettingsWindow();   // its form belongs to the project
            _export = new ExportWindow(new ExportDialogModel(new EditorExportHost(project), _exportKey, _prefs), _dialogs, _context.Clipboard) { Icons = _icons };

            _context.Thumbnails = new ThumbnailService(new ProjectThumbnailContent(project, _thumbnailGpu.Caps), _thumbnailGpu.Get);
            _context.PreviewModels = new ThumbnailService(new ProjectThumbnailContent(project, _thumbnailGpu.Caps, ThumbnailGpuSource.PreviewSize), _thumbnailGpu.GetPreview, new ThumbnailOptions { ByteBudget = 24L * 1024 * 1024, MaxEntries = 8, ModelsPerUpdate = 1, MaxWorkers = 1, MaxInFlight = 2 });
            _context.Preview = new AssetPreview(project, _thumbnailGpu.Get);
            _context.RequestExitPrefabStages = targetCount => RequestExitPrefabStages(project, targetCount);
            _context.RequestSaveActiveStage = () => _ = SaveActiveStage(project);
            _context.RequestCreatePrefab = entity => OpenCreatePrefab(project, entity);
            project.SessionReplacing += () =>
            {
                ctx.Viewport?.Dispose();
                ctx.Viewport = null;
                ctx.Thumbnails?.CancelLoads();   // the workers read the session's files, which go next: they are stopped and waited for
                ctx.PreviewModels?.CancelLoads();
                ctx.Preview?.CancelLoads();
            };
            project.SessionReplaced += MakeViewport;
            project.Debugging.Port = _prefs.DebugPort;
            project.Debugging.WaitOnPlay = _prefs.DebugWait;
            project.Debugging.HeldFrame = () => DrawHeldFrame(project);
            _portText = project.Debugging.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _shortcuts = null; // the shortcuts act on the project that was open when they were built
            MakeViewport();
            string folder = Path.GetFullPath(project.GameFolder);
            _prefs.AddRecent(folder);
            ReopenLastScene(project, folder);
            _window.Title = WindowTitle(folder);
            CrashHandler.SetContext("Edited game", folder);
            Log.Info("Editor", $"Opened the project {folder}");
        }

        /// <summary>
        /// Opens the scene that was open when this project was last closed, when it is still there; with none (or one that is gone) the game's entry scene (<c>game.wgam</c>), and with none of those the project starts with an empty
        /// scene (the viewport says so). A scene that does not open leaves the empty scene (the console says why).
        /// </summary>
        private void ReopenLastScene(EditorProject project, string folder)
        {
            _recordedScene = (folder, null);
            string? last = _prefs.LastScene(folder);
            string? scene = project.StartScenePath(last);
            if (last is not null && scene != last)
            {
                Log.Info("Editor", $"The last scene of this project ({last}) is gone.");
                _prefs.SetLastScene(folder, null);
            }

            if (scene is null)
            {
                return;
            }

            if (project.TryOpenScene(scene, out string? error))
            {
                _recordedScene = (folder, scene);
                if (scene != last)
                {
                    Log.Info("Editor", $"Opened the entry scene of the game, {scene}.");
                }
            }
            else
            {
                Log.Warn("Editor", $"The scene {scene} did not open: {error}");
            }
        }

        /// <summary>Keeps the preferences up to date (the gizmo's state, the open scene) and writes them now and then.</summary>
        private void KeepPreferences(EditorProject? project)
        {
            _prefs.CaptureFrom(_gizmo);
            if (project is not null)
            {
                string folder = Path.GetFullPath(project.GameFolder);
                if (_recordedScene != (folder, project.ScenePath))
                {
                    _recordedScene = (folder, project.ScenePath);
                    _prefs.SetLastScene(folder, project.ScenePath);
                }

                _prefs.DebugPort = project.Debugging.Port;
                _prefs.DebugWait = project.Debugging.WaitOnPlay;
            }

            _prefs.SaveIfDirty();
        }

        private void ApplyUiScale()
        {
            ImGuiStyle* style = ImGui.GetStyle();
            float scale = (float)_prefs.UiScale;
            if (style->FontScaleMain != scale)
            {
                style->FontScaleMain = scale;
            }
        }

        private void MakeViewport()
        {
            EditorProject project = _projects.Current!;
            ctx.Viewport = new ViewportRenderer(_device, _shaders, project.Session, _loop.FramesInFlight, project.IsPlaying, () => ctx.ViewportFocused, () => ctx.ViewportHovered, _window.Id);
        }

        /// <summary>Lets go of the open project's GPU objects; the loop has ended.</summary>
        public void Release()
        {
            PlatformHost.FilesDropped -= _drops.Handle;
            _projects.Close();
            _prefs.Flush();
        }

        private void SwitchProject(string folder)
        {
            if (!_projects.TryOpen(folder, null, out string? error)) // --user belongs to the folder of the command line only
            {
                _window.Title = WindowTitle(_projects.Current?.GameFolder);
                Say($"The project could not be opened:\n{error}" + (_projects.Current is null ? "" : "\nThe previous project was opened again."));
            }
        }

        private static readonly ProfilerSite s_eventsZone = Profiler.Site("Events and file dialogs");
        private static readonly ProfilerSite s_updateZone = Profiler.Site("Project update");
        private static readonly ProfilerSite s_uiZone = Profiler.Site("Editor UI");
        private static readonly ProfilerSite s_recordZone = Profiler.Site("Record and submit frame");
        private static readonly ProfilerPlot s_frameTimePlot = Profiler.PlotName("CPU frame time (ms)");

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _previous;
        private double _cpuMilliseconds;

        /// <summary>True from the moment a frame of the interface begins until it has been submitted: a script that stops in the debugger meanwhile cannot have another frame drawn under it.</summary>
        private bool _inFrame;

        /// <summary>The game is to start playing at the start of the next frame (see <see cref="TogglePlay"/>).</summary>
        private bool _playRequested;

        public void Loop()
        {
            _previous = 0;
            while (!PlatformHost.QuitRequested && !_quit)
            {
                double now = _clock.Elapsed.TotalSeconds;
                float delta = Math.Min((float)(now - _previous), 0.25f);
                _previous = now;
                long cpuStart = Stopwatch.GetTimestamp();

                ProfilerZone eventsZone = Profiler.Zone(s_eventsZone);
                PlatformHost.PumpEvents(); // also runs the continuations of file dialogs that ended: a chosen scene opens or saves here, a chosen project is only noted for the switch below, all before the frame's UI
                if (_switchTo is { } folder)
                {
                    _switchTo = null;
                    SwitchProject(folder);
                }

                eventsZone.Dispose();
                EditorProject? project = _projects.Current;
                if (_playRequested)
                {
                    _playRequested = false;
                    if (project is not null)
                    {
                        TogglePlay(project, immediately: true);
                    }
                }

                project?.ApplyPendingStop();
                if (_window.CloseRequested)
                {
                    _window.ClearCloseRequest();
                    if (_export is { Busy: true })
                    {
                        _openQuitExport = true;
                    }
                    else if (project is { Dirty: true })
                    {
                        _openQuit = true;
                    }
                    else
                    {
                        break;
                    }
                }

                // The export that was cancelled to quit has ended: the quit goes on as it would have (the question about unsaved changes first).
                if (_quitWhenExportEnds && _export is not { Busy: true })
                {
                    _quitWhenExportEnds = false;
                    if (project is { Dirty: true })
                    {
                        _openQuit = true;
                    }
                    else
                    {
                        break;
                    }
                }

                if (project is not null)
                {
                    using ProfilerZone updateZone = Profiler.Zone(s_updateZone);
                    ctx.Viewport?.UpdateInput(_window);
                    project.EffectPreview.Mode = ctx.Gizmo.Effects;
                    project.EffectPreview.Visible = _viewport.Wanted;
                    project.EffectPreview.LiveCount ??= _particlesAlive ??= id => ctx.Viewport?.Renderer.ParticlesAliveOf(id) ?? -1;
                    project.Update(delta); // a script that stops in the debugger inside this call has the interface drawn by HeldFrame
                    _drops.Update(); // reports an import that has ended and places the models of a drop on the viewport
                }

                RunFrame(project, delta, now, held: false);
                _cpuMilliseconds = (Stopwatch.GetTimestamp() - cpuStart) * 1000.0 / Stopwatch.Frequency;
                if (Profiler.Enabled)
                {
                    Profiler.FrameMark();
                    Profiler.Plot(s_frameTimePlot, _cpuMilliseconds);
                }
            }
        }

        /// <summary>
        /// One frame of the interface: its panels, then the scene and the panels recorded and presented. <paramref name="held"/> is a frame drawn while a script is stopped in the debugger (see <see cref="DrawHeldFrame"/>):
        /// the game is neither run nor drawn, so that its last frame stays in the viewport.
        /// </summary>
        private void RunFrame(EditorProject? project, float delta, double now, bool held)
        {
            Frame? frame = _loop.BeginFrame();
            _inFrame = true;
            if (project is not null && ctx.Viewport is { } viewport)
            {
                viewport.Frozen = held; // the game is stopped: the viewport shows the last image it drew
            }

            try
            {
                ProfilerZone uiZone = Profiler.Zone(s_uiZone);
                _host.BeginFrame(Math.Max(delta, 1e-4f));
                Gui.HideNavCursorWhileMouseIsUsed();
                ApplyUiScale();
                EditorTheme.Sync(_prefs);
                KeepPreferences(project);
                Gizmo.BeginFrame();
                DrawUi(project, frame, _window.PixelDensity, delta, now);
                if (project is not null)
                {
                    ctx.ProfilerData = new DevOverlayData { GpuName = _device.Name, CpuFrameMilliseconds = _cpuMilliseconds, GpuTimings = _loop.Timings, ShaderErrors = [] };
                    ctx.Profiler.Draw(ctx.ProfilerData);
                }

                _host.EndFrame();
                uiZone.Dispose();

                if (frame is not null)
                {
                    using ProfilerZone recordZone = Profiler.Zone(s_recordZone);
                    // Before the frame is recorded: what the thumbnails draw is submitted first, on the same queue, and what they free waits for this frame.
                    UpdateThumbnails(project, frame, now);
                    Record(project, frame, held);
                    _loop.EndFrame(frame);
                }
            }
            finally
            {
                _inFrame = false;
            }

            if (!held)
            {
                project?.Session.EndFrame();
            }
        }

        /// <summary>
        /// What the Luau debugger calls (see <see cref="LuauDebugging.Pump"/>) while a script of the game is stopped at a breakpoint: the window's events are handled and one frame of the editor is drawn, with the
        /// game frozen (the session is not ticked, the interface cannot change it, the viewport keeps its last image). Returns false when the game should go on: the window is being closed.
        /// </summary>
        private bool DrawHeldFrame(EditorProject project)
        {
            PlatformHost.PumpEvents();
            if (PlatformHost.QuitRequested || _window.CloseRequested)
            {
                return false; // the loop handles the close (and may ask about unsaved changes) once the game has gone on
            }

            if (_inFrame)
            {
                return true; // a stop in the middle of a frame of the interface (a script that a click in the viewport ran): there is nothing to draw it in; the window's events are all that is handled
            }

            double now = _clock.Elapsed.TotalSeconds;
            float delta = Math.Min((float)(now - _previous), 0.25f);
            _previous = now; // the time the game was stopped is not a step of the game
            if (project.IsPlaying)
            {
                RunFrame(project, delta, now, held: true);
            }
            else
            {
                RunStartupFrame(project);
            }

            return true;
        }

        /// <summary>
        /// A frame while Play has not finished starting the game (it waits for a debugger, or a script stopped at a breakpoint in the code that runs at startup): the old session is gone and the new one is not
        /// there yet, so there is no project to draw; a small window says what is going on and offers the way out.
        /// </summary>
        private void RunStartupFrame(EditorProject project)
        {
            Frame? frame = _loop.BeginFrame();
            _inFrame = true;
            try
            {
                _host.BeginFrame(1f / 60f);
                ApplyUiScale();
                EditorTheme.Sync(_prefs);
                DrawStartupWindow(project.Debugging, project);
                _host.EndFrame();
                if (frame is not null)
                {
                    Record(null, frame, held: true);
                    _loop.EndFrame(frame);
                }
            }
            finally
            {
                _inFrame = false;
            }
        }

        private void DrawStartupWindow(LuauDebugging debugging, EditorProject project)
        {
            ImGuiViewport* main = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(new ImVec2 { X = main->Pos.X + main->Size.X * 0.5f, Y = main->Pos.Y + main->Size.Y * 0.4f }, ImGuiCond.Always, new ImVec2 { X = 0.5f, Y = 0.5f });
            if (Ui.Begin("Luau debugger##startup", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
            {
                if (debugging.IsPaused)
                {
                    Ui.Text($"Paused in the debugger ({debugging.PauseReason}) while the game starts.");
                    if (Gui.Button("Continue"))
                    {
                        debugging.Continue();
                    }
                }
                else
                {
                    Ui.Text($"Waiting for a debugger on port {debugging.ListeningPort}.");
                    Ui.Text("Attach from your editor: the game starts once the debugger has set its breakpoints.");
                    if (Gui.Button("Start without waiting"))
                    {
                        debugging.StopWaiting();
                    }
                }

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    project.RequestStop(); // the game finishes starting (nothing stops it again) and is stopped at once
                }
            }

            Ui.End();
        }

        /// <summary>Makes a few thumbnails and frees the ones over the budget (see <see cref="ThumbnailService.Update"/>). While an import runs or the game plays the project is left alone and what is cached is drawn.</summary>
        private void UpdateThumbnails(EditorProject? project, Frame frame, double now)
        {
            if (project is not null && ctx.Thumbnails is { } thumbnails)
            {
                thumbnails.Update(frame.Defer, now, allowWork: !project.IsPlaying && !project.ImportBusy);
            }

            if (project is not null)
            {
                ctx.PreviewModels?.Update(frame.Defer, now, allowWork: !project.IsPlaying && !project.ImportBusy);
                ctx.Preview?.Update(frame.Defer);
            }
        }

        private void Record(EditorProject? project, Frame frame, bool held)
        {
            if (project is not null && _viewport.Wanted && ctx.Viewport is { } viewport && !held)
            {
                if (ctx.Gizmo.ShowHelpers)
                {
                    EditorHelpers.Draw(project.World, project.Session.Models, project.Session.DebugDraw, project.Selected, ctx.Camera.Target, project.Session.Effects, project.Session.Terrain);
                    foreach (Weft.Reflection.Entity selected in project.Selected.Items)
                    {
                        // The parts of a ragdoll that is not in the physics world (when it is, the physics debug drawing shows where its bodies are).
                        if (project.World.IsAlive(selected) && Editing.RagdollGizmos.HasShape(project.World, selected) && !(project.IsPlaying && project.Session.Physics.HasRagdoll(selected))
                            && project.World.TryGet(selected, out Weft.Ecs.WorldTransform placed))
                        {
                            _ = Editing.RagdollGizmos.Draw(project.Session.DebugDraw, project.World, project.ModelRagdolls, selected, placed.ToTrs());
                        }
                    }
                }

                if (ctx.Gizmo.Colliders != Editing.ColliderGizmoMode.Off)
                {
                    Editing.ColliderGizmos.Draw(project.Session.DebugDraw, project.World, new Editing.ProjectColliderSource(project), ctx.Gizmo.Colliders, project.Selected.Items);
                }

                if (ctx.DropHighlight is { } drop)
                {
                    EditorHelpers.DrawPart(project.Session.DebugDraw, drop.Placement, drop.Part, EditorHelpers.DropColor);
                }

                if (project.IsPlaying && project.Session.Physics.DebugDraw)
                {
                    // The camera position only chooses how finely shapes are drawn; an orthographic view is taken from kilometres away.
                    project.Session.Physics.DrawDebug(project.Session.DebugDraw, camera: ctx.Camera.Orthographic && !viewport.UsedGameCamera ? ctx.Camera.Target : viewport.Camera.Position);
                }

                if (project.IsPlaying && project.Session.Physics.DebugQueries)
                {
                    project.Session.Physics.DrawQueryDebug(project.Session.DebugDraw);
                }

                if (ctx.Gizmo.Navigation != Editing.NavigationGizmoMode.Off && !project.InPrefabMode)
                {
                    // Editing runs nothing: the meshes are the files the volumes name, loaded here. Playing, the system's own update has them (and the agents and obstacles).
                    if (!project.IsPlaying)
                    {
                        project.Session.Navigation.Refresh();
                    }

                    _ = Editing.NavigationGizmos.DrawMeshes(project.Session.Navigation, project.Session.DebugDraw, project.World, ctx.Gizmo.Navigation, project.Selected.Items);
                    _ = Editing.NavigationGizmos.DrawAllShapes(project.Session.DebugDraw, project.World, ctx.Gizmo.Navigation, project.Selected.Items);
                }

                viewport.Render(frame, project.World, ctx.Camera, project.IsPlaying, ctx.Gizmo.PreferGameCamera, _window.PixelDensity);
            }

            var graph = new RenderGraph(_device, _pool);
            ImageHandle output = graph.ImportBackbuffer(frame.Backbuffer!.Value);
            graph.AddPass("Clear", PassType.Graphics, pass => pass.WriteColor(output, EditorTheme.ClearColor));
            _imgui.AddPasses(graph, output, frame);
            graph.Execute(frame);
        }

        private void DrawUi(EditorProject? project, Frame? frame, float density, float delta, double now)
        {
            if (project is null)
            {
                DrawStart();
                _prefsWindow.Draw();
                DrawModals(null);
                _dropSurface.ViewportRect = _dropSurface.AssetsRect = null;
                _dropSurface.ModalOpen = AnyPopupOpen();
                return;
            }

            ImGuiViewport* main = ImGui.GetMainViewport();
            uint dock = ImGui.DockSpaceOverViewport(0, main, ImGuiDockNodeFlags.None, null);
            if (!_layoutBuilt)
            {
                BuildLayout(dock, main->Size);
                _layoutBuilt = true;
                _selectAssetsFrames = 3;
            }

            Shortcuts(project);
            ctx.GraphFocused = false;   // set again by the graph editor that has the keyboard, drawn below
            ctx.ThumbnailGpu = _thumbnailGpu;
            ctx.Defer = frame is null ? null : frame.Defer;
            DrawMenu(project);

            // Before the panels: making a package reads the packages again, which makes a new session, and the viewport panel then sizes the new viewport's target in this same frame (as it does after Play and Stop).
            _packageDialogs.Draw(project.Browser);
            _hierarchy.Draw(ctx);
            _inspector.Draw(ctx);
            _viewport.Draw(ctx, frame, density, delta);
            _assets.Draw(ctx, now);
            if (_selectAssetsFrames > 0 && --_selectAssetsFrames == 0)
            {
                // A fresh layout opens on the last tab docked in the bottom node: Assets is the one to start on.
                fixed (byte* name = Weft.Interop.Utf8.ToZeroTerminated("Assets"))
                {
                    ImGui.SetWindowFocusStr(name);
                }
            }

            _console.Draw(ctx);
            ProfilerPanel.Draw(ctx);
            ctx.OpenMaterialGraph ??= path => _materialGraph.OpenGraph(project, path);
            ctx.OpenAnimationGraph ??= path => _animationGraph.OpenGraph(project, path);
            ctx.OpenExternally ??= path => _ = SystemOpen.Open(path);
            _graph.Draw(ctx);
            _materialGraph.Draw(ctx);
            _animationGraph.Draw(ctx);
            _engineObjects.Draw(ctx);

            _prefsWindow.Draw();
            _settings.Draw(ctx);
            _export?.Draw();
            DrawModals(project);
            if (project.Debugging.Holding)
            {
                DrawHoldBlocker();
            }

            RecordDropSurface();
        }

        /// <summary>What the panels drew this frame, for routing the files the user drops before the next one (see <see cref="PanelDropSurface"/>).</summary>
        private void RecordDropSurface()
        {
            _dropSurface.ViewportRect = _viewport.WindowRect;
            _dropSurface.AssetsRect = _assets.WindowRect;
            _dropSurface.AssetFolder = _assets.Folder;
            _dropSurface.Placer = point => _viewport.PlacementAt(ctx, point);
            _dropSurface.ModalOpen = AnyPopupOpen();
        }

        private static bool AnyPopupOpen() => Gui.AnyPopupOpen();

        private static void BuildLayout(uint dock, ImVec2 size)
        {
            ImGui.DockBuilderRemoveNode(dock);
            _ = ImGui.DockBuilderAddNode(dock, (ImGuiDockNodeFlags)ImGuiDockNodeFlagsPrivate.DockSpace);
            ImGui.DockBuilderSetNodeSize(dock, size);
            uint left = 0;
            uint rest = 0;
            _ = ImGui.DockBuilderSplitNode(dock, ImGuiDir.Left, 0.2f, &left, &rest);
            uint right = 0;
            uint centre = 0;
            _ = ImGui.DockBuilderSplitNode(rest, ImGuiDir.Right, 0.27f, &right, &centre);
            uint bottom = 0;
            uint top = 0;
            _ = ImGui.DockBuilderSplitNode(centre, ImGuiDir.Down, 0.3f, &bottom, &top);
            Dock("Hierarchy", left);
            Dock("Inspector", right);
            Dock("Viewport", top);
            Dock("Assets", bottom);
            Dock("Console", bottom);
            Dock("Profiler", bottom);
            Dock("Render graph", bottom);
            ImGui.DockBuilderFinish(dock);
        }

        private static void Dock(string window, uint node)
        {
            fixed (byte* name = Weft.Interop.Utf8.ToZeroTerminated(window))
            {
                ImGui.DockBuilderDockWindow(name, node);
            }
        }

        /// <summary>The global shortcuts: what each action of the keymap does and when it is allowed. Only one fires per frame.</summary>
        private List<(string Id, Func<bool> Enabled, Action Run)>? _shortcuts;

        /// <summary>The start screen: no project is open. It offers the system's folder dialog, and the menu has what works without a project.</summary>
        private void DrawStart()
        {
            if (Gui.BeginMainMenuBar())
            {
                if (Gui.BeginMenu("File"))
                {
                    if (IconUi.MenuItem(_icons, IconId.OpenProject, "Open project...", null, !_dialogFlow.Busy))
                    {
                        _dialogFlow.OpenProject();
                    }

                    DrawRecentMenu();
                    Ui.Separator();
                    if (IconUi.MenuItem(_icons, IconId.Quit, "Quit"))
                    {
                        _quit = true;
                    }

                    Gui.EndMenu();
                }

                if (Gui.BeginMenu("Edit"))
                {
                    if (IconUi.MenuItem(_icons, IconId.Preferences, "Preferences..."))
                    {
                        _prefsWindow.Show();
                    }

                    Gui.EndMenu();
                }

                Gui.EndMainMenuBar();
            }

            ImGuiViewport* main = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(new ImVec2 { X = main->Pos.X + main->Size.X * 0.5f, Y = main->Pos.Y + main->Size.Y * 0.4f }, ImGuiCond.Always, new ImVec2 { X = 0.5f, Y = 0.5f });
            if (Ui.Begin(TitleName + "##start", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
            {
                Ui.Text("Open a game folder to edit it.");
                Ui.Text("A game folder holds game.wgam, its packages and its assets.");
                Gui.Disabled(_dialogFlow.Busy, () =>
                {
                    if (IconUi.Button(_icons, IconId.OpenProject, "Open project..."))
                    {
                        _dialogFlow.OpenProject();
                    }
                });

                if (_prefs.Recent.Count > 0)
                {
                    Ui.Spacing();
                    Gui.SeparatorText("Recent projects");
                    foreach (string folder in _prefs.Recent.ToArray())
                    {
                        if (IconUi.Selectable(_icons, IconId.FileFolder, "", folder, false, ImGuiSelectableFlags.None))
                        {
                            OpenRecent(folder);
                        }
                    }
                }
            }

            Ui.End();
        }

        /// <summary>File &gt; Open recent: the projects that were opened lately, the latest first.</summary>
        private void DrawRecentMenu()
        {
            if (IconUi.BeginMenu(_icons, IconId.History, "Open recent", _prefs.Recent.Count > 0 && !_dialogFlow.Busy))
            {
                foreach (string folder in _prefs.Recent.ToArray())
                {
                    if (IconUi.MenuItem(_icons, IconId.FileFolder, folder))
                    {
                        OpenRecent(folder);
                    }
                }

                Ui.Separator();
                if (IconUi.MenuItem(_icons, IconId.Delete, "Clear recent"))
                {
                    foreach (string folder in _prefs.Recent.ToArray())
                    {
                        _prefs.RemoveRecent(folder);
                    }
                }

                Gui.EndMenu();
            }
        }

        /// <summary>A recent project was chosen. One that is gone from the disk (or is no game any more) is said so and dropped from the list; opening it would close the open project for nothing.</summary>
        private void OpenRecent(string folder)
        {
            if (ProjectHost.CheckGameFolder(folder) is not null)
            {
                _prefs.RemoveRecent(folder);
            }

            _dialogFlow.ChooseProject(folder);
        }

        private List<(string Id, Func<bool> Enabled, Action Run)> BuildShortcuts()
        {
            EditorProject project = ctx.Project;
            bool Editing() => !project.IsPlaying;
            return
            [
                ("edit.undo", Editing, () => project.History.Undo()),
                ("edit.redo", Editing, () => project.History.Redo()),
                ("edit.copy", () => true, () => project.Copy(ctx.Clipboard)),
                ("edit.cut", Editing, () => project.Cut(ctx.Clipboard)),
                ("edit.paste", Editing, () => project.Paste(ctx.Clipboard)),
                ("edit.paste_child", Editing, () => project.Paste(ctx.Clipboard, project.Selected.Active)),
                ("edit.duplicate", Editing, () => project.Duplicate(project.Selected.TopLevel())),
                ("file.save", () => true, () => _ = Save(project)),
                ("file.save_as", () => !project.InPrefabMode, _dialogFlow.SaveSceneAs),
                ("play.toggle", () => true, () => TogglePlay(project)),
            ];
        }

        private void Shortcuts(EditorProject project)
        {
            _ = project;
            _shortcuts ??= BuildShortcuts();
            foreach ((string id, Func<bool> enabled, Action run) in _shortcuts)
            {
                if (project.Debugging.Holding && id != "play.toggle")
                {
                    continue; // the game is stopped in the debugger: nothing but Stop
                }

                if (ctx.Pressed(id, ctx.GlobalShortcutContext))
                {
                    if (enabled())
                    {
                        run();
                    }

                    break;
                }
            }
        }

        /// <summary>Saves the active prefab stage when in prefab mode, or the scene otherwise.</summary>
        private bool Save(EditorProject project) => project.InPrefabMode ? SaveActiveStage(project) : SaveSceneOnly(project);

        /// <summary>Saves the scene to its file; a scene that has none yet asks where (the Save as dialog) and is not saved yet when this returns.</summary>
        private bool SaveSceneOnly(EditorProject project)
        {
            if (project.TrySaveScene(out string? error))
            {
                return true;
            }

            if (error is not null)
            {
                Say(error); // a file that cannot be written: the scene stays modified, and a quit or a project switch that waited for this does not happen
            }
            else
            {
                _dialogFlow.SaveSceneAs();
            }

            return false;
        }

        private bool SaveActiveStage(EditorProject project)
        {
            if (project.TrySaveActiveStage(out string? error))
            {
                return true;
            }

            if (error is not null)
            {
                if (error.Contains("changed since", StringComparison.Ordinal))
                {
                    _openPrefabOverwrite = true;
                }
                else
                {
                    Say(error);
                }
            }

            return false;
        }

        private bool SaveAllDirty(EditorProject project)
        {
            if (project.HasUnsavedPrefabs && !project.TrySaveAllDirtyStages(out string? prefabError))
            {
                Say(prefabError!);
                return false;
            }

            return !project.SceneDirty || SaveSceneOnly(project);
        }

        private void RequestExitPrefabStages(EditorProject project, int targetCount)
        {
            bool anyDirty = false;
            for (int i = targetCount; i < project.PrefabStages.Count; i++)
            {
                if (project.PrefabStages[i].Dirty)
                {
                    anyDirty = true;
                    break;
                }
            }

            if (!anyDirty)
            {
                project.ClosePrefabStagesTo(targetCount);
                return;
            }

            _pendingStageExit = targetCount;
            _pendingStageAction = StageExitAction.CloseStages;
            _openUnsavedPrefabs = true;
        }

        private void OpenCreatePrefab(EditorProject project, Entity entity)
        {
            string baseName = project.World.GetName(entity) ?? "Prefab";
            string safe = string.Concat(baseName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            if (safe.Length == 0)
            {
                safe = "Prefab";
            }

            _createPrefabEntity = entity;
            _createPrefabPath = $"res://prefabs/{safe}{AssetFormats.Prefab.Extension}";
            _openCreatePrefab = true;
        }

        private void TogglePlay(EditorProject project, bool immediately = false)
        {
            if (!project.IsPlaying && _export is { Busy: true })
            {
                Say("An export is running: play when it has ended.");
            }
            else if (project.IsPlaying)
            {
                project.Stop();
            }
            else if (project.Debugging.Listen && !immediately)
            {
                // A game with a debugger may stop in the code that runs as it starts (and waits for a debugger first): that happens inside Play, where no frame of the interface may be open, so Play
                // starts at the beginning of the next frame.
                _playRequested = true;
            }
            else if (!project.Play())
            {
                Say("The game did not start:\n" + project.PlayError);
            }
        }

        private void DrawMenu(EditorProject project)
        {
            if (!Gui.BeginMainMenuBar())
            {
                return;
            }

            bool held = project.Debugging.Holding; // the game is stopped in the debugger: only Debug and the play controls work

            if (Gui.BeginMenu("File", !held))
            {
                // The system's dialog may stay open while the editor runs on (it is not modal on every platform): the entries that would open another one are greyed meanwhile.
                bool dialogFree = !_dialogFlow.Busy;
                if (IconUi.MenuItem(_icons, IconId.NewFile, "New scene", null, dialogFree)) // a Save as that is answered after a New scene would write the empty scene
                {
                    if (project.HasUnsavedPrefabs)
                    {
                        _pendingStageAction = StageExitAction.NewScene;
                        _openUnsavedPrefabs = true;
                    }
                    else
                    {
                        project.NewScene();
                    }
                }

                if (IconUi.MenuItem(_icons, IconId.FolderOpen, "Open scene...", null, dialogFree))
                {
                    if (project.HasUnsavedPrefabs)
                    {
                        _pendingStageAction = StageExitAction.OpenScene;
                        _openUnsavedPrefabs = true;
                    }
                    else
                    {
                        _dialogFlow.OpenScene();
                    }
                }

                bool canSave = project.InPrefabMode ? (project.ActiveStage?.CanSave ?? false) : (dialogFree || project.ScenePath is not null);
                if (IconUi.MenuItem(_icons, IconId.Save, project.InPrefabMode ? "Save prefab" : "Save", ctx.Shortcut("file.save"), canSave))
                {
                    _ = Save(project);
                }

                if (IconUi.MenuItem(_icons, IconId.SaveAs, "Save as...", ctx.Shortcut("file.save_as"), !project.InPrefabMode && dialogFree))
                {
                    _dialogFlow.SaveSceneAs();
                }

                Ui.Separator();
                if (IconUi.MenuItem(_icons, IconId.NewFolder, "New package...", null, !project.IsPlaying))
                {
                    _ = project.Browser.BeginNewPackage();
                }

                Ui.Separator();
                if (IconUi.MenuItem(_icons, IconId.OpenProject, "Open project...", null, dialogFree))
                {
                    _dialogFlow.OpenProject();
                }

                DrawRecentMenu();
                Ui.Separator();
                if (IconUi.MenuItem(_icons, IconId.Quit, "Quit"))
                {
                    if (_export is { Busy: true })
                    {
                        _openQuitExport = true;
                    }
                    else if (project.Dirty)
                    {
                        _openQuit = true;
                    }
                    else
                    {
                        _quit = true;
                    }
                }

                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Edit", !held))
            {
                bool editing = !project.IsPlaying;
                if (IconUi.MenuItem(_icons, IconId.Undo, project.History.UndoName is { } undo ? $"Undo {undo}" : "Undo", ctx.Shortcut("edit.undo"), editing && project.History.CanUndo))
                {
                    project.History.Undo();
                }

                if (IconUi.MenuItem(_icons, IconId.Redo, project.History.RedoName is { } redo ? $"Redo {redo}" : "Redo", ctx.Shortcut("edit.redo"), editing && project.History.CanRedo))
                {
                    project.History.Redo();
                }

                Ui.Separator();
                bool selected = project.Selection is not null;
                bool canPaste = editing && ClipboardScene.LooksLikeScene(ctx.Clipboard.GetText());
                if (IconUi.MenuItem(_icons, IconId.Cut, "Cut", ctx.Shortcut("edit.cut"), editing && selected))
                {
                    project.Cut(ctx.Clipboard);
                }

                if (IconUi.MenuItem(_icons, IconId.Copy, "Copy", ctx.Shortcut("edit.copy"), selected))
                {
                    project.Copy(ctx.Clipboard);
                }

                if (IconUi.MenuItem(_icons, IconId.Paste, "Paste", ctx.Shortcut("edit.paste"), canPaste))
                {
                    project.Paste(ctx.Clipboard);
                }

                if (IconUi.MenuItem(_icons, IconId.PasteChild, "Paste as child", ctx.Shortcut("edit.paste_child"), canPaste && selected))
                {
                    project.Paste(ctx.Clipboard, project.Selected.Active);
                }

                if (IconUi.MenuItem(_icons, IconId.Duplicate, "Duplicate", ctx.Shortcut("edit.duplicate"), editing && selected))
                {
                    project.Duplicate(project.Selected.TopLevel());
                }

                if (IconUi.MenuItem(_icons, IconId.Delete, "Delete", ctx.Shortcut("edit.delete"), editing && project.Selection is not null))
                {
                    project.Delete(project.Selected.TopLevel());
                }

                Ui.Separator();
                if (IconUi.MenuItem(_icons, IconId.Preferences, "Preferences..."))
                {
                    _prefsWindow.Show();
                }

                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Entity", !project.IsPlaying && !held))
            {
                HierarchyPanel.CreateMenu(_icons, project, default)?.Invoke();
                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Navigation", !held))
            {
                DrawNavigationMenu(project);
                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Effects", !held))
            {
                DrawEffectsMenu(project);
                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Project", !held))
            {
                if (IconUi.MenuItem(_icons, IconId.Settings, "Settings...", selected: _settings.IsOpen))
                {
                    _settings.Show();
                }

                if (IconUi.MenuItem(_icons, IconId.Export, "Export...", selected: _export?.IsOpen ?? false))
                {
                    _export?.Show();
                }

                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Debug"))
            {
                bool physics = project.Session.Physics.DebugDraw;
                if (IconUi.MenuItem(_icons, IconId.Shapes, "Physics shapes", enabled: project.IsPlaying, selected: physics))
                {
                    project.Session.Physics.DebugDraw = !physics;
                }

                bool rml = project.IsPlaying && project.Session.Ui.Debugger;
                if (IconUi.MenuItem(_icons, IconId.Debugger, "RmlUi debugger", enabled: project.IsPlaying, selected: rml))
                {
                    project.Session.Ui.Debugger = !rml;
                }

                if (IconUi.MenuItem(_icons, IconId.EngineObjects, "Engine objects", selected: _engineObjects.IsOpen))
                {
                    _engineObjects.Toggle();
                }

                if (Gui.MenuItem("Profiling with Tracy..."))
                {
                    _openTracyHelp = true;
                }

                Ui.Separator();
                DrawLuauDebuggerMenu(project);
                Gui.EndMenu();
            }

            DrawPlayControls(project);

            string status = (project.ScenePath ?? "(unsaved scene)") + (project.SceneDirty ? " *" : "");
            if (project.InPrefabMode)
            {
                status += "  >  " + string.Join(" > ", project.PrefabStages.Select(s => s.DisplayName + (s.Dirty ? " *" : "")));
            }

            if (held)
            {
                status = "Paused in the Luau debugger (" + project.Debugging.PauseReason + ")    " + status;
            }

            if ((_drops.Status ?? project.AutoImport.Status) is { } importing)
            {
                status = importing + "    " + status;
            }
            else if (_dialogFlow.Busy)
            {
                status = "Waiting for the file dialog...    " + status;   // the system's dialog is its own window: it may be behind this one, or slow to appear
            }

            // The scene's name at the right edge, out of the way of the controls in the middle.
            float barWidth = ImGui.GetWindowWidth();
            float room = barWidth - IconUi.TextWidth(status) - ImGui.GetStyle()->WindowPadding.X;
            Gui.SameLine(0f);
            ImGui.SameLine(Math.Max(ImGui.GetCursorPosX() - ImGui.GetStyle()->ItemSpacing.X + 30f, room), 0f);
            Ui.Text(status);

            Gui.EndMainMenuBar();
        }

        private string _portText = "4711";

        /// <summary>
        /// Debug &gt; Luau debugger: listening for a client (an editor that speaks the Debug Adapter Protocol), its port, waiting for it when the game plays, and what the debugger is doing. A change applies to the next Play,
        /// except turning the listening off, which closes the port of the game that plays.
        /// </summary>
        private void DrawLuauDebuggerMenu(EditorProject project)
        {
            LuauDebugging debugging = project.Debugging;
            if (!Gui.BeginMenu("Luau debugger"))
            {
                return;
            }

            bool held = debugging.Holding;
            if (Gui.MenuItem("Listen for a debugger", null, debugging.Listen, !held))
            {
                debugging.SetListening(!debugging.Listen);
            }

            Gui.Tooltip("Plays the game with a Debug Adapter Protocol server on 127.0.0.1: VS Code (the Weft extension), Neovim and other editors attach to it to set breakpoints.");
            if (Gui.MenuItem("Wait for the debugger on play", null, debugging.WaitOnPlay, !held))
            {
                debugging.WaitOnPlay = !debugging.WaitOnPlay;
            }

            Gui.Tooltip("The game's scripts start once a debugger has attached and set its breakpoints, so that code that runs at startup can stop.");
            Gui.Disabled(held || (debugging.Listen && project.IsPlaying), () =>
            {
                Ui.Text("Port");
                Gui.SameLine();
                ImGui.SetNextItemWidth(Gui.Scaled(70f));
                if (Gui.InputText("##debug_port", ref _portText, ImGuiInputTextFlags.CharsDecimal, 32) && int.TryParse(_portText, out int port) && port is >= 1 and <= 65535)
                {
                    debugging.Port = port;
                }
            });

            Ui.Separator();
            Ui.Text(debugging.Status);
            Gui.EndMenu();
        }

        /// <summary>
        /// While the game is stopped in the debugger: a window over the panels (below the menu bar) that takes the pointer and the keyboard, so that nothing in them can change the game (it is a window of its own, which
        /// tints what is under it a little). The menu bar stays alive for Debug, Continue and Stop.
        /// </summary>
        private static void DrawHoldBlocker()
        {
            ImGuiViewport* main = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(main->WorkPos, ImGuiCond.Always, default);
            ImGui.SetNextWindowSize(main->WorkSize, ImGuiCond.Always);
            if (Ui.Begin("##debugger_hold", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoBackground))
            {
                ImDrawList* draw = ImGui.GetWindowDrawList();
                ImGui.ImDrawListAddRectFilled(draw, main->WorkPos, new ImVec2 { X = main->WorkPos.X + main->WorkSize.X, Y = main->WorkPos.Y + main->WorkSize.Y }, 0x30000000, 0f, ImDrawFlags.None);
            }

            Ui.End();
        }

        /// <summary>
        /// The Navigation menu: bake the meshes of every volume of the scene (or stop baking), and which meshes the viewport draws (the same setting as the viewport's Navigation list: one control, kept in the preferences).
        /// While the game plays the meshes are drawn with its agents and obstacles, and nothing is baked.
        /// </summary>
        private void DrawNavigationMenu(EditorProject project)
        {
            NavigationBaker baker = project.NavigationBaker;
            string? why = baker.WhyNotAll();
            if (IconUi.MenuItem(_icons, IconId.Forward, baker.IsBusy ? "Bake all volumes (baking...)" : "Bake all volumes", null, why is null && !baker.IsBusy))
            {
                _ = baker.StartAll();
            }

            if (why is not null)
            {
                Gui.Tooltip(why);
            }

            if (IconUi.MenuItem(_icons, IconId.Close, "Cancel baking", null, baker.IsBusy))
            {
                baker.CancelAll();
            }

            Ui.Separator();
            foreach ((NavigationGizmoMode mode, string label) in new[] { (NavigationGizmoMode.Off, "Show no meshes"), (NavigationGizmoMode.Selected, "Show the selected volumes' meshes"), (NavigationGizmoMode.All, "Show every volume's mesh") })
            {
                if (Gui.MenuItem(label, null, ctx.Gizmo.Navigation == mode, true))
                {
                    ctx.Gizmo.Navigation = mode;
                }
            }
        }

        /// <summary>
        /// The Effects menu: which particle effects play in the viewport while the scene is edited (the same setting as the viewport's Show list: one control, kept in the preferences), and Restart all and Pause for the preview.
        /// </summary>
        private void DrawEffectsMenu(EditorProject project)
        {
            EffectPreview preview = project.EffectPreview;
            bool editing = !project.IsPlaying;
            if (IconUi.MenuItem(_icons, IconId.Forward, "Restart every effect", null, editing))
            {
                preview.Restart(project.World.UserEntities().Where(e => project.World.Has<Weft.Rendering.ParticleEmitter>(e)).ToList());
            }

            if (IconUi.MenuItem(_icons, IconId.Forward, preview.Paused ? "Resume the preview" : "Pause the preview", null, editing, preview.Paused))
            {
                preview.TogglePause();
            }

            Ui.Separator();
            foreach ((EffectPreviewMode mode, string label) in new[] { (EffectPreviewMode.Off, "Preview no effects"), (EffectPreviewMode.Selected, "Preview the selected emitters"), (EffectPreviewMode.All, "Preview every emitter") })
            {
                if (Gui.MenuItem(label, null, ctx.Gizmo.Effects == mode, true))
                {
                    ctx.Gizmo.Effects = mode;
                }
            }
        }

        /// <summary>
        /// Play, Pause, Step and Stop as icon buttons in the middle of the menu bar. Play is lit green while the game plays (and starts it, or resumes it when paused), Pause is lit amber while it is paused, Step
        /// advances one frame of a paused game, Stop ends it. Play and Stop have the shortcut of <c>play.toggle</c>.
        /// </summary>
        private void DrawPlayControls(EditorProject project)
        {
            ImGuiStyle* style = ImGui.GetStyle();
            float button = IconUi.TextWidth(IconUi.Gap(IconUi.TextPoints)) + (style->FramePadding.X * 2f);
            float total = (button * 4f) + Gui.Scaled(20f) + (style->ItemSpacing.X * 4f);
            float barWidth = ImGui.GetWindowWidth();
            Gui.SameLine(0f);
            ImGui.SameLine(Math.Max(ImGui.GetCursorPosX() - style->ItemSpacing.X + 30f, (barWidth - total) * 0.5f), 0f);

            bool playing = project.IsPlaying;
            bool paused = project.IsPaused;
            bool held = project.Debugging.Holding; // stopped in the debugger
            string? toggle = ctx.Shortcut("play.toggle");

            Gui.Disabled(!playing && project.ImportBusy, () => // Play waits for an import to end
            {
                bool running = playing && !paused;
                string name = held ? "Continue (paused in the debugger)" : !playing ? "Play" : paused ? "Resume" : "Playing";
                ImVec4? lit = held ? EditorTheme.PausedAmber : running ? EditorTheme.PlayingGreen : null;
                if (StateButton(IconId.Play, "play", name, playing ? null : toggle, lit) && (held || !running))
                {
                    if (held)
                    {
                        project.Debugging.Continue();
                    }
                    else if (!playing)
                    {
                        TogglePlay(project);
                    }
                    else
                    {
                        project.IsPaused = false;
                    }
                }
            });

            Gui.SameLine();
            Gui.Disabled(playing || project.ImportBusy, () => DrawPlayMenu(project));

            Gui.SameLine();
            Gui.Disabled(!playing || held, () =>
            {
                if (StateButton(IconId.Pause, "pause", paused ? "Paused (click to resume)" : "Pause", null, paused ? EditorTheme.PausedAmber : null) && playing)
                {
                    project.IsPaused = !paused;
                }
            });

            Gui.SameLine();
            Gui.Disabled(!(playing && paused) || held, () =>
            {
                if (StateButton(IconId.Step, "step", "Step one frame", null, null) && playing && paused)
                {
                    project.Step(1f / 60f);
                }
            });

            Gui.SameLine();
            Gui.Disabled(!playing, () =>
            {
                if (StateButton(IconId.Stop, "stop", "Stop", playing ? toggle : null, null) && playing)
                {
                    TogglePlay(project);
                }
            });
        }

        private int _networkClients = 1;
        private float _networkLag;
        private float _networkLoss;

        // The button beside Play: a play that hosts a replication session, with clients of its own.
        private void DrawPlayMenu(EditorProject project)
        {
            if (Gui.SmallButton("...##play_menu"))
            {
                Gui.OpenPopup("##play_network");
            }

            Gui.Tooltip("Play as a network server, with clients");
            if (!Gui.BeginPopup("##play_network"))
            {
                return;
            }

            Ui.Text("Play as server with clients");
            for (int clients = 0; clients <= NetworkPlayOptions.MaxClients; clients++)
            {
                if (Gui.Button((_networkClients == clients ? "[" + clients + "]" : " " + clients + " ") + "##clients" + clients))
                {
                    _networkClients = clients;
                }

                if (clients < NetworkPlayOptions.MaxClients)
                {
                    Gui.SameLine();
                }
            }

            ImGui.SetNextItemWidth(Gui.Scaled(100f));
            _ = Gui.DragFloat("Lag, ms one way", ref _networkLag, 1f, 0f, 500f, "%.0f");
            ImGui.SetNextItemWidth(Gui.Scaled(100f));
            _ = Gui.DragFloat("Loss, percent", ref _networkLoss, 0.5f, 0f, 50f, "%.0f");
            Ui.Separator();
            if (Gui.Button("Play as server"))
            {
                Gui.ClosePopup();
                if (_export is { Busy: true })
                {
                    Say("An export is running: play when it has ended.");
                }
                else if (!project.PlayAsServer(new NetworkPlayOptions(_networkClients, (int)_networkLag, _networkLoss / 100f)) || project.PlayError is not null)
                {
                    Say("The game did not start as a server:\n" + project.PlayError);
                }
            }

            Gui.EndPopup();
        }

        // An icon button for the menu bar that is filled with a colour while the state it shows holds (null: the ordinary button).
        private bool StateButton(IconId icon, string id, string name, string? shortcut, ImVec4? lit)
        {
            if (lit is { } colour)
            {
                ImGui.PushStyleColorVec4(ImGuiCol.Button, colour);
                ImGui.PushStyleColorVec4(ImGuiCol.ButtonHovered, colour);
                ImGui.PushStyleColorVec4(ImGuiCol.ButtonActive, colour);
            }

            bool pressed = IconUi.IconButton(_icons, icon, id, name, shortcut, small: true);
            if (lit is not null)
            {
                ImGui.PopStyleColor(3);
            }

            return pressed;
        }

        private void DrawModals(EditorProject? project)
        {
            if (project?.TakeTerrainFileRequest() is { } terrainFile)
            {
                _heightmapEntity = terrainFile.Entity;
                if (terrainFile.Kind == TerrainFileRequest.Import)
                {
                    _dialogFlow.ImportHeightmap(terrainFile.Entity);
                }
                else
                {
                    _dialogFlow.ExportHeightmap(terrainFile.Entity);
                }
            }

            if (_openHeightmap is { } heightmapKind && project is not null)
            {
                _heightmapPath = "";
                Gui.OpenPopup(heightmapKind == DialogKind.ImportHeightmap ? "Import heightmap" : "Export heightmap");
            }

            foreach ((DialogKind kind, string title, string verb) in new[] { (DialogKind.ImportHeightmap, "Import heightmap", "Import"), (DialogKind.ExportHeightmap, "Export heightmap", "Export") })
            {
                if (project is not null && Modal(title))
                {
                    _openHeightmap = null;
                    Ui.Text("The system's file dialog is not available now (the log says why). Type the path of the PNG file.");
                    Gui.InputText("File", ref _heightmapPath);
                    if (Gui.Button(verb))
                    {
                        if (kind == DialogKind.ImportHeightmap)
                        {
                            _dialogFlow.ImportHeightmapPath(project, _heightmapEntity, _heightmapPath.Trim());
                        }
                        else
                        {
                            _dialogFlow.ExportHeightmapPath(project, _heightmapEntity, _heightmapPath.Trim());
                        }

                        Gui.ClosePopup();
                    }

                    Gui.SameLine();
                    if (Gui.Button("Cancel"))
                    {
                        Gui.ClosePopup();
                    }

                    Gui.EndPopup();
                }
            }

            if (_openSaveAs && project is not null)
            {
                _openSaveAs = false;
                _savePath = project.ScenePath ?? "res://scenes/untitled";
                Gui.OpenPopup("Save scene as");
            }

            if (_openOpen && project is not null)
            {
                _openOpen = false;
                Gui.OpenPopup("Open scene");
            }

            if (_openProjectPath)
            {
                _openProjectPath = false;
                _projectPath = project?.GameFolder ?? "";
                Gui.OpenPopup("Open project");
            }

            if (_openQuit)
            {
                _openQuit = false;
                Gui.OpenPopup("Unsaved changes");
            }

            if (_openQuitExport)
            {
                _openQuitExport = false;
                Gui.OpenPopup("Export running");
            }

            if (_openTracyHelp)
            {
                _openTracyHelp = false;
                Gui.OpenPopup("Profiling with Tracy");
            }

            if (_openConfirmSwitch)
            {
                _openConfirmSwitch = false;
                Gui.OpenPopup("Unsaved changes in this project");
            }

            if (_openUnsavedPrefabs && project is not null)
            {
                _openUnsavedPrefabs = false;
                Gui.OpenPopup("Unsaved prefab changes");
            }

            if (_openPrefabOverwrite && project is not null)
            {
                _openPrefabOverwrite = false;
                Gui.OpenPopup("Prefab changed on disk");
            }

            if (_openCreatePrefab && project is not null)
            {
                _openCreatePrefab = false;
                Gui.OpenPopup("Create prefab");
            }

            if (_drops.Pending is not null && !_clashAsked)
            {
                _clashAsked = true;
                Gui.OpenPopup("Files already in the project");
            }

            if (Message is not null)
            {
                Gui.OpenPopup("Message");
            }

            // The path entries below are what the editor falls back on when the system has no file dialog (see UseBuiltIn).
            if (project is not null && Modal("Save scene as"))
            {
                Gui.InputText("Path", ref _savePath);
                if (Gui.Button("Save"))
                {
                    if (!project.TrySaveSceneAs(_savePath, out string? error))
                    {
                        Say(error!);
                    }

                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (project is not null && Modal("Open scene"))
            {
                var scenes = project.SceneFiles();
                if (scenes.Count == 0)
                {
                    Ui.Text("There are no .wscn files in the game folder.");
                }

                foreach (string scene in scenes)
                {
                    if (Gui.Selectable(scene, project.ScenePath == scene))
                    {
                        if (!project.TryOpenScene(scene, out string? error))
                        {
                            Say(error!);
                        }

                        Gui.ClosePopup();
                    }
                }

                if (Gui.Button("Cancel"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (Modal("Open project"))
            {
                Ui.Text("The system's file dialog is not available now (the log says why). Type the path of the game folder.");
                Gui.InputText("Folder", ref _projectPath);
                if (Gui.Button("Open"))
                {
                    _dialogFlow.ChooseProject(_projectPath.Trim());
                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (project is not null && Modal("Unsaved changes"))
            {
                string prompt = project.HasUnsavedPrefabs && project.SceneDirty
                    ? "The scene and open prefabs have changes that are not saved."
                    : project.HasUnsavedPrefabs
                        ? "An open prefab has changes that are not saved."
                        : "The scene has changes that are not saved.";
                Ui.Text(prompt);
                if (Gui.Button("Save and quit"))
                {
                    _quit = SaveAllDirty(project);
                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Quit without saving"))
                {
                    _quit = true;
                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (Modal("Profiling with Tracy"))
            {
                foreach (string line in ProfilerPanel.TracyHelp)
                {
                    Ui.Text(line);
                }

                Ui.Text(Profiler.Enabled ? $"This build's client: Tracy {Profiler.ClientVersion / 10000}.{Profiler.ClientVersion / 100 % 100}.{Profiler.ClientVersion % 100}." : "This build has no Tracy client.");
                Ui.Text(ProfilerPanel.TracyStatus);
                if (Gui.Button("Close"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (Modal("Export running"))
            {
                Ui.Text("An export is running. Quitting waits for it to stop.");
                if (Gui.Button("Cancel the export and quit"))
                {
                    _export?.Model.Cancel();
                    _quitWhenExportEnds = true;
                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Keep exporting"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (Modal("Unsaved changes in this project"))
            {
                Ui.Text("The project has changes that are not saved. Opening another project closes this one.");
                if (project is not null && (!project.SceneDirty || project.ScenePath is not null) && Gui.Button("Save and open"))
                {
                    if (SaveAllDirty(project))
                    {
                        _switchTo = _confirmSwitch;
                    }

                    _confirmSwitch = null;
                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Open without saving"))
                {
                    _switchTo = _confirmSwitch;
                    _confirmSwitch = null;
                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    _confirmSwitch = null;
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (project is not null && Modal("Unsaved prefab changes"))
            {
                Ui.Text("An open prefab has changes that are not saved.");
                int from = _pendingStageAction == StageExitAction.CloseStages ? _pendingStageExit : 0;
                bool allWritable = project.PrefabStages.Skip(from).Where(static s => s.Dirty).All(static s => s.CanSave);
                if (allWritable && Gui.Button("Save"))
                {
                    if (project.TrySaveAllDirtyStages(out string? error, from))
                    {
                        RunPendingStageAction(project);
                    }
                    else if (error is not null)
                    {
                        Say(error);
                        _pendingStageAction = StageExitAction.None;
                    }

                    Gui.ClosePopup();
                }

                if (allWritable)
                {
                    Gui.SameLine();
                }

                if (Gui.Button("Discard"))
                {
                    RunPendingStageAction(project);
                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    _pendingStageAction = StageExitAction.None;
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (project is not null && Modal("Prefab changed on disk"))
            {
                Ui.Text($"{project.ActiveStage?.Path ?? "The prefab"} changed on disk since it was opened. Overwrite it?");
                if (Gui.Button("Overwrite"))
                {
                    if (!project.TrySaveActiveStage(out string? error, overwrite: true) && error is not null)
                    {
                        Say(error);
                    }

                    Gui.ClosePopup();
                }

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (project is not null && Modal("Create prefab"))
            {
                Ui.Text("Save the entity and its children as a prefab asset:");
                Gui.InputText("Path", ref _createPrefabPath);
                bool blank = string.IsNullOrWhiteSpace(_createPrefabPath);
                Gui.Disabled(blank, () =>
                {
                    if (Gui.Button("Create"))
                    {
                        if (!project.TryCreatePrefab(_createPrefabEntity, _createPrefabPath.Trim(), out string? error) && error is not null)
                        {
                            Say(error);
                        }

                        Gui.ClosePopup();
                    }
                });

                Gui.SameLine();
                if (Gui.Button("Cancel"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (Modal("Files already in the project"))
            {
                DrawClashes();
            }

            if (Modal("Message"))
            {
                Ui.Text(Message ?? "");
                if (Gui.Button("OK"))
                {
                    Message = null;
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }
        }

        /// <summary>The question when dropped files have the names of files the project has: what to do with them (see <see cref="DropFlow.Resolve"/>).</summary>
        private void DrawClashes()
        {
            if (_drops.Pending is not { } pending)
            {
                _clashAsked = false;
                Gui.ClosePopup();
                Gui.EndPopup();
                return;
            }

            Ui.Text($"{pending.Clashes.Count} of the files you dropped have the name of a file the project has:");
            foreach (string clash in pending.Clashes.Take(8))
            {
                Ui.Text("  " + clash);
            }

            if (pending.Clashes.Count > 8)
            {
                Ui.Text($"  ... and {pending.Clashes.Count - 8} more");
            }

            void Answer(ClashPolicy? choice)
            {
                _drops.Resolve(choice);
                _clashAsked = false;
                Gui.ClosePopup();
            }

            if (Gui.Button("Keep both"))
            {
                Answer(ClashPolicy.KeepBoth);
            }

            Gui.Tooltip("The dropped files get a free name (name 2). Nothing in the project changes.");
            Gui.SameLine();
            if (Gui.Button("Skip them"))
            {
                Answer(ClashPolicy.Skip);
            }

            Gui.SameLine();
            if (Gui.Button("Replace"))
            {
                Answer(ClashPolicy.Replace);
            }

            Gui.Tooltip("Overwrites the project's files with the dropped ones. This cannot be undone. The assets keep their UID and import settings.");
            Gui.SameLine();
            if (Gui.Button("Cancel"))
            {
                Answer(null);
            }

            Gui.EndPopup();
        }

        private void RunPendingStageAction(EditorProject project)
        {
            StageExitAction action = _pendingStageAction;
            _pendingStageAction = StageExitAction.None;
            switch (action)
            {
                case StageExitAction.CloseStages:
                    project.ClosePrefabStagesTo(_pendingStageExit);
                    break;
                case StageExitAction.NewScene:
                    project.NewScene();
                    break;
                case StageExitAction.OpenScene:
                    project.ExitPrefabMode();
                    _dialogFlow.OpenScene();
                    break;
            }
        }

        private static bool Modal(string title)
        {
            fixed (byte* name = Weft.Interop.Utf8.ToZeroTerminated(title))
            {
                return ImGui.BeginPopupModal(name, null, ImGuiWindowFlags.AlwaysAutoResize);
            }
        }
    }
}
