using Weft.Core.Graphics;
using Weft.Host;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content;
using Weft.Content.Packages;
using Weft.Core;
using Weft.Core.Diagnostics;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Graphics;
using Weft.Platform;
using Weft.Rendering;
using Weft.UI;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;
using Sdl = Weft.Native.Sdl;

namespace Weft.Runtime;

/// <summary>
/// The frame loops of <c>--run</c>. Each frame steps the world, then runs an ImGui frame in which the scripts' <c>devtools.on_gui</c> functions draw,
/// then (unless there is no GPU) draws the result: over the world seen through its main camera when it has one (<see cref="WorldView"/>), over a cleared background otherwise. The three loops differ only in where it goes: a window, an image file,
/// or nowhere.
/// </summary>
internal static class RuntimeLoop
{
    private static readonly Vector4 Background = new(0.07f, 0.08f, 0.1f, 1f);

    /// <summary>
    /// The dev overlay's switches for the session: the physics and navigation drawings, and "Freeze the world", which <paramref name="frozen"/> holds. A frozen world runs no frames (no scripts, physics, animation or
    /// effects), so nothing moves and the path tracer's sum, which starts again whenever something does, can grow.
    /// </summary>
    internal static OverlayToggle[] Toggles(ScriptSession session, StrongBox<bool> frozen) =>
    [
        new OverlayToggle("Physics shapes", () => session.Physics.DebugDraw, value => session.Physics.DebugDraw = value),
        new OverlayToggle("Navigation", () => session.Navigation.DebugDraw, value => session.Navigation.DebugDraw = value),
        new OverlayToggle("Freeze the world", () => frozen.Value, value => frozen.Value = value),
    ];

    /// <summary>The overlay's Network section: the replication session while one runs.</summary>
    private static OverlayNetwork? NetworkOverlay(ScriptSession session) =>
        session.Replication.Stats() is not { } stats ? null : new OverlayNetwork(
            stats.IsServer,
            stats.Tick,
            stats.TickRate,
            stats.InterpolationDelaySeconds,
            [.. stats.Peers.Select(peer => new OverlayNetworkPeer(peer.Number, peer.PingMilliseconds, peer.Quality, peer.BytesInPerSecond, peer.BytesOutPerSecond, peer.SnapshotBytes, peer.Entities, peer.Waiting, peer.InterpolationBufferSeconds))]);

    /// <summary>The game's part of a frame: what changed on disk is reloaded, then the session runs <paramref name="delta"/> seconds, unless the world is <paramref name="frozen"/>.</summary>
    internal static void Update(ScriptSession session, float delta, bool frozen)
    {
        using (Profiler.Zone(s_updateZone))
        {
            session.Reload();
            if (!frozen)
            {
                session.Progress(delta);
            }
        }
    }

    private static readonly ProfilerSite s_eventsZone = Profiler.Site("Events and input");
    private static readonly ProfilerSite s_updateZone = Profiler.Site("Update");
    private static readonly ProfilerSite s_guiZone = Profiler.Site("ImGui frame");
    private static readonly ProfilerSite s_renderZone = Profiler.Site("Render frame");
    private static readonly ProfilerPlot s_frameTimePlot = Profiler.PlotName("CPU frame time (ms)");
    private static readonly ProfilerPlot s_entitiesPlot = Profiler.PlotName("Entities");

    /// <summary>The end of a frame that was shown: its mark for the profiler, and the plots that have one value a frame.</summary>
    private static void FrameDone(ScriptSession session, double cpuMilliseconds)
    {
        if (!Profiler.Enabled)
        {
            return;
        }

        Profiler.FrameMark();
        if (!Profiler.Connected)
        {
            return;
        }

        if (cpuMilliseconds > 0)
        {
            Profiler.Plot(s_frameTimePlot, cpuMilliseconds);
        }

        Profiler.Plot(s_entitiesPlot, session.World.Count<Weft.Ecs.WorldTransform>());
    }

    /// <summary>Where compiled shaders are kept; null (no cache) when the system has no folder for the user's files.</summary>
    private static string? ShaderCache => UserFolders.TryGetLocalApplicationData(out string data) ? Path.Combine(data, "Weft", "ShaderCache") : null;

    /// <summary>No window and no GPU: the frames run, nothing is shown. What runs everywhere, CI machines without Vulkan included.</summary>
    public static int Headless(RuntimeOptions options, ImGuiHost host, ScriptSession session, out int frames)
    {
        frames = options.Frames ?? 1;
        for (int frame = 0; frame < frames && !GameLibrary.QuitRequested; frame++)
        {
            Update(session, 1f / 60, frozen: false);

            using (Profiler.Zone(s_guiZone))
            {
                host.BeginFrame(options.Width, options.Height, 1f, 1f / 60);
                ScriptGui.RunGui();
                host.EndFrame();
            }

            session.EndFrame();
            FrameDone(session, 0);
        }

        return 0;
    }

    /// <summary>
    /// A dedicated server: the game's frames run in real time (about 60 a second, the time of a long frame capped at a quarter of a second), with no window, no GPU and no GUI, until the game quits, Ctrl+C or SIGTERM
    /// asks for it, or <c>--frames</c> have run.
    /// </summary>
    public static int Server(RuntimeOptions options, ScriptSession session, out int frames)
    {
        frames = 0;
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            GameLibrary.Quit();
        }

        using PosixSignalRegistration interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using PosixSignalRegistration terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        const double FrameSeconds = 1.0 / 60;
        var clock = Stopwatch.StartNew();
        double last = 0;
        while (!GameLibrary.QuitRequested && (options.Frames is not { } limit || frames < limit))
        {
            double start = clock.Elapsed.TotalSeconds;
            float delta = (float)Math.Min(start - last, 0.25);
            last = start;
            Update(session, delta, frozen: false);
            session.EndFrame();
            FrameDone(session, 0);
            frames++;
            double left = FrameSeconds - (clock.Elapsed.TotalSeconds - start);
            if (left > 0.0005)
            {
                System.Threading.Thread.Sleep((int)(left * 1000));
            }
        }

        return 0;
    }

    /// <summary>Renders into an image without a window: a fixed time step and size, so that frame n always looks the same. Writes the last frame as a PNG.</summary>
    public static int Offscreen(RuntimeOptions options, ImGuiHost host, ScriptSession session, out int frames)
    {
        using var device = GraphicsDevice.Create(new GraphicsDeviceOptions { ApplicationName = "Weft runtime", PreferredDeviceName = options.Gpu });
        CrashHandler.SetContext("GPU", device.Name);
        using var loop = device.CreateFrameLoop();
        using var pool = new TransientPool(device);
        ShaderLibrary shaders = session.CreateShaderLibrary(ShaderCache);
        using var renderer = new ImGuiRenderer(device, shaders);
        using var overlays = new FrameOverlay(device, shaders, session, renderer);
        using GpuImage target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, (uint)options.Width, (uint)options.Height, ImageUsage.ColorAttachment), "Runtime target");
        int? pathSamples = options.PathTraceSamples;
        if (pathSamples is not null && !device.SupportsRayQuery)
        {
            frames = 0;
            Console.Error.WriteLine($"--path-trace needs a GPU that can trace rays (ray queries), and {device.Name} cannot.");
            return 1;
        }

        // A picture to keep has every texture in full and every model; with the overlay on, the streaming is what is looked at (a path traced picture is always the full one: its sum would otherwise show the textures coming in).
        bool streaming = options.Overlay && pathSamples is null;
        using var view = new WorldView(device, shaders, session, overlays) { TextureStreaming = streaming, WaitForModels = !streaming };
        if (pathSamples is { } samplesTarget)
        {
            view.Settings.PathTracing = true;
            view.Settings.PathTracerSamples = samplesTarget;
        }

        session.Ui.SetSize(options.Width, options.Height);
        var overlay = new DevOverlay();
        var frozen = new StrongBox<bool>();
        OverlayToggle[] toggles = Toggles(session, frozen);

        // The path tracer takes a sample a frame, over a world that stands still: the first frames run the game (it builds its scene), then its time stops once the models are in, and the frames go on until the sum is full.
        const int WarmUpFrames = 8;
        int warmUp = pathSamples is null ? 0 : Math.Max(1, Math.Min(WarmUpFrames, (options.Frames ?? WarmUpFrames) - 1));
        int limit = options.Frames ?? (pathSamples is { } wanted ? wanted + WarmUpFrames + 24 : 1);
        frames = 0;
        Log.Info("Runtime", pathSamples is { } samplesWanted
            ? $"path tracing {samplesWanted} sample(s) per pixel in at most {limit} frame(s) at {options.Width}x{options.Height} on {device.Name}"
            : $"{limit} frame(s) at {options.Width}x{options.Height} on {device.Name}");
        // A run in a network session goes by the clock, as the other programs do.
        var pace = options.Connect is not null || options.HostPort is not null ? Stopwatch.StartNew() : null;
        for (int i = 0; i < limit && !GameLibrary.QuitRequested; i++)
        {
            frames = i + 1;
            if (pace is not null && (i / 60.0) - pace.Elapsed.TotalSeconds is > 0.001 and var early)
            {
                System.Threading.Thread.Sleep((int)(early * 1000));
            }

            if (i < warmUp || pathSamples is null)
            {
                Update(session, 1f / 60, frozen.Value);
            }
            else if (i == warmUp)
            {
                // Frozen from here: what is loading is waited for once, and the next frames are of the same scene.
                _ = session.Models.WaitForLoads(TimeSpan.FromMinutes(5));
                _ = session.Materials.WaitForLoads(TimeSpan.FromMinutes(5));
            }

            ProfilerZone guiZone = Profiler.Zone(s_guiZone);
            host.BeginFrame(options.Width, options.Height, 1f, 1f / 60);
            ScriptGui.RunGui();
            if (options.Overlay)
            {
                overlay.Draw(new DevOverlayData
                {
                    GpuName = device.Name,
                    CpuFrameMilliseconds = 16,
                    GpuTimings = loop.Timings,
                    RayTracingAvailable = device.SupportsRayQuery,
                    Plan = view.Renderer?.LastPlan,
                    Stats = view.Renderer?.LastStats,
                    Settings = view.Settings,
                    ShaderErrors = shaders.Errors,
                    Toggles = toggles,
                    Network = NetworkOverlay(session),
                });
            }

            host.EndFrame();
            guiZone.Dispose();

            if (options.Overlay && pathSamples is null && i == limit - 1)
            {
                // The last frame is the picture: the models the earlier frames asked for are on their way, and this frame finds them.
                _ = session.Models.WaitForLoads(TimeSpan.FromMinutes(5));
                _ = session.Materials.WaitForLoads(TimeSpan.FromMinutes(5));
            }

            using (Profiler.Zone(s_renderZone))
            {
                Frame frame = loop.BeginFrame()!;
                if (!view.TryDraw(frame, RenderTarget.Offscreen(target)))
                {
                    Draw(device, pool, overlays, frame, graph => graph.ImportImage("Output", target, ImageState.Undefined, ImageState.TransferSource, output: true));
                }

                loop.EndFrame(frame);
            }

            if (options.RecordFolder is { } folder && i % options.RecordEvery == 0)
            {
                loop.WaitIdle();
                byte[] recorded = device.ReadImage(target, ImageState.TransferSource);
                OutputFile.Write(Path.Combine(folder, $"frame-{i / options.RecordEvery:D6}.png"), Png.Encode(options.Width, options.Height, recorded));
            }

            session.EndFrame();
            FrameDone(session, 0);
            if (pathSamples is { } full && i >= warmUp && view.Renderer?.LastStats?.PathTracerSamples >= full)
            {
                break;
            }
        }

        loop.WaitIdle();
        if (frames == 0)
        {
            Console.Error.WriteLine("The game quit before its first frame: there is no image to write.");
            return 2;
        }

        if (pathSamples is { } asked)
        {
            int got = view.Renderer?.LastStats?.PathTracerSamples ?? 0;
            Console.WriteLine($"Path traced {got} of {asked} sample(s) per pixel in {frames} frame(s)");
            if (got < asked)
            {
                Log.Warn("Runtime", $"The path tracer has {got} of {asked} samples: the frames ran out (--frames), or the game draws no world (it needs a main camera).");
            }
        }

        if (options.Screenshot is not null)
        {
            byte[] pixels = device.ReadImage(target, ImageState.TransferSource);
            OutputFile.Write(options.Screenshot, Png.Encode(options.Width, options.Height, pixels));
            Console.WriteLine($"Wrote {options.Screenshot}");
        }

        if (options.RecordFolder is not null)
        {
            Console.WriteLine($"Recorded {(frames + options.RecordEvery - 1) / options.RecordEvery} image(s) in {options.RecordFolder}");
        }

        return ValidationResult(device);
    }

    /// <summary>A window with a swapchain: the scripts' panels over the background, with the dev overlay when <see cref="RuntimeOptions.WindowHasOverlay"/> (F1 toggles it). Esc or closing the window ends it.</summary>
    /// <param name="manifest">The game's <c>game.wgam</c>, if it has one: the application metadata and the window icon (its <c>Icon</c>, on Linux; the Weft mark without one, unless <paramref name="shipped"/>) come from it.</param>
    /// <param name="root">The folder of the game, where the manifest's icon file is.</param>
    /// <param name="shipped">True for an exported game (see <see cref="WindowIconChoice.Choose"/>): without an <c>Icon</c> it keeps the operating system's default, where a development run shows the Weft mark.</param>
    public static int Windowed(RuntimeOptions options, ImGuiHost host, ScriptSession session, string title, out int frames, GameManifest? manifest = null, string? root = null, bool shipped = false)
    {
        if (manifest is not null)
        {
            PlatformHost.SetAppMetadata(manifest.Name, manifest.Version.ToString(), manifest.Identifier);
        }

        PlatformHost.Initialize();
        try
        {
            // The window is the player's: the size and fullscreen from the settings (whose defaults are the game's game.wgam), unless --size is given. VSync is read once, here.
            SettingsStore settings = session.Settings;
            int width = options.SizeGiven ? options.Width : settings.GetInt(EngineSettings.WindowWidth);
            int height = options.SizeGiven ? options.Height : settings.GetInt(EngineSettings.WindowHeight);
            WindowOptions windowOptions = WindowOptions.HighPixelDensity | GraphicsDevice.RequiredWindowOptions();
            windowOptions |= options.Resizable ? WindowOptions.Resizable : WindowOptions.None;
            windowOptions |= settings.GetBool(EngineSettings.WindowFullscreen) ? WindowOptions.Fullscreen : WindowOptions.None;
            using var window = new Window(title, width, height, windowOptions);
            using WindowSettings windowSettings = EngineSettings.ConnectWindow(settings, window, trackSize: !options.SizeGiven && options.Resizable);
            switch (WindowIconChoice.Choose(manifest, shipped))
            {
                case WindowIconSource.GameFile when manifest?.Icon is { } icon && root is not null:
                    SetWindowIcon(window, Path.Combine(root, icon));
                    break;
                case WindowIconSource.EngineMark:
                    _ = EngineIcon.Apply(window);
                    break;
            }

            using var device = GraphicsDevice.Create(new GraphicsDeviceOptions { ApplicationName = "Weft runtime", Window = window, PreferredDeviceName = options.Gpu });
            CrashHandler.SetContext("GPU", device.Name);
            using var swapchain = device.CreateSwapchain(vsync: settings.GetBool(EngineSettings.GraphicsVSync));
            using var loop = device.CreateFrameLoop(swapchain);
            using var pool = new TransientPool(device);
            ShaderLibrary shaders = session.CreateShaderLibrary(ShaderCache);
            using var renderer = new ImGuiRenderer(device, shaders);
            using var overlays = new FrameOverlay(device, shaders, session, renderer);
            using var view = new WorldView(device, shaders, session, overlays);
            host.Attach(window);
            using var keys = new Keys(window.Id);
            using var uiInput = new UiInput(session.Ui, window.Id) { Suspended = () => session.Input.IsListening };
            using var devices = new Weft.Input.InputDevices(session.Input)
            {
                KeyboardCaptured = () => host.WantsKeyboard || session.Ui.WantsKeyboard || session.Ui.WantsNavigation,
                MouseCaptured = () => host.WantsMouse || session.Ui.WantsMouse,
                MouseButtonsCaptured = () => session.Ui.WantsPanelPointer,
                GamepadCaptured = () => session.Ui.WantsNavigation,
            };
            DevOverlay? overlay = options.WindowHasOverlay ? new DevOverlay() : null;
            var frozen = new StrongBox<bool>();
            OverlayToggle[] toggles = Toggles(session, frozen);

            var clock = Stopwatch.StartNew();
            double previous = 0;
            double cpuMilliseconds = 0;
            frames = 0;
            while (!PlatformHost.QuitRequested && !GameLibrary.QuitRequested && !window.CloseRequested && (options.Frames is null || frames < options.Frames))
            {
                double now = clock.Elapsed.TotalSeconds;
                float delta = Math.Min((float)(now - previous), 0.25f);
                previous = now;
                long cpuStart = Stopwatch.GetTimestamp();

                ProfilerZone eventsZone = Profiler.Zone(s_eventsZone);
                PlatformHost.PumpEvents();
                windowSettings.Update(); // a size the player gave the window is kept for the next start
                PixelSize pixels = window.PixelSize;
                if (!pixels.IsEmpty)
                {
                    session.Ui.SetSize(pixels.Width, pixels.Height, window.PixelDensity);
                }

                uiInput.Update(window, applyCursor: !host.WantsMouse);
                eventsZone.Dispose();
                if (keys.Pressed(Sdl.Scancode.Escape) && GameLibrary.EscapeQuits && !host.WantsKeyboard && !session.Ui.WantsKeyboard && !session.Ui.WantsNavigation)
                {
                    break;
                }

                if (overlay is not null && keys.Pressed(Sdl.Scancode.F1))
                {
                    overlay.Visible = !overlay.Visible;
                }

                Update(session, delta, frozen.Value);

                ProfilerZone guiZone = Profiler.Zone(s_guiZone);
                host.KeyboardNavigation = !session.Ui.WantsNavigation; // the keys of the game's menu do not also move through the overlay
                host.BeginFrame(Math.Max(delta, 1e-4f));
                ScriptGui.RunGui();
                overlay?.Draw(new DevOverlayData
                {
                    GpuName = device.Name,
                    CpuFrameMilliseconds = cpuMilliseconds,
                    GpuTimings = loop.Timings,
                    RayTracingAvailable = device.SupportsRayQuery,
                    Plan = view.Renderer?.LastPlan,
                    Stats = view.Renderer?.LastStats,
                    Settings = view.Settings,
                    ShaderErrors = shaders.Errors,
                    Toggles = toggles,
                    Network = NetworkOverlay(session),
                });
                host.EndFrame();
                guiZone.Dispose();

                using (Profiler.Zone(s_renderZone))
                {
                    Frame? frame = loop.BeginFrame();
                    if (frame is not null)
                    {
                        if (!view.TryDraw(frame, RenderTarget.Window(frame.Backbuffer!.Value)))
                        {
                            Draw(device, pool, overlays, frame, graph => graph.ImportBackbuffer(frame.Backbuffer!.Value));
                        }

                        loop.EndFrame(frame);
                        frames++;
                    }
                    else
                    {
                        Thread.Sleep(10); // nothing to draw to (a minimized window), so nothing that waits for the screen: the game goes on, at up to 100 steps a second
                    }
                }

                session.EndFrame();
                cpuMilliseconds = (Stopwatch.GetTimestamp() - cpuStart) * 1000.0 / Stopwatch.Frequency;
                FrameDone(session, cpuMilliseconds);
            }

            loop.WaitIdle();
            return ValidationResult(device);
        }
        finally
        {
            PlatformHost.Shutdown();
        }
    }

    /// <summary>
    /// The window's icon from an image file on disk, on Linux only: Windows and macOS take theirs from the executable's resources and the bundle. A missing or broken file is only logged
    /// (a shipped game keeps its icon beside the executable; a dev run reads it from the game folder).
    /// </summary>
    private static void SetWindowIcon(Window window, string file)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            TextureData icon = ImageDecoder.Decode(file, File.ReadAllBytes(file), srgb: false, SamplerData.Default, generateMips: false);
            window.SetIcon(icon.Width, icon.Height, icon.Mips[0]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ContentException)
        {
            Log.Debug("Runtime", $"No window icon: {e.Message}");
        }
    }

    /// <summary>The background cleared, then the ImGui frame drawn over it, into the image <paramref name="output"/> imports.</summary>
    private static void Draw(GraphicsDevice device, TransientPool pool, FrameOverlay renderer, Frame frame, Func<RenderGraph, ImageHandle> output)
    {
        var graph = new RenderGraph(device, pool);
        ImageHandle image = output(graph);
        graph.AddPass("Clear", PassType.Graphics, pass => pass.WriteColor(image, Background));
        renderer.AddPasses(graph, image, frame);
        graph.Execute(frame);
    }

    /// <summary>Exit code 3 when the validation layer reported errors (they are printed), 0 otherwise.</summary>
    private static int ValidationResult(GraphicsDevice device)
    {
        if (device.ValidationErrorCount == 0)
        {
            return 0;
        }

        string[] errors = device.TakeValidationErrors();
        Console.Error.WriteLine($"{errors.Length} validation error(s); the first:\n{errors[0]}");
        return 3;
    }

    /// <summary>The keys pressed in one window since they were last asked about.</summary>
    private sealed unsafe class Keys : IDisposable
    {
        private readonly uint _windowId;
        private readonly System.Collections.Generic.HashSet<Sdl.Scancode> _pressed = [];

        public Keys(uint windowId)
        {
            _windowId = windowId;
            PlatformHost.RawEvent += OnEvent;
        }

        /// <summary>True once per key press.</summary>
        public bool Pressed(Sdl.Scancode key) => _pressed.Remove(key);

        private void OnEvent(in Sdl.Event e)
        {
            if ((Sdl.EventType)e.Type == Sdl.EventType.KeyDown && e.Key.WindowID == _windowId && !e.Key.Repeat)
            {
                _pressed.Add(e.Key.Scancode);
            }
        }

        public void Dispose() => PlatformHost.RawEvent -= OnEvent;
    }
}
