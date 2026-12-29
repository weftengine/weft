using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Graphics;
using Weft.Native.CImGui;
using Weft.Native.ImPlot;
using Weft.Rendering;
using Weft.Rendering.Graph;

namespace Weft.DevTools;

/// <summary>A checkbox the host adds to the overlay's Debug section: it reads and writes a switch of the host's (physics debug drawing, say).</summary>
public sealed record OverlayToggle(string Label, Func<bool> Get, Action<bool> Set);

/// <summary>One connection of a replication session, as the overlay's Network section shows it.</summary>
/// <param name="Number">The connection's number: a client's on the server, 0 for the server on a client.</param>
/// <param name="PingMilliseconds">The round trip time, or -1 when not known yet.</param>
/// <param name="Quality">0 to 1: the share of packets that arrive; negative when not known.</param>
/// <param name="BytesInPerSecond">Bytes a second received.</param>
/// <param name="BytesOutPerSecond">Bytes a second sent.</param>
/// <param name="SnapshotBytes">The bytes of the last snapshot.</param>
/// <param name="Entities">The entities the client has.</param>
/// <param name="Waiting">The entities whose news did not fit in the last snapshot (a server).</param>
/// <param name="BufferSeconds">How far the client's placements reach beyond the moment it shows (a client).</param>
public sealed record OverlayNetworkPeer(int Number, int PingMilliseconds, float Quality, float BytesInPerSecond, float BytesOutPerSecond, int SnapshotBytes, int Entities, int Waiting, float BufferSeconds);

/// <summary>A replication session, as the overlay's Network section shows it.</summary>
/// <param name="IsServer">True for the server.</param>
/// <param name="Tick">The newest snapshot tick.</param>
/// <param name="TickRate">The server's ticks a second.</param>
/// <param name="InterpolationDelaySeconds">How far behind the server a client shows the world.</param>
/// <param name="Peers">The connections.</param>
public sealed record OverlayNetwork(bool IsServer, long Tick, int TickRate, float InterpolationDelaySeconds, IReadOnlyList<OverlayNetworkPeer> Peers);

/// <summary>What the overlay shows. Fill it each frame from whatever the game has; leave out what it does not have.</summary>
public sealed class DevOverlayData
{
    public string GpuName { get; set; } = "";

    /// <summary>The CPU time of the last frame in milliseconds.</summary>
    public double CpuFrameMilliseconds { get; set; }

    /// <summary>The GPU sections of the last finished frame (<see cref="FrameLoop.Timings"/>).</summary>
    public IReadOnlyList<GpuTiming> GpuTimings { get; set; } = [];

    /// <summary>The render graph of the last frame (<see cref="SceneRenderer.LastPlan"/>).</summary>
    public GraphPlan? Plan { get; set; }

    public RenderStats? Stats { get; set; }

    /// <summary>The renderer's settings: the overlay edits exposure and the debug view in place.</summary>
    public RenderSettings? Settings { get; set; }

    /// <summary>The camera: the overlay edits its field of view, near plane and cluster range.</summary>
    public Camera? Camera { get; set; }

    /// <summary>Whether the GPU can trace rays (<see cref="Weft.Graphics.GraphicsDevice.SupportsRayQuery"/>): the overlay offers the ray-traced shadows, reflections and ambient occlusion switches only then.</summary>
    public bool RayTracingAvailable { get; set; }

    public RenderScene? Scene { get; set; }

    /// <summary>Switches the host offers in a Debug section: whatever it can turn on to see what is going on.</summary>
    public IReadOnlyList<OverlayToggle> Toggles { get; set; } = [];

    /// <summary>The replication session when one is running, or null: the overlay then has a Network section.</summary>
    public OverlayNetwork? Network { get; set; }

    /// <summary>Shaders that were edited and did not compile (<see cref="Weft.Rendering.Shaders.ShaderLibrary.Errors"/>): the pipelines made from them are as they were before the edit. The overlay shows them in red.</summary>
    public IReadOnlyList<string> ShaderErrors { get; set; } = [];
}

/// <summary>
/// The engine's debug window: frame time graph, GPU pass timings, the render graph, and lighting statistics and controls. Call
/// <see cref="Draw"/> every frame between <see cref="ImGuiHost.BeginFrame(float)"/> and <see cref="ImGuiHost.EndFrame"/>.
/// </summary>
public sealed class DevOverlay
{
    // The combo of the views: the views of a group are next to each other, the group before the name.
    private static readonly DebugViewInfo[] s_views = [.. DebugViews.All];
    private static readonly string[] s_viewNames = [.. DebugViews.All.Select(info => info.Group.Length == 0 ? info.Name : $"{info.Group}: {info.Name}")];

    private const int HistoryLength = 240;

    private readonly float[] _frameTimes = new float[HistoryLength];
    private int _frameTimeCursor;
    private int _samples;
    private readonly Dictionary<string, float[]> _gpuHistory = [];
    private readonly HashSet<string> _lastFramePasses = [];
    private int _gpuCursor;
    private int _gpuSamples;
    private bool _open = true;

    /// <summary>The colour of the frame time plot. A host with a light interface sets one that shows on it (the editor takes it from its theme); the default is a light blue for a dark one.</summary>
    public Vector4 FrameTimeColor { get; set; } = new(0.35f, 0.75f, 1f, 1f);

    /// <summary>Shows or hides the window (the game binds a key to it).</summary>
    public bool Visible { get; set; } = true;

    /// <summary>The frame times recorded so far, oldest first.</summary>
    public IReadOnlyList<float> FrameTimeHistory =>
        [.. Enumerable.Range(0, Math.Min(_samples, HistoryLength)).Select(i => _frameTimes[(_frameTimeCursor - Math.Min(_samples, HistoryLength) + i + HistoryLength * 2) % HistoryLength])];

    /// <summary>
    /// The GPU milliseconds of each top-level pass over the last frames, oldest first (a pass that did not run in a frame has 0 there). Only the passes of the last frame are listed: one that no longer runs (the
    /// shadow cascades, when the shadows are traced) is gone from the list, and its history comes back if it runs again.
    /// </summary>
    public IReadOnlyDictionary<string, float[]> GpuHistory
    {
        get
        {
            int count = Math.Min(_gpuSamples, HistoryLength);
            var result = new Dictionary<string, float[]>();
            foreach ((string name, float[] ring) in _gpuHistory)
            {
                if (_lastFramePasses.Contains(name))
                {
                    result[name] = Ordered(ring, _gpuCursor, count);
                }
            }

            return result;
        }
    }

    private static float[] Ordered(float[] ring, int cursor, int count)
    {
        float[] ordered = new float[count];
        for (int i = 0; i < count; i++)
        {
            ordered[i] = ring[(cursor - count + i + (HistoryLength * 2)) % HistoryLength];
        }

        return ordered;
    }

    public void Draw(DevOverlayData data)
    {
        // The history keeps filling while the window is hidden, so it is complete when it opens.
        _frameTimes[_frameTimeCursor] = (float)data.CpuFrameMilliseconds;
        _frameTimeCursor = (_frameTimeCursor + 1) % HistoryLength;
        _samples++;
        RecordGpu(data.GpuTimings);

        if (!Visible)
        {
            return;
        }

        Ui.SetNextWindow(new Vector2(12, 12), new Vector2(420, 620));
        if (!Ui.Begin("Weft", ref _open))
        {
            Ui.End();
            return;
        }

        if (!_open)
        {
            Visible = false;
            _open = true;
        }

        if (data.GpuName.Length > 0)
        {
            Ui.Text(data.GpuName);
        }

        if (data.ShaderErrors.Count > 0)
        {
            Ui.TextColored(new Vector4(1f, 0.35f, 0.3f, 1f), "Shader errors (the old shaders are still in use):");
            foreach (string error in data.ShaderErrors)
            {
                Ui.TextColored(new Vector4(1f, 0.55f, 0.5f, 1f), error);
            }

            Ui.Separator();
        }

        if (Ui.CollapsingHeader("Frame"))
        {
            DrawFrame(data);
        }

        // Near the top: a session is something to watch while playing, and the sections below are long.
        if (data.Network is { } network && Ui.CollapsingHeader("Network"))
        {
            DrawNetwork(network);
        }

        if (Ui.CollapsingHeader("GPU passes") && data.GpuTimings.Count > 0)
        {
            DrawGpuHistory();
            DrawTimings(data.GpuTimings);
        }

        if (Ui.CollapsingHeader("Render graph") && data.Plan is not null)
        {
            DrawGraph(data.Plan);
        }

        if (Ui.CollapsingHeader("Lighting") && (data.Settings is not null || data.Stats is not null))
        {
            DrawLighting(data);
        }

        if (data.Toggles.Count > 0 && Ui.CollapsingHeader("Debug"))
        {
            foreach (OverlayToggle toggle in data.Toggles)
            {
                bool value = toggle.Get();
                if (Ui.Checkbox(toggle.Label, ref value))
                {
                    toggle.Set(value);
                }
            }
        }

        if (ScriptGui.Watches.Count > 0 && Ui.CollapsingHeader("Script watches"))
        {
            DrawWatches();
        }

        Ui.End();
    }

    private static void DrawNetwork(OverlayNetwork network)
    {
        Ui.Text(NetworkLine(network));
        foreach (OverlayNetworkPeer peer in network.Peers)
        {
            Ui.Text(NetworkPeerLine(network.IsServer, peer));
            Ui.Text(NetworkTrafficLine(peer));
            Ui.Text(NetworkSnapshotLine(network, peer));
        }
    }

    /// <summary>The Network section's first line: which side this is, its connections and the tick.</summary>
    internal static string NetworkLine(OverlayNetwork network) => string.Create(
        CultureInfo.InvariantCulture,
        $"{(network.IsServer ? "server" : "client")}, {network.Peers.Count} connection(s), tick {network.Tick} at {network.TickRate} Hz");

    /// <summary>A connection's first line: who, the ping and the quality.</summary>
    internal static string NetworkPeerLine(bool isServer, OverlayNetworkPeer peer) => string.Create(
        CultureInfo.InvariantCulture,
        $"{(isServer ? $"client {peer.Number}" : "server")}: ping {(peer.PingMilliseconds < 0 ? "?" : peer.PingMilliseconds.ToString(CultureInfo.InvariantCulture))} ms, quality {(peer.Quality < 0 ? "?" : (peer.Quality * 100).ToString("0", CultureInfo.InvariantCulture))}%");

    /// <summary>A connection's second line: the bytes a second in and out.</summary>
    internal static string NetworkTrafficLine(OverlayNetworkPeer peer) => string.Create(
        CultureInfo.InvariantCulture,
        $"  in {peer.BytesInPerSecond / 1024f:0.0} KB/s, out {peer.BytesOutPerSecond / 1024f:0.0} KB/s");

    /// <summary>A connection's third line: the snapshot, the entities, and what waits (server) or the interpolation buffer (client).</summary>
    internal static string NetworkSnapshotLine(OverlayNetwork network, OverlayNetworkPeer peer) => string.Create(
        CultureInfo.InvariantCulture,
        $"  snapshot {peer.SnapshotBytes} B, {peer.Entities} entities, {(network.IsServer ? $"{peer.Waiting} waiting" : $"buffer {peer.BufferSeconds * 1000:0} of {network.InterpolationDelaySeconds * 1000:0} ms")}");

    private static void DrawWatches()
    {
        if (Ui.BeginTable("watches", 2))
        {
            foreach ((string name, string value) in ScriptGui.Watches)
            {
                Ui.Row();
                Ui.Cell(name);
                Ui.Cell(value);
            }

            Ui.EndTable();
        }
    }

    /// <summary>
    /// The frame-time plot, the GPU plot and the pass table with no window around them, for a panel of an editor. Call <see cref="Draw"/> every frame as well (with <see cref="Visible"/> false it only
    /// records the history), so that there is something to show.
    /// </summary>
    public void DrawProfiler(DevOverlayData data)
    {
        DrawFrame(data);
        if (data.GpuTimings.Count > 0)
        {
            DrawGpuHistory();
            DrawTimings(data.GpuTimings);
        }
    }

    private void RecordGpu(IReadOnlyList<GpuTiming> timings)
    {
        if (timings.Count == 0 && _gpuHistory.Count == 0)
        {
            return;
        }

        foreach (GpuTiming timing in timings)
        {
            if (!timing.Name.Contains('/', StringComparison.Ordinal) && !_gpuHistory.ContainsKey(timing.Name))
            {
                _gpuHistory[timing.Name] = new float[HistoryLength];
            }
        }

        // Every pass the overlay has seen gets a value for this frame: 0 when it did not run, so the lines stay in step.
        foreach ((string name, float[] ring) in _gpuHistory)
        {
            ring[_gpuCursor] = 0f;
        }

        _lastFramePasses.Clear();
        foreach (GpuTiming timing in timings)
        {
            if (_gpuHistory.TryGetValue(timing.Name, out float[]? ring))
            {
                ring[_gpuCursor] = (float)timing.Milliseconds;
                _lastFramePasses.Add(timing.Name);
            }
        }

        _gpuCursor = (_gpuCursor + 1) % HistoryLength;
        _gpuSamples++;

        // A pass that has not run for the whole history is forgotten (its ring is all zeros).
        if (_gpuSamples % HistoryLength == 0)
        {
            foreach (string name in _gpuHistory.Where(entry => !_lastFramePasses.Contains(entry.Key) && Array.TrueForAll(entry.Value, v => v == 0f)).Select(entry => entry.Key).ToList())
            {
                _gpuHistory.Remove(name);
            }
        }
    }

    private void DrawFrame(DevOverlayData data)
    {
        int count = Math.Min(_samples, HistoryLength);
        float[] ordered = [.. FrameTimeHistory];
        float average = count > 0 ? ordered.Average() : 0f;
        float worst = count > 0 ? ordered.Max() : 0f;
        float best = count > 0 ? ordered.Min() : 0f;

        Ui.Text(string.Create(CultureInfo.InvariantCulture, $"{(average > 0 ? 1000f / average : 0f):F0} fps   {average:F2} ms   (min {best:F2}, max {worst:F2})"));

        // The last 240 frames, newest on the right: a line over a shaded area, the y axis fixed from 0 to a little over the worst frame.
        if (Plots.Begin("##frametimes", new Vector2(-1, 90), AplotFlags.CanvasOnly | AplotFlags.NoInputs))
        {
            Plots.Axes(null, null, AplotAxisFlags.NoDecorations, AplotAxisFlags.NoLabel | AplotAxisFlags.NoGridLines);
            Plots.Limits(0, HistoryLength - 1, 0, MathF.Max(worst * 1.1f, 1f));
            Plots.AxisFormat(AplotAxis.Y1, "%.1f ms");
            AplotSpec spec = Plots.Colored(FrameTimeColor);
            // The history is oldest first and shorter than the window until it fills: it is drawn ending at the right edge.
            double start = HistoryLength - ordered.Length;
            Plots.Shaded("frame time", ordered, spec, 0, 1, start);
            Plots.Line("frame time", ordered, spec, 1, start);
            Plots.End();
        }
    }

    /// <summary>The GPU time of each top-level pass over the last frames, stacked: the top edge is the whole GPU frame.</summary>
    private void DrawGpuHistory()
    {
        int count = Math.Min(_gpuSamples, HistoryLength);
        if (count < 2 || _gpuHistory.Count == 0)
        {
            return;
        }

        var history = GpuHistory;
        float[] xs = new float[count];
        for (int i = 0; i < count; i++)
        {
            xs[i] = HistoryLength - count + i;
        }

        float[] totals = new float[count];
        foreach (float[] values in history.Values)
        {
            for (int i = 0; i < count; i++)
            {
                totals[i] += values[i];
            }
        }

        float top = MathF.Max(totals.Max() * 1.1f, 0.5f);
        if (Plots.Begin("##gpupasses", new Vector2(-1, 170), AplotFlags.NoInputs | AplotFlags.NoMenus | AplotFlags.NoBoxSelect | AplotFlags.NoMouseText))
        {
            Plots.Axes(null, null, AplotAxisFlags.NoDecorations, AplotAxisFlags.NoLabel);
            Plots.Limits(0, HistoryLength - 1, 0, top);
            Plots.AxisFormat(AplotAxis.Y1, "%.2f ms");
            Plots.Legend(AplotLocation.South, AplotLegendFlags.Outside | AplotLegendFlags.Horizontal | AplotLegendFlags.NoButtons);
            float[] lower = new float[count];
            foreach ((string name, float[] values) in history)
            {
                float[] upper = new float[count];
                for (int i = 0; i < count; i++)
                {
                    upper[i] = lower[i] + values[i];
                }

                Plots.Band(name, xs, lower, upper, Plots.Spec());
                lower = upper;
            }

            Plots.End();
        }
    }

    private static void DrawTimings(IReadOnlyList<GpuTiming> timings)
    {
        double total = timings.Where(t => !t.Name.Contains('/', StringComparison.Ordinal)).Sum(t => t.Milliseconds);
        if (Ui.BeginTable("gpu", 3))
        {
            Ui.TableHeader("Pass", "ms", "");
            foreach (GpuTiming timing in timings)
            {
                Ui.Row();
                Ui.Cell(timing.Name);
                Ui.Cell(timing.Milliseconds.ToString("F3", CultureInfo.InvariantCulture));
                Ui.Cell(total > 0 ? new string('#', Math.Clamp((int)(timing.Milliseconds / total * 20), 0, 20)) : "");
            }

            Ui.EndTable();
        }
    }

    private static void DrawGraph(GraphPlan plan)
    {
        Ui.Text(string.Create(CultureInfo.InvariantCulture, $"{plan.LivePassCount} passes ({plan.CulledPassCount} culled), {plan.BarrierCount} barriers"));
        Ui.Text(string.Create(CultureInfo.InvariantCulture, $"{plan.PhysicalImageCount} images for {plan.TransientImageCount} transients, {plan.PhysicalBufferCount} buffers"));
        if (Ui.BeginTable("graph", 4))
        {
            Ui.TableHeader("Pass", "Type", "Barriers", "Writes");
            foreach (PassPlan pass in plan.Passes)
            {
                Ui.Row();
                Ui.Cell(pass.Culled ? pass.Name + " (culled)" : pass.Name);
                Ui.Cell(pass.Type.ToString());
                Ui.Cell(pass.Culled ? "-" : pass.Barriers.ToString(CultureInfo.InvariantCulture));
                Ui.Cell(string.Join(", ", pass.Writes));
            }

            Ui.EndTable();
        }
    }

    /// <summary>The overlay's line about the light probes: the volumes, their probes (and how many the frame updated), the rays and the memory.</summary>
    internal static string GiLine(GiStats stats) => string.Create(CultureInfo.InvariantCulture, $"GI: {stats.Volumes} volume(s), {stats.Probes} probes ({stats.ProbesTraced} traced, {stats.Rays} rays), {stats.AtlasBytes / 1048576.0:0.0} MB");

    /// <summary>The overlay's second line about the probes: how many are active, inactive (not traced) and moved by relocation. Empty until the first frame's states have been read back.</summary>
    internal static string GiStatesLine(GiStats stats) => stats.ProbesActive < 0
        ? string.Empty
        : string.Create(CultureInfo.InvariantCulture, $"GI probes: {stats.ProbesActive} active ({stats.ProbesRelocated} moved), {stats.ProbesInactive} inactive");

    /// <summary>The path tracer's progress: the samples each pixel has out of the target.</summary>
    internal static string PathTracerLine(int samples, int target) => string.Create(CultureInfo.InvariantCulture, $"samples {samples} / {Math.Max(target, 1)}");

    /// <summary>The texture streamer on one line: what is resident of the budget, how many textures lack detail, what the last frame sent and what waits.</summary>
    internal static string TextureLine(TextureStreamStats textures) => string.Create(
        CultureInfo.InvariantCulture,
        $"textures: {textures.ResidentBytes / 1048576.0:0.#} / {textures.BudgetBytes / 1048576.0:0} MB{(textures.OverBudget ? " (over)" : "")}, {textures.BelowTarget} of {textures.Textures} below target, +{textures.UploadedLastFrame / 1024.0:0} KB, {textures.QueuedLevels} queued");

    /// <summary>The model library on one line: the models on the GPU and what they take of the budget, and how many are being read, were given back, or did not load.</summary>
    internal static string ModelLine(ModelLibraryStats models) => string.Create(
        CultureInfo.InvariantCulture,
        $"models: {models.Ready} ready ({models.GpuBytes / 1048576.0:0.#} / {models.BudgetBytes / 1048576.0:0} MB{(models.OverBudget ? ", over" : "")}), {models.Loading + models.Decoded} loading, {models.Evicted} evicted, {models.Failed} failed");

    /// <summary>What the camera drew of the meshes drawn by clusters: the clusters and their triangles.</summary>
    internal static string LodLine(RenderStats stats) => string.Create(CultureInfo.InvariantCulture, $"levels of detail: {stats.LodClusters} clusters, {stats.LodTriangles / 1000.0:0.#}k triangles");

    /// <summary>What the camera drew of the terrains: the patches (each of 32 x 32 quads) the selection chose, and whether it had to make the ranges of the levels smaller to keep to its cap.</summary>
    internal static string TerrainLine(RenderStats stats) => string.Create(CultureInfo.InvariantCulture, $"terrain: {stats.TerrainPatches} patches{(stats.TerrainCapped ? " (capped: the levels' ranges are smaller)" : "")}");

    /// <summary>The particle pool on one line: the particles alive (as counted a few frames ago), the effect instances that have their places in the pool, and those left out because it is full.</summary>
    internal static string ParticleLine(RenderStats stats) => string.Create(
        CultureInfo.InvariantCulture,
        $"particles: {stats.Particles} alive, {stats.ParticleInstances} effects{(stats.ParticlesDropped > 0 ? $", {stats.ParticlesDropped} dropped (pool full)" : "")}");

    private static void DrawLighting(DevOverlayData data)
    {
        if (data.Stats is { } stats)
        {
            Ui.Text(string.Create(CultureInfo.InvariantCulture, $"{stats.Draws} draws ({stats.Culled} culled, {stats.Occluded} occluded), {stats.Lights} lights"));
            if (stats.LodClusters > 0)
            {
                Ui.Text(LodLine(stats));
            }

            if (stats.TerrainPatches > 0)
            {
                Ui.Text(TerrainLine(stats));
            }

            if (stats.ParticleInstances > 0 || stats.ParticlesDropped > 0)
            {
                Ui.Text(ParticleLine(stats));
            }

            Ui.Text(TextureLine(stats.Textures));
            if (stats.Models.BudgetBytes > 0)
            {
                Ui.Text(ModelLine(stats.Models));
            }

            Ui.Text(stats.ClustersBuilt > 0
                ? string.Create(CultureInfo.InvariantCulture, $"clusters rebuilt this frame ({stats.ClustersBuilt})")
                : $"clusters: {ClusterGrid.CountX} x {ClusterGrid.CountY} x {ClusterGrid.CountZ}, up to {ClusterGrid.MaxLightsPerCluster} lights each");
        }

        if (data.Settings is { } settings)
        {
            // On top of the scene's own compensation (a PostProcess sets Exposure every frame, and would undo this one).
            float exposure = settings.DevExposure;
            if (Ui.SliderFloat("Exposure", ref exposure, 0.05f, 8f))
            {
                settings.DevExposure = exposure;
            }

            int view = Array.FindIndex(s_views, info => info.View == settings.Debug);
            if (Ui.Combo("View", ref view, s_viewNames))
            {
                settings.Debug = s_views[view].View;
            }

            bool bounds = settings.DebugOptions.ShowBounds;
            if (Ui.Checkbox("Bounds of meshes", ref bounds))
            {
                settings.DebugOptions.ShowBounds = bounds;
            }

            bool freeze = settings.DebugOptions.FreezeCulling;
            if (Ui.Checkbox("Freeze the culling", ref freeze))
            {
                settings.DebugOptions.FreezeCulling = freeze;
            }

            float lodError = settings.ClusterErrorPixels;
            if (Ui.SliderFloat("LOD error (px, 0: whole)", ref lodError, 0f, 8f))
            {
                settings.ClusterErrorPixels = lodError;
            }

            if (data.RayTracingAvailable)
            {
                bool rayShadows = settings.RayTracedShadows;
                if (Ui.Checkbox("Ray-traced shadows", ref rayShadows))
                {
                    settings.RayTracedShadows = rayShadows;
                }

                bool rayReflections = settings.RayTracedReflections;
                if (Ui.Checkbox("Ray-traced reflections", ref rayReflections))
                {
                    settings.RayTracedReflections = rayReflections;
                }

                bool rayAo = settings.RayTracedAo;
                if (Ui.Checkbox("Ray-traced AO", ref rayAo))
                {
                    settings.RayTracedAo = rayAo;
                }

                bool gi = settings.Gi == GiMode.Ddgi;
                if (Ui.Checkbox("Global illumination", ref gi))
                {
                    settings.Gi = gi ? GiMode.Ddgi : GiMode.Off;
                }

                if (data.Stats?.Gi is { Volumes: > 0 } giStats)
                {
                    Ui.Text(GiLine(giStats));
                    if (GiStatesLine(giStats) is { Length: > 0 } states)
                    {
                        Ui.Text(states);
                    }
                }

                bool giProbes = settings.GiDebugProbes;
                if (Ui.Checkbox("GI probes", ref giProbes))
                {
                    settings.GiDebugProbes = giProbes;
                }

                if (settings.GiDebugProbes)
                {
                    bool giInactive = settings.GiDebugInactive;
                    if (Ui.Checkbox("GI probes: inactive ones too", ref giInactive))
                    {
                        settings.GiDebugInactive = giInactive;
                    }
                }

                bool pathTracing = settings.PathTracing;
                if (Ui.Checkbox("Path tracer", ref pathTracing))
                {
                    settings.PathTracing = pathTracing;
                }

                if (settings.PathTracing)
                {
                    Ui.Text(PathTracerLine(data.Stats?.PathTracerSamples ?? 0, settings.PathTracerSamples));
                }
            }

            bool gtao = settings.Gtao;
            if (Ui.Checkbox("GTAO", ref gtao))
            {
                settings.Gtao = gtao;
            }

            bool taa = settings.Taa;
            if (Ui.Checkbox("TAA", ref taa))
            {
                settings.Taa = taa;
            }

            bool bloom = settings.Bloom;
            if (Ui.Checkbox("Bloom", ref bloom))
            {
                settings.Bloom = bloom;
            }
        }

        if (data.Camera is { } camera)
        {
            float fov = camera.VerticalFov * 180f / MathF.PI;
            if (Ui.SliderFloat("Field of view", ref fov, 20f, 120f, "%.0f deg"))
            {
                camera.VerticalFov = fov * MathF.PI / 180f;
            }

            float far = camera.ClusterFar;
            if (Ui.SliderFloat("Cluster range", ref far, 10f, 1000f, "%.0f m"))
            {
                camera.ClusterFar = far;
            }
        }
    }
}
