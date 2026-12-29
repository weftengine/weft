using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Editor.Panels;
using Weft.Editor.Preview;
using Weft.Editor.Recovery;
using Weft.Editor.Search;
using Weft.Editor.Thumbnails;
using Weft.Editor.Windows;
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
public static unsafe partial class EditorApp
{
    /// <summary>The height of a line of the editor's text in points, before the interface scale of the preferences.</summary>
    internal const float FontSize = 14f;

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
        try
        {
            (int startWidth, int startHeight) = StartSize(1600, 900);
            using var window = new Window(WindowTitle(gameFolder), startWidth, startHeight, WindowOptions.Resizable | WindowOptions.HighPixelDensity | GraphicsDevice.RequiredWindowOptions());
            _ = EngineIcon.Apply(window); // the Weft mark; a driver without window icons only returns false
            using var device = GraphicsDevice.Create(new GraphicsDeviceOptions { ApplicationName = "Weft editor", Window = window });
            CrashHandler.SetContext("GPU", device.Name);
            using var loop = device.CreateFrameLoop();   // what the windows show (the scene, the thumbnails) is drawn in its frames, whether or not the main window can be seen; each window has a loop of its own to be shown with
            ShaderLibrary shaders = ShaderLibrary.Standard(Path.Combine(UserFolders.LocalApplicationData, "Weft", "ShaderCache"));
            using var host = new ImGuiHost();
            EditorFonts.Load(host, FontSize); // Inter Regular and Bold: shared with Weft.UI
            EditorTheme.Select(preferences.BuildPalette());
            EditorTheme.Apply();
            host.EnableDocking();
            string layout = Path.Combine(EditorFolder, "imgui.ini");
            bool hasLayout = File.Exists(layout);
            using var main = new EditorWindow(PanelPlaces.Main, window, device, host, ownsWindow: false);
            main.KeepLayoutIn(layout);
            using var imgui = new ImGuiRenderer(device, shaders);

            // The thumbnail renderer is declared before the projects, so that it is disposed after them: a project frees its thumbnails first, then this one goes, then the device.
            using var thumbnailGpu = new ThumbnailGpuSource(device, shaders);
            using var icons = new EditorIcons(thumbnailGpu.Get); // uploads through the thumbnail renderer: declared after it, so it is disposed first, with the frames done and before the device
            using var projects = new ProjectHost();
            using var app = new Frames(log, main, device, loop, imgui, shaders, projects, thumbnailGpu, icons, new SdlFileDialogs(window), preferences, hasLayout);
            if (gameFolder is not null && !projects.TryOpen(gameFolder, user, out string? error))
            {
                Console.Error.WriteLine(error);
                return 2;
            }

            app.ShowStartupProblems();

            app.Loop();
            device.WaitIdle();
            app.Release();
            return device.ValidationErrorCount == 0 ? 0 : 3;
        }
        finally
        {
            EditorFonts.Clear();
            PlatformHost.Shutdown();
        }
    }

    /// <summary>The name in the window's title bar and on the start screen: the program and the engine's version.</summary>
    private static string TitleName => "Weft Editor " + Weft.Core.EngineVersion.Text;

    /// <summary>The window title for the game folder being edited (none: the start screen).</summary>
    private static string WindowTitle(string? gameFolder) =>
        gameFolder is null ? TitleName : TitleName + ": " + Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameFolder)));

    /// <summary>The frame loop and the panels it draws.</summary>
    private sealed partial class Frames : IDisposable
    {
        private readonly EditorLog _log;
        private readonly Window _window;
        private readonly GraphicsDevice _device;
        private readonly FrameLoop _loop;
        private readonly ImGuiRenderer _imgui;
        private readonly ShaderLibrary _shaders;
        private readonly ProjectHost _projects;
        private readonly ThumbnailGpuSource _thumbnailGpu;
        private readonly EditorIcons _icons;
        private readonly DialogFlow _dialogFlow;
        private readonly DropFlow _drops;
        private readonly PanelDropSurface _dropSurface = new();
        private readonly EditorPreferences _prefs;
        private readonly Keymap _keymap = new();
        private readonly GizmoSettings _gizmo = new();
        private readonly ImGuiKeyState _keys;
        private readonly SettingsWindow _settings;
        private readonly NewProjectDialog _newProject;
        private readonly List<string> _startupProblems = [];
        private (string Folder, string? Scene) _recordedScene;
        private readonly ConsolePanel _console = new();
        private readonly RenderGraphPanel _graph = new();
        private readonly MaterialGraphPanel _materialGraph = new();
        private readonly AnimationGraphPanel _animationGraph = new();
        private readonly SkeletonPanel _skeleton = new();
        private readonly CurvePanel _curve = new();
        private readonly EngineObjectsPanel _engineObjects = new();
        private readonly ViewportPanel _viewport;
        private readonly QuickSearchWindow _quickSearch;
        private Func<ulong, int>? _particlesAlive;
        private EditorContext? _context;
        private HierarchyPanel _hierarchy = new();
        private InspectorPanel _inspector = new();
        private AssetBrowserPanel _assets = new();
        private readonly PackageDialogs _packageDialogs = new();
        private readonly ExportKey _exportKey = new();   // the pack key of this run of the editor: the environment's, or one typed into the Export dialog; never saved
        private readonly IFileDialogs _dialogs;
        private ExportWindow? _export;
        private bool _openQuitExport;
        private bool _openTracyHelp;
        private bool _quitWhenExportEnds;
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

        private bool _quit;

        /// <summary>The copies of the open project's unsaved work, and what an editor that did not close left of it.</summary>
        private Autosave? _autosave;

        /// <summary>The game folder the user chose and the editor will switch to at the start of the next frame (a switch in the middle of a frame would draw half of it for each project).</summary>
        private string? _switchTo;

        /// <summary>The question about unsaved work, for everything that closes some.</summary>
        private readonly LeaveGate _leave;
        private bool _openPrefabOverwrite;
        private Entity _createPrefabEntity;
        private string _createPrefabPath = "";
        private bool _openCreatePrefab;

        public Frames(EditorLog log, EditorWindow main, GraphicsDevice device, FrameLoop loop, ImGuiRenderer imgui, ShaderLibrary shaders, ProjectHost projects, ThumbnailGpuSource thumbnailGpu, EditorIcons icons, IFileDialogs dialogs, EditorPreferences prefs, bool hasLayout)
        {
            _log = log;
            _main = _drawing = _active = _dialogsIn = main;
            _window = main.Window;
            _device = device;
            _loop = loop;
            _imgui = imgui;
            _shaders = shaders;
            _projects = projects;
            _thumbnailGpu = thumbnailGpu;
            _icons = icons;
            _layout = hasLayout ? null : PanelLayouts.Default;
            _prefs = prefs;
            _dialogs = dialogs;
            _keys = new ImGuiKeyState();
            _startupProblems.AddRange(prefs.Problems);
            _startupProblems.AddRange(prefs.AttachKeymap(_keymap));
            prefs.ApplyTo(_gizmo);
            _settings = new SettingsWindow(prefs, _keymap, _gizmo, _keys) { Icons = icons };
            _dialogFlow = new DialogFlow(dialogs, () => _projects.Current, Say, RequestProject, RequestScene, UseBuiltIn);
            _newProject = new NewProjectDialog(dialogs, _dialogFlow.ChooseProject) { Icons = icons };
            _leave = new LeaveGate(Say, then => _dialogFlow.SaveSceneAs(then));
            _drops = new DropFlow(() => _projects.Current, _dropSurface, Say);
            PlatformHost.FilesDropped += _drops.Handle;
            _viewport = new ViewportPanel { ToggleAlone = ToggleMaximized };
            _quickSearch = new QuickSearchWindow(new QuickSearch(Searchable, () => ctx.Project.Catalog.Version));
            _panels = AllPanels();
            _places = PanelPlaces.Parse(prefs.Windows, [.. _panels.Select(p => p.Name)]);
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

            _leave.Ask("Open another project", _projects.Current?.Unsaved() ?? [], () => _switchTo = folder);
        }

        /// <summary>The user chose a scene to open: after the question about unsaved changes, it replaces the open one.</summary>
        private void RequestScene(string path)
        {
            if (_projects.Current is not { } project)
            {
                return;
            }

            _leave.Ask("Open another scene", project.UnsavedInWorld(), () =>
            {
                if (!project.TryOpenScene(path, out string? error))
                {
                    Say(error!);
                }
            });
        }

        /// <summary>The user chose a graph to open in <paramref name="panel"/>: the graph that is open there is asked about first, unless it is the same one.</summary>
        private void RequestGraph(EditorProject project, GraphPanelBase panel, string path) =>
            _leave.Ask("Open another graph", panel.Model is { } open && !panel.Shows(path) ? [.. project.Unsaved(open)] : [], () => panel.OpenGraph(project, path));

        /// <summary>Frees what the graph editors hold (the canvases' editor contexts and the material preview).</summary>
        public void Dispose()
        {
            _materialGraph.Dispose();
            _animationGraph.Dispose();
            CloseWindows();
        }

        private void OnClosing(EditorProject project)
        {
            // The copies of unsaved work stay: this also runs when the editor fails. A close that was asked for has removed them by now (see Release and SwitchProject).
            _autosave?.Dispose();
            _autosave = null;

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
            _leave.Cancel();
            _openPrefabOverwrite = false;
            _openCreatePrefab = false;
            _device.WaitIdle();   // the frames of every window, which show what goes next
            FreeDeferred();
            ctx.Viewport?.Dispose();
            ctx.Viewport = null;

            // The thumbnails are made from this project's files and sampled by the frames just waited for: they go before the project does (the renderer that made them lives on, until the editor ends).
            ctx.Thumbnails?.Dispose();
            ctx.Thumbnails = null;
            ctx.Preview?.Dispose();
            ctx.Preview = null;
            ctx.ClipPreview?.Dispose();
            ctx.ClipPreview = null;
            ctx.SkeletonPreview?.Dispose();
            ctx.SkeletonPreview = null;
            ctx.GraphPreview?.Dispose();
            ctx.GraphPreview = null;
            ctx.MaterialPreview?.Dispose();
            ctx.MaterialPreview = null;
            ctx.PreviewModels?.Dispose();
            ctx.PreviewModels = null;
            _materialGraph.Close();
            _animationGraph.Close();
            _skeleton.Close();
            _curve.Close();
        }

        private void OnOpened(EditorProject project)
        {
            if (_context is null)
            {
                _prefs.ApplyTo(project.Browser);
                _context = new EditorContext(project, new EditorCamera(), _log) { Preferences = _prefs, Keymap = _keymap, Gizmo = _gizmo, Keys = _keys, Drops = _drops, Icons = _icons };
            }
            else
            {
                _context.Project = project;
                _context.Camera.Reset();
                _context.ForgetStages();
                _context.Message = null;
            }

            _startMessage = null;

            // Panels keep what they looked at (a rename in progress, the folder shown): a new project starts them afresh.
            _hierarchy = new HierarchyPanel();
            _inspector = new InspectorPanel();
            _assets = new AssetBrowserPanel();
            _export = new ExportWindow(new ExportDialogModel(new EditorExportHost(project), _exportKey, _prefs), _dialogs, _context.Clipboard) { Icons = _icons };

            _context.Thumbnails = new ThumbnailService(new ProjectThumbnailContent(project, _thumbnailGpu.Caps), _thumbnailGpu.Get);
            _context.PreviewModels = new ThumbnailService(new ProjectThumbnailContent(project, _thumbnailGpu.Caps, ThumbnailGpuSource.PreviewSize), _thumbnailGpu.GetPreview, new ThumbnailOptions { ByteBudget = 24L * 1024 * 1024, MaxEntries = 8, ModelsPerUpdate = 1, MaxWorkers = 1, MaxInFlight = 2 });
            _context.Preview = new AssetPreview(project, _thumbnailGpu.Get);
            _context.ClipPreview = new ClipPreview(project, _thumbnailGpu.GetPreview, _thumbnailGpu.Caps);
            _context.SkeletonPreview = new ClipPreview(project, _thumbnailGpu.GetView, _thumbnailGpu.Caps);
            _context.GraphPreview = new ClipPreview(project, _thumbnailGpu.GetPreview, _thumbnailGpu.Caps);
            _context.MaterialPreview = new MaterialPreview();
            _context.RequestExitPrefabStages = targetCount => RequestExitPrefabStages(project, targetCount);
            _context.RequestSaveActiveStage = () => _ = SaveActiveStage(project);
            _context.RequestCreatePrefab = entity => OpenCreatePrefab(project, entity);
            _context.OpenMaterialGraph = path => RequestGraph(project, _materialGraph, path);   // like the ones above: for this project, not the first one of the run
            _context.OpenAnimationGraph = path => RequestGraph(project, _animationGraph, path);
            _context.OpenSkeleton = path => _skeleton.OpenSkeleton(project, path);
            _context.OpenCurve = path => _curve.OpenCurve(project, path);
            _context.OpenScene = RequestScene;
            _context.OpenExternally = path => _ = SystemOpen.Open(path);
            project.SessionReplacing += () =>
            {
                ctx.Viewport?.Dispose();
                ctx.Viewport = null;
                ctx.Thumbnails?.CancelLoads();   // the workers read the session's files, which go next: they are stopped and waited for
                ctx.PreviewModels?.CancelLoads();
                ctx.Preview?.CancelLoads();
                ctx.ClipPreview?.CancelLoads();
                ctx.SkeletonPreview?.CancelLoads();
                ctx.GraphPreview?.CancelLoads();
                ctx.MaterialPreview?.CancelLoads();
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
            _autosave = new Autosave(project, Path.Combine(EditorFolder, "recovery"), TimeProvider.System, () => _prefs.AutosaveMinutes);
            project.ImportOutdated();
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
            _prefs.Windows = _places.Format();
            if (project is not null)
            {
                string folder = Path.GetFullPath(project.GameFolder);
                if (_recordedScene != (folder, project.ScenePath))
                {
                    _recordedScene = (folder, project.ScenePath);
                    _prefs.SetLastScene(folder, project.ScenePath);
                }

                _prefs.CaptureFrom(project.Browser);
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
            ctx.Gizmo.KeepView(project.Session.DebugView);
            ctx.Viewport = new ViewportRenderer(_device, _shaders, project.Session, _loop.FramesInFlight, project.IsPlaying, () => ctx.ViewportFocused, () => ctx.ViewportHovered);
        }

        /// <summary>Lets go of the open project's GPU objects; the loop has ended.</summary>
        public void Release()
        {
            PlatformHost.FilesDropped -= _drops.Handle;
            _autosave?.End();
            _projects.Close();
            _prefs.Flush();
        }

        private void SwitchProject(string folder)
        {
            if (Directory.Exists(folder))
            {
                _autosave?.End();   // the question about unsaved changes was answered: what was not saved was dropped on purpose
            }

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

        /// <summary>
        /// What starts the game at the beginning of the next frame, or null. A game with a debugger may stop in the code that runs as it starts (and waits for a debugger first): that happens inside Play, where no frame of the
        /// interface may be open, or none could be drawn meanwhile.
        /// </summary>
        private Action<EditorProject>? _start;

        public void Loop()
        {
            _previous = 0;
            while (!_quit)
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
                if (_start is { } start)
                {
                    _start = null;
                    if (project is { IsPlaying: false })
                    {
                        start(project);
                    }
                }

                project?.ApplyPendingStop();
                // The close button of the window, the system or a signal that ends the application, or an export that was cancelled to quit and has ended.
                if (PlatformHost.TakeQuitRequest(_window) || (_quitWhenExportEnds && _export is not { Busy: true }))
                {
                    _quitWhenExportEnds = false;
                    RequestQuit(project);
                    if (_quit)
                    {
                        break;
                    }
                }

                if (project is not null)
                {
                    using ProfilerZone updateZone = Profiler.Zone(s_updateZone);
                    ctx.Viewport?.UpdateInput(WindowOf("Viewport").Window);
                    project.EffectPreview.Mode = ctx.Gizmo.Effects;
                    project.EffectPreview.Visible = _viewport.Wanted;
                    project.EffectPreview.LiveCount ??= _particlesAlive ??= id => ctx.Viewport?.Renderer.ParticlesAliveOf(id) ?? -1;
                    project.Update(delta); // a script that stops in the debugger inside this call has the interface drawn by HeldFrame
                    _drops.Update(); // reports an import that has ended and places the models of a drop on the viewport
                    _autosave?.Update();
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

        /// <summary>Every way to quit ends here: after an export that runs has been cancelled and the question about unsaved changes answered.</summary>
        private void RequestQuit(EditorProject? project)
        {
            if (_export is { Busy: true })
            {
                _openQuitExport = true;
            }
            else
            {
                _leave.Ask("Quit", project?.Unsaved() ?? [], () => _quit = true);
            }
        }

        /// <summary>
        /// One frame of the interface: its panels, then the scene and the panels recorded and presented. <paramref name="held"/> is a frame drawn while a script is stopped in the debugger (see <see cref="DrawHeldFrame"/>):
        /// the game is neither run nor drawn, so that its last frame stays in the viewport.
        /// </summary>
        private void RunFrame(EditorProject? project, float delta, double now, bool held)
        {
            SyncWindows(project);
            Frame frame = _loop.BeginFrame()!;   // without a window it always begins
            GiveDeferredTo(frame);
            _inFrame = true;
            bool shown;
            if (project is not null && ctx.Viewport is { } viewport)
            {
                viewport.Frozen = held; // the game is stopped: the viewport shows the last image it drew
            }

            try
            {
                using (ProfilerZone uiZone = Profiler.Zone(s_uiZone))
                {
                    KeepPreferences(project);
                    if (project is not null)
                    {
                        ctx.ThumbnailGpu = _thumbnailGpu;
                        ctx.Defer = Defer;
                    }

                    foreach (EditorWindow window in InDrawingOrder())
                    {
                        BeginWindow(window, delta);
                        if (window != _main)
                        {
                            DrawOther(window, project!, frame, delta, now);   // only while a project is open
                        }
                        else
                        {
                            DrawUi(project, frame, delta, now);
                            if (project is not null)
                            {
                                ctx.ProfilerData = new DevOverlayData { GpuName = _device.Name, CpuFrameMilliseconds = _cpuMilliseconds, GpuTimings = _loop.Timings, ShaderErrors = [] };
                                ctx.Profiler.Draw(ctx.ProfilerData);
                            }
                        }

                        EndWindow(window);
                    }

                    _main.Host.MakeCurrent();
                    if (project is not null)
                    {
                        RecordDropSurface();
                    }
                }

                using ProfilerZone recordZone = Profiler.Zone(s_recordZone);
                // What the thumbnails draw is submitted first, on the same queue, then the scene, then the windows that show them.
                UpdateThumbnails(project, delta, now);
                DrawScene(project, frame, held);
                _loop.EndFrame(frame);
                shown = PresentWindows();
            }
            finally
            {
                _inFrame = false;
            }

            if (!shown)
            {
                Thread.Sleep(10); // the main window cannot be seen: nothing waits for the screen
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
            _inFrame = true;
            bool shown;
            try
            {
                BeginWindow(_main, 1f / 60f);
                DrawStartupWindow(project.Debugging, project);
                EndWindow(_main);
                shown = _main.Present(_imgui);   // the other windows keep their last picture: there is no project to draw their panels of
            }
            finally
            {
                _inFrame = false;
            }

            if (!shown)
            {
                Thread.Sleep(10); // a minimized window: nothing waits for the screen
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
                    ImGui.Spacing();
                    if (Gui.Button("Continue"))
                    {
                        debugging.Continue();
                    }
                }
                else
                {
                    Ui.Text($"Waiting for a debugger on port {debugging.ListeningPort}.");
                    Ui.Text("Attach from your editor: the game starts once the debugger has set its breakpoints.");
                    ImGui.Spacing();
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
        private void UpdateThumbnails(EditorProject? project, float delta, double now)
        {
            if (project is not null && ctx.Thumbnails is { } thumbnails)
            {
                thumbnails.Update(Defer, now, allowWork: !project.IsPlaying && !project.ImportBusy);
            }

            if (project is not null)
            {
                ctx.PreviewModels?.Update(Defer, now, allowWork: !project.IsPlaying && !project.ImportBusy);
                ctx.Preview?.Update(Defer);
                ctx.ClipPreview?.Update(delta, Defer);
                ctx.SkeletonPreview?.Update(delta, Defer);
                ctx.GraphPreview?.Update(delta, Defer);
            }
        }

        /// <summary>Records the scene as the viewport shows it into the frame.</summary>
        private void DrawScene(EditorProject? project, Frame frame, bool held)
        {
            if (project is not null && _viewport.Wanted && ctx.Viewport is { } viewport && !held)
            {
                // Through the camera of the game that plays, the game is seen as a player sees it: the grid, the outlines and the marks are for the editor's camera.
                bool asPlayer = project.IsPlaying && viewport.UsedGameCamera;
                Func<Entity, bool>? visible = project.IsPlaying || !project.Marks.HasHidden ? null : project.Marks.VisibleFilter;
                if (ctx.Gizmo.ShowGrid && !asPlayer)
                {
                    EditorHelpers.DrawGrid(project.Session.DebugDraw, ctx.Camera.Target, ctx.Camera.Distance);
                }

                if (ctx.Gizmo.ShowHelpers && !asPlayer)
                {
                    EditorHelpers.Draw(project.World, project.Session.Models, project.Session.DebugDraw, project.Selected, project.Session.Effects, project.Session.Terrain, visible);
                    foreach (Weft.Reflection.Entity selected in project.Selected.Items)
                    {
                        if (visible is not null && !visible(selected))
                        {
                            continue;
                        }

                        // The parts of a ragdoll that is not in the physics world (when it is, the physics debug drawing shows where its bodies are).
                        if (project.World.IsAlive(selected) && Editing.RagdollGizmos.HasShape(project.World, selected) && !(project.IsPlaying && project.Session.Physics.HasRagdoll(selected))
                            && project.World.TryGet(selected, out Weft.Ecs.WorldTransform placed))
                        {
                            _ = Editing.RagdollGizmos.Draw(project.Session.DebugDraw, project.World, project.ModelRagdolls, selected, placed.ToTrs());
                        }

                        _ = Editing.SkeletonGizmos.DrawAttached(project.Session.DebugDraw, project.World, project.Session.Models, project.IsPlaying ? project.Session.Animation : null, selected);
                        _ = Editing.SkeletonGizmos.DrawGoal(project.Session.DebugDraw, project.World, project.Session.Models, project.IsPlaying ? project.Session.Animation : null, selected);
                        _ = Editing.SkeletonGizmos.DrawLook(project.Session.DebugDraw, project.World, project.Session.Models, project.IsPlaying ? project.Session.Animation : null, selected);
                    }
                }

                if (ctx.Gizmo.Colliders != Editing.ColliderGizmoMode.Off)
                {
                    Editing.ColliderGizmos.Draw(project.Session.DebugDraw, project.World, new Editing.ProjectColliderSource(project), ctx.Gizmo.Colliders, project.Selected.Items, visible);
                }

                if (ctx.DropJoint is { } over)
                {
                    _ = Editing.SkeletonGizmos.Draw(project.Session.DebugDraw, project.World, project.Session.Models, null, over.Character, over.Joint);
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

                    _ = Editing.NavigationGizmos.DrawMeshes(project.Session.Navigation, project.Session.DebugDraw, project.World, ctx.Gizmo.Navigation, project.Selected.Items, visible);
                    _ = Editing.NavigationGizmos.DrawAllShapes(project.Session.DebugDraw, project.World, ctx.Gizmo.Navigation, project.Selected.Items, visible);
                }

                viewport.Render(frame, project.World, ctx.Camera, project.IsPlaying, ctx.Gizmo.PreferGameCamera, WindowOf("Viewport").Window.PixelDensity, visible);
            }
        }

        private void DrawUi(EditorProject? project, Frame frame, float delta, double now)
        {
            if (project is null)
            {
                DrawStart();
                _settings.Draw(null);
                _newProject.Draw();
                DrawModals(null);
                _dropSurface.ViewportRect = _dropSurface.AssetsRect = null;
                _dropSurface.ModalOpen = Gui.AnyPopupOpen();
                return;
            }

            KeyboardOf(_main, project, () => DrawMain(project, frame, delta, now));
        }

        private void DrawMain(EditorProject project, Frame frame, float delta, double now)
        {
            ImGuiViewport* main = ImGui.GetMainViewport();

            // The bars take their part of the window first; the panels are docked in what is left.
            DrawMenu(project);
            DrawToolbar(project, main);
            DrawStatusBar(project, main, delta);

            uint dock = LayPanels(main);
            DrawDialogs(_main, project);
            DrawPanels(_main, dock, frame, delta, now);
            _settings.Draw(ctx);
            _export?.Draw();
            DrawBlockers(_main, project);
        }

        /// <summary>What the panels drew this frame, for routing the files the user drops before the next one (see <see cref="PanelDropSurface"/>).</summary>
        private void RecordDropSurface()
        {
            _dropSurface.ViewportRect = _viewport.WindowRect;
            _dropSurface.ViewportWindow = WindowOf("Viewport").Window.Id;
            _dropSurface.AssetsRect = _assets.WindowRect;
            _dropSurface.AssetsWindow = WindowOf("Assets").Window.Id;
            _dropSurface.AssetFolder = _assets.Folder;
            _dropSurface.Placer = point => _viewport.PlacementAt(ctx, point);
            _dropSurface.ModalOpen = _popupOpen;
        }

        /// <summary>The global shortcuts: what each action of the keymap does and when it is allowed. Only one fires per frame.</summary>
        private List<(string Id, Func<bool> Enabled, Action Run)>? _shortcuts;

        /// <summary>File &gt; Open recent: the projects that were opened lately, the latest first.</summary>
        private void DrawRecentMenu()
        {
            if (IconUi.BeginMenu(_icons, IconId.History, "Open recent", _prefs.Recent.Count > 0 && !_dialogFlow.Busy))
            {
                foreach (string folder in _prefs.Recent.ToArray())
                {
                    if (IconUi.MenuItem(_icons, IconId.Folder, folder))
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
                ("edit.undo", Editing, () => project.Undo()),
                ("edit.redo", Editing, () => project.Redo()),
                ("edit.copy", () => true, () => project.Copy(ctx.Clipboard)),
                ("edit.cut", Editing, () => project.Cut(ctx.Clipboard)),
                ("edit.paste", Editing, () => project.Paste(ctx.Clipboard)),
                ("edit.paste_child", Editing, () => project.Paste(ctx.Clipboard, project.Selected.Active)),
                ("edit.duplicate", Editing, () => project.Duplicate(project.Selected.TopLevel())),
                ("entity.hide", () => Editing() && project.Selected.Count > 0, () => project.Marks.ToggleHidden(project.Selected.Items)),
                ("entity.show_all", () => Editing() && project.Marks.Any, () => project.Marks.Clear()),
                ("entity.lock", () => Editing() && project.Selected.Count > 0, () => project.Marks.ToggleLocked(project.Selected.Items)),
                ("file.new", () => !_dialogFlow.Busy, () => NewScene(project)),
                ("file.open", () => !_dialogFlow.Busy, () => _dialogFlow.OpenScene()),
                ("file.save", () => true, () => _ = Save(project)),
                ("file.save_as", () => !project.InPrefabMode, () => _dialogFlow.SaveSceneAs()),
                ("play.toggle", () => true, () => TogglePlay(project)),
                ("edit.search", () => !Gui.AnyPopupOpen(), _quickSearch.Open),
                ("view.maximize", () => true, ToggleMaximized),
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

        /// <summary>Starts an empty scene, after the question about what is not saved.</summary>
        private void NewScene(EditorProject project) => _leave.Ask("New scene", project.UnsavedInWorld(), () =>
        {
            if (!project.TryNewScene(out string? error))
            {
                Say(error!);
            }
        });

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

        private void RequestExitPrefabStages(EditorProject project, int targetCount)
        {
            _leave.Ask("Close the prefab", project.UnsavedStages(targetCount), () => project.ClosePrefabStagesTo(targetCount));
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

        private void TogglePlay(EditorProject project)
        {
            if (project.IsPlaying)
            {
                project.Stop();
                return;
            }

            RequestStart(p =>
            {
                if (!p.Play())
                {
                    Say("The game did not start:\n" + p.PlayError);
                }
            });
        }

        private void RequestStart(Action<EditorProject> start)
        {
            if (_export is { Busy: true })
            {
                Say("An export is running: play when it has ended.");
                return;
            }

            _start = start;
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
                if (IconUi.MenuItem(_icons, IconId.NewFile, "New scene", ctx.Shortcut("file.new"), dialogFree)) // a Save as that is answered after a New scene would write the empty scene
                {
                    NewScene(project);
                }

                if (IconUi.MenuItem(_icons, IconId.FolderOpen, "Open scene...", ctx.Shortcut("file.open"), dialogFree))
                {
                    _dialogFlow.OpenScene();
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
                if (IconUi.MenuItem(_icons, IconId.New, "New project..."))
                {
                    ShowNewProject();
                }

                if (IconUi.MenuItem(_icons, IconId.FolderOpen, "Open project...", null, dialogFree))
                {
                    _dialogFlow.OpenProject();
                }

                DrawRecentMenu();
                Ui.Separator();
                if (IconUi.MenuItem(_icons, IconId.Quit, "Quit"))
                {
                    RequestQuit(project);
                }

                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Edit", !held))
            {
                bool editing = !project.IsPlaying;
                if (IconUi.MenuItem(_icons, IconId.Undo, project.UndoName is { } undo ? $"Undo {undo}" : "Undo", ctx.Shortcut("edit.undo"), editing && project.UndoName is not null))
                {
                    project.Undo();
                }

                if (IconUi.MenuItem(_icons, IconId.Redo, project.RedoName is { } redo ? $"Redo {redo}" : "Redo", ctx.Shortcut("edit.redo"), editing && project.RedoName is not null))
                {
                    project.Redo();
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
                if (IconUi.MenuItem(_icons, IconId.Search, "Search...", ctx.Shortcut("edit.search")))
                {
                    _quickSearch.Open();
                }

                if (IconUi.MenuItem(_icons, IconId.Preferences, "Settings..."))
                {
                    _settings.ShowEditor();
                }

                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Entity", !project.IsPlaying && !held))
            {
                HierarchyPanel.CreateMenu(_icons, project, default)?.Invoke();
                Ui.Separator();
                HierarchyPanel.DrawMarksMenu(ctx);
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
                if (IconUi.MenuItem(_icons, IconId.Settings, "Settings..."))
                {
                    _settings.ShowProject();
                }

                if (IconUi.MenuItem(_icons, IconId.Export, "Export...", selected: _export?.IsOpen ?? false))
                {
                    _export?.Show();
                }

                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Window", !held))
            {
                DrawWindowMenu();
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
                if (IconUi.MenuItem(_icons, IconId.Layout, "RmlUi debugger", enabled: project.IsPlaying, selected: rml))
                {
                    project.Session.Ui.Debugger = !rml;
                }

                if (IconUi.MenuItem(_icons, IconId.Data, "Engine objects", selected: _engineObjects.IsOpen))
                {
                    _engineObjects.Toggle();
                }

                if (IconUi.MenuItem(_icons, IconId.Speed, "Profiling with Tracy..."))
                {
                    _openTracyHelp = true;
                }

                Ui.Separator();
                DrawLuauDebuggerMenu(project);
                Gui.EndMenu();
            }

            float menusEnd = ImGui.GetCursorPosX();
            DrawBrand(menusEnd, DrawSceneName(project));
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
            if (!IconUi.BeginMenu(_icons, IconId.Debugger, "Luau debugger"))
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
                ImGui.AlignTextToFramePadding();
                Ui.Text("Port");
                Gui.SameLine();
                ImGui.SetNextItemWidth(Gui.Scaled(70f));
                if (Gui.InputText("##debug_port", ref _portText, ImGuiInputTextFlags.CharsDecimal) && int.TryParse(_portText, out int port) && port is >= 1 and <= 65535)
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
        /// <returns>True while the pointer is over it.</returns>
        private static bool DrawBlocker()
        {
            ImGuiViewport* main = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(main->WorkPos, ImGuiCond.Always, default);
            ImGui.SetNextWindowSize(main->WorkSize, ImGuiCond.Always);
            if (Ui.Begin("##debugger_hold", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoBackground))
            {
                ImDrawList* draw = ImGui.GetWindowDrawList();
                ImGui.ImDrawListAddRectFilled(draw, main->WorkPos, new ImVec2 { X = main->WorkPos.X + main->WorkSize.X, Y = main->WorkPos.Y + main->WorkSize.Y }, 0x30000000, 0f, ImDrawFlags.None);
            }

            bool hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.None);
            Ui.End();
            return hovered;
        }

        /// <summary>
        /// The Navigation menu: bake the meshes of every volume of the scene (or stop baking), and which meshes the viewport draws (the same setting as the viewport's Navigation list: one control, kept in the preferences).
        /// While the game plays the meshes are drawn with its agents and obstacles, and nothing is baked.
        /// </summary>
        private void DrawNavigationMenu(EditorProject project)
        {
            NavigationBaker baker = project.NavigationBaker;
            string? why = baker.WhyNotAll();
            if (IconUi.MenuItem(_icons, IconId.Navigation, baker.IsBusy ? "Bake all volumes (baking...)" : "Bake all volumes", null, why is null && !baker.IsBusy))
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
            if (IconUi.MenuItem(_icons, IconId.Refresh, "Restart every effect", null, editing))
            {
                preview.Restart(project.World.UserEntities().Where(e => project.World.Has<Weft.Rendering.ParticleEmitter>(e)).ToList());
            }

            if (IconUi.MenuItem(_icons, preview.Paused ? IconId.Play : IconId.Pause, preview.Paused ? "Resume the preview" : "Pause the preview", null, editing, preview.Paused))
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

        private int _networkClients = 1;
        private float _networkLag;
        private float _networkLoss;

        // The button beside Play: a play that hosts a replication session, with clients of its own.
        private void DrawPlayMenu()
        {
            if (EditorUi.MenuButton("play_menu", "Play as a network server, with clients"))
            {
                Gui.OpenMenu("##play_network");
            }

            if (!Gui.BeginPopup("##play_network"))
            {
                return;
            }

            Ui.Text("Play as a server");
            Ui.Separator();
            float column = Gui.Scaled(110f);
            float field = Gui.Scaled(110f);
            ImGui.AlignTextToFramePadding();
            Ui.Text("Clients");
            ImGui.SameLine(column, 0f);
            ImGui.SetNextItemWidth(field);
            float clients = _networkClients;
            if (Gui.DragFloat("##clients", ref clients, 0.05f, 0f, NetworkPlayOptions.MaxClients, "%.0f"))
            {
                _networkClients = Math.Clamp((int)MathF.Round(clients), 0, NetworkPlayOptions.MaxClients);
            }

            ImGui.AlignTextToFramePadding();
            Ui.Text("Lag, one way");
            ImGui.SameLine(column, 0f);
            ImGui.SetNextItemWidth(field);
            _ = Gui.DragFloat("##lag", ref _networkLag, 1f, 0f, 500f, "%.0f ms");
            ImGui.AlignTextToFramePadding();
            Ui.Text("Lost packets");
            ImGui.SameLine(column, 0f);
            ImGui.SetNextItemWidth(field);
            _ = Gui.DragFloat("##loss", ref _networkLoss, 0.5f, 0f, 50f, "%.0f %%");
            Ui.Separator();
            if (IconUi.Button(_icons, IconId.Play, "Play as a server", new Vector2(Gui.Available.X, 0f)))
            {
                Gui.ClosePopup();
                var options = new NetworkPlayOptions(_networkClients, (int)_networkLag, _networkLoss / 100f);
                RequestStart(p =>
                {
                    if (!p.PlayAsServer(options) || p.PlayError is not null)
                    {
                        Say("The game did not start as a server:\n" + p.PlayError);
                    }
                });
            }

            Gui.EndPopup();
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
                if (project is not null && Gui.Modal(title))
                {
                    _openHeightmap = null;
                    Ui.Text("The system's file dialog is not available now (the log says why). Type the path of the PNG file.");
                    bool entered = PathField("File", ref _heightmapPath);
                    if (Gui.Button(verb) || entered)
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

            // It waits for a message that is being read and for any other dialog, and comes back if one of them took its place.
            if (project is not null && _autosave is { Offers.Count: > 0 } && Message is null && !Gui.AnyPopupOpen())
            {
                Gui.OpenPopup(RecoveryTitle);
            }

            if (_leave.TakeOpen())
            {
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

            if (Message is not null)
            {
                Gui.OpenPopup("Message");
            }

            DropQuestion.Draw(_drops); // after what opens the other popups: it waits for them

            // The path entries below are what the editor falls back on when the system has no file dialog (see UseBuiltIn).
            if (project is not null && Gui.Modal("Save scene as"))
            {
                bool entered = PathField("Path", ref _savePath);
                if (Gui.Button("Save") || entered)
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

            if (project is not null && Gui.Modal("Open scene"))
            {
                List<string> scenes = project.SceneFiles();
                if (scenes.Count == 0)
                {
                    Ui.Text("There are no .wscn files in the game folder.");
                }
                else if (DrawSceneList(scenes, project.ScenePath) is { } chosen)
                {
                    RequestScene(chosen);
                    Gui.ClosePopup();
                }

                if (Gui.Button("Cancel"))
                {
                    Gui.ClosePopup();
                }

                Gui.EndPopup();
            }

            if (Gui.Modal("Open project"))
            {
                Ui.Text("The system's file dialog is not available now (the log says why). Type the path of the game folder.");
                bool entered = PathField("Folder", ref _projectPath);
                if (Gui.Button("Open") || entered)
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

            if (project is not null && _autosave is { Offers.Count: > 0 } autosave && Gui.Modal(RecoveryTitle, autosave.NotNow))
            {
                DrawRecovery(project, autosave);
            }

            if (Gui.Modal("Unsaved changes", _leave.Cancel))
            {
                DrawLeaveQuestion();
            }

            if (Gui.Modal("Profiling with Tracy"))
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

            if (Gui.Modal("Export running"))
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

            if (project is not null && Gui.Modal("Prefab changed on disk"))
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

            if (project is not null && Gui.Modal("Create prefab"))
            {
                Ui.Text("Save the entity and its children as a prefab asset:");
                bool entered = PathField("Path", ref _createPrefabPath);
                bool blank = string.IsNullOrWhiteSpace(_createPrefabPath);
                Gui.Disabled(blank, () =>
                {
                    if (Gui.Button("Create") || (entered && !blank))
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

            if (Gui.Modal("Message", () => Message = null))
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

        // The field of a dialog that asks for a path: it has the keyboard when the dialog opens, and Enter is the dialog's button.
        // The scenes of the game, in a list of its own height that scrolls when there are more. Returns the one that was clicked.
        private string? DrawSceneList(List<string> scenes, string? open)
        {
            string? chosen = null;
            float rows = Math.Clamp(scenes.Count, 6, 16) * ImGui.GetTextLineHeightWithSpacing();
            if (Gui.BeginChild("##scenes", new Vector2(Gui.Scaled(420f), rows + (ImGui.GetStyle()->WindowPadding.Y * 2f))))
            {
                foreach (string scene in scenes)
                {
                    if (IconUi.Selectable(_icons, IconId.Scene, "", scene, scene == open, ImGuiSelectableFlags.None))
                    {
                        chosen = scene;
                    }
                }
            }

            Gui.EndChild();
            return chosen;
        }

        private static bool PathField(string label, ref string path)
        {
            ImGui.Dummy(new ImVec2 { X = Gui.Scaled(420f), Y = 0f }); // the dialog is as wide as what is in it
            string field = Gui.Field(label);
            if (ImGui.IsWindowAppearing())
            {
                ImGui.SetKeyboardFocusHere(0);
            }

            return Gui.InputText(field, ref path, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        }

        private const string RecoveryTitle = "The editor closed before this was saved";

        /// <summary>The copies of unsaved work that were found when the project opened (see <see cref="Autosave"/>).</summary>
        private void DrawRecovery(EditorProject project, Autosave autosave)
        {
            foreach (RecoveryOffer offer in autosave.Offers)
            {
                string newer = offer.FileIsNewer ? "   (the file on disk is newer)" : "";
                Ui.Text($"  {offer.Name}, {offer.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}{newer}");
            }

            if (Gui.Button("Recover"))
            {
                Gui.ClosePopup();
                IReadOnlyList<string> problems = autosave.Recover(path => OpenRecoveredGraph(project, path));
                if (problems.Count > 0)
                {
                    Say("Not everything was recovered. What was not is kept, and offered again the next time:\n" + string.Join('\n', problems));
                }
            }

            Gui.Tooltip("Opens what was kept, not saved: the game's files change only when you save.");
            Gui.SameLine();
            if (Gui.Button("Discard"))
            {
                Gui.ClosePopup();
                autosave.Discard();
            }

            Gui.Tooltip("The copies are deleted.");
            Gui.SameLine();
            if (Gui.Button("Not now"))
            {
                Gui.ClosePopup();
                autosave.NotNow();
            }

            Gui.EndPopup();
        }

        // The graph editor of the file's kind, open on it; null when it holds another graph's unsaved changes (or this one's).
        private GraphEditorModel? OpenRecoveredGraph(EditorProject project, string path)
        {
            GraphPanelBase panel = AssetFormats.AnimationGraph.Matches(path) ? _animationGraph : _materialGraph;
            if (panel.Model is { Dirty: true })
            {
                return null;
            }

            panel.OpenGraph(project, path);
            return panel.Model;
        }

        /// <summary>What is not saved, before what the user asked for closes it (see <see cref="LeaveGate"/>).</summary>
        private void DrawLeaveQuestion()
        {
            Ui.Text($"{_leave.What}: these have changes that are not saved.");
            foreach (UnsavedDocument document in _leave.Unsaved)
            {
                Ui.Text("  " + document.Name);
            }

            if (_leave.CanSave)
            {
                if (Gui.Button("Save"))
                {
                    _leave.Save();
                }

                Gui.SameLine();
            }

            if (Gui.Button("Do not save"))
            {
                _leave.Discard();
            }

            Gui.Tooltip("The changes are lost.");
            Gui.SameLine();
            if (Gui.Button("Cancel"))
            {
                _leave.Cancel();
            }

            if (!_leave.IsAsking)
            {
                Gui.ClosePopup();
            }

            Gui.EndPopup();
        }
    }
}
