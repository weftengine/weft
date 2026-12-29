using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Weft.Content;
using Weft.Content.Terrain;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The terrains' share of <see cref="SceneRenderer"/> (Docs/engine/terrain.md): the plan of a frame (the ground's maps brought up to date, and for each view that draws a terrain, the patches <see cref="TerrainSelector"/> chose and
/// the records the shader reads them from), and the draws of the depth prepass, the sun's cascades and the forward pass, one instanced indexed draw of the patch grid for every terrain in each view.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private sealed record TerrainPipelines(Pipeline DepthOpaque, Pipeline DepthHoles, Pipeline ShadowOpaque, Pipeline ShadowHoles, Pipeline Forward);

    private sealed record TerrainRtPipelines(Pipeline Forward);

    /// <summary>The patches a terrain has in one view, and where their records are in the frame's arena: the draw's (<see cref="GpuTerrainDraw"/>) and the nodes' (<see cref="GpuTerrainNode"/>).</summary>
    private readonly record struct TerrainViewPlan(ulong Draw, ulong Nodes, int Count);

    private sealed record TerrainDrawPlan(bool Holes, bool CastsShadows, TerrainViewPlan Camera, TerrainViewPlan[] Cascades, TerrainViewPlan[] Local);

    // The view number of the local lights' shadow tile 0 (the camera is view 0, the sun's cascades 1 and up).
    private const int LocalShadowView = 16;

    /// <summary>What a frame draws of the terrains, made before the graph is built (<see cref="PlanTerrain"/>).</summary>
    private sealed class TerrainFramePlan
    {
        public List<TerrainDrawPlan> Draws { get; } = [];

        public int CameraPatches { get; set; }

        public bool Capped { get; set; }

        public bool RayForward { get; set; }

        public bool Any => Draws.Count > 0;
    }

    // The most patches a view draws of the terrains in all: each terrain's own cap is its share (more than one terrain is rare). 2048 patches of 32 x 32 quads is 2 million triangles at the most.
    private const int TerrainNodeCap = TerrainSelector.DefaultMaxNodes;

    private readonly OnDemandPipelines<TerrainPipelines> _terrainPipelines = new("Terrain: the terrain shader did not build, terrains are not drawn");
    private readonly OnDemandPipelines<TerrainRtPipelines> _terrainRtPipelines = new("Terrain: the terrain shader's variant that traces rays did not build, terrains are lit by the shadow maps");
    private readonly Dictionary<TerrainData, GpuTerrain> _gpuTerrains = [];
    private readonly Dictionary<(ulong Key, int View), TerrainSelector> _terrainSelectors = [];
    private readonly HashSet<ulong> _terrainKeysSeen = [];
    private readonly List<(ulong Key, int View)> _terrainStale = [];
    private GpuBuffer? _terrainIndices;
    private GpuMaterialResource? _terrainDefaultMaterial;
    private TerrainFramePlan? _terrainPlan;
    private bool _terrainCapWarned;

    /// <summary>The time the last frame spent choosing patches for its terrains (all views), in milliseconds: the CPU's share of the terrain's cost.</summary>
    internal double LastTerrainSelectMilliseconds { get; private set; }

    /// <summary>The maps of the ground of <paramref name="data"/> on the GPU, or null when no frame has drawn it (tests).</summary>
    internal GpuTerrain? TerrainMapsOf(TerrainData data) => _gpuTerrains.GetValueOrDefault(data);

    /// <summary>The number of grounds that have maps on the GPU (tests).</summary>
    internal int TerrainMapSets => _gpuTerrains.Count;

    private bool EnsureTerrainPipelines() => _terrainPipelines.TryEnsure(() => new ReloadablePipelines<TerrainPipelines>(_shaders, "Terrain pipelines", ["shaders://terrain.slang"], scope =>
    {
        CompiledShader terrain = _shaders.Load("shaders://terrain.slang", backend: _device.ShaderBackend);
        Pipeline Depth(string vertex, ShaderCode? fragment, string name) => scope.Add(_device.CreateGraphicsPipeline(
            new GraphicsPipelineDescription(terrain.Code(vertex), fragment, [], PixelFormat.D32Sfloat, CullMode: CullMode.Back, DepthTest: true, DepthWrite: true), name));
        ShaderCode holes = terrain.Code("terrainHolesFs");
        return new TerrainPipelines(
            Depth("terrainDepthVs", null, "Terrain depth"),
            Depth("terrainDepthVs", holes, "Terrain depth (holes)"),
            Depth("terrainShadowVs", null, "Terrain shadow"),
            Depth("terrainShadowVs", holes, "Terrain shadow (holes)"),
            scope.Add(_device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(terrain.Code("terrainForwardVs"), terrain.Code("terrainForwardFs"), [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: CullMode.Back, DepthTest: true), "Terrain forward")));
    }));

    private bool EnsureTerrainRtPipelines() => _terrainRtPipelines.TryEnsure(() => new ReloadablePipelines<TerrainRtPipelines>(_shaders, "Terrain pipelines (ray tracing)", ["shaders://terrain.slang"], scope =>
    {
        var defines = new Dictionary<string, string> { [RayDefine] = "1" };
        CompiledShader terrain = _shaders.Load("shaders://terrain.slang", defines, _device.ShaderBackend);
        return new TerrainRtPipelines(scope.Add(_device.CreateGraphicsPipeline(
            new GraphicsPipelineDescription(terrain.Code("terrainForwardVs"), terrain.Code("terrainForwardFs"), [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: CullMode.Back, DepthTest: true), "Terrain forward (ray tracing)")));
    }));

    /// <summary>
    /// The index buffer of the patch grid every patch is drawn with: 32 x 32 quads (33 x 33 vertices, numbered row by row), each quad two triangles split along the diagonal from (x, z) to (x + 1, z + 1), wound the way
    /// the ground's collision is (counter-clockwise seen from above). Made once.
    /// </summary>
    private GpuBuffer TerrainIndexBuffer()
    {
        if (_terrainIndices is { } existing)
        {
            return existing;
        }

        const int quads = TerrainMath.PatchQuads;
        const int across = TerrainMath.PatchVertices;
        var indices = new ushort[quads * quads * 6];
        int at = 0;
        for (int z = 0; z < quads; z++)
        {
            for (int x = 0; x < quads; x++)
            {
                ushort a = (ushort)((z * across) + x);
                ushort b = (ushort)(a + across);
                indices[at++] = a;
                indices[at++] = b;
                indices[at++] = (ushort)(b + 1);
                indices[at++] = a;
                indices[at++] = (ushort)(b + 1);
                indices[at++] = (ushort)(a + 1);
            }
        }

        GpuBuffer buffer = _device.CreateBuffer((ulong)(indices.Length * sizeof(ushort)), BufferUsage.Index | BufferUsage.TransferDestination, MemoryKind.DeviceLocal, "Terrain patch indices");
        _device.UploadBuffer(buffer, System.Runtime.InteropServices.MemoryMarshal.AsBytes(indices.AsSpan()), 0, BufferState.VertexIndexRead);
        _terrainIndices = buffer;
        return buffer;
    }

    /// <summary>The material of a layer that has none (its file is missing, or the terrain has no layers): a plain grey.</summary>
    private GpuMaterialResource TerrainDefaultMaterial() => _terrainDefaultMaterial ??= CreateMaterial(new MaterialData { Name = "Terrain default", BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), MetallicFactor = 0f, RoughnessFactor = 0.9f });

    /// <summary>
    /// The camera-relative box of a terrain (<paramref name="center"/> and half sizes <paramref name="extents"/>): its square, from the lowest height the ground may have to the highest.
    /// </summary>
    private static void TerrainBox(in TerrainPlacement terrain, Double3 camera, out Vector3 center, out Vector3 extents)
    {
        Vector3 origin = terrain.Position.RelativeTo(camera);
        TerrainData data = terrain.Data;
        extents = new Vector3(data.Size * 0.5f, (data.MaxHeight - data.MinHeight) * 0.5f, data.Size * 0.5f);
        center = origin + new Vector3(extents.X, ((data.MaxHeight + data.MinHeight) * 0.5f), extents.Z);
    }

    /// <summary>
    /// Brings the maps of the terrains of the frame up to date (the uploads go into the frame's commands, which run before the graph's passes), lets go of the maps of ground that no terrain has any more, and chooses the
    /// patches each view draws: the camera's by its frustum, and for each terrain that casts shadows, each of the sun's cascades by its box with the same ranges as the camera's view (the shadow of a patch has to be the
    /// shape of the patch the camera sees). The records go into the frame's arena. Null when the frame draws no terrain (none, the path tracer, or the shader does not build).
    /// </summary>
    private TerrainFramePlan? PlanTerrain(Frame frame, Camera camera, in Frustum frustum, in ShadowPlan shadows, bool pathTracing, bool rayForward)
    {
        foreach (GpuTerrain gpu in _gpuTerrains.Values)
        {
            gpu.Seen = false;
        }

        _terrainKeysSeen.Clear();
        TerrainFramePlan? plan = null;
        if (!pathTracing && _gather.Terrains.Count > 0 && EnsureTerrainPipelines())
        {
            plan = new TerrainFramePlan { RayForward = rayForward && EnsureTerrainRtPipelines() };
            long started = Stopwatch.GetTimestamp();
            _ = TerrainIndexBuffer();
            for (int t = 0; t < _gather.Terrains.Count; t++)
            {
                PlanOneTerrain(frame, camera, frustum, shadows, _gather.Terrains[t], plan);
            }

            LastTerrainSelectMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        else
        {
            LastTerrainSelectMilliseconds = 0;
        }

        BakeTerrainColors(frame, camera.Position, pathTracing);

        // What no terrain drew is let go of: the ground's maps (once the frames in flight have finished with them) and the selectors' memory.
        List<TerrainData>? unused = null;
        foreach ((TerrainData data, GpuTerrain gpu) in _gpuTerrains)
        {
            if (!gpu.Seen)
            {
                (unused ??= []).Add(data);
            }
        }

        if (unused is not null)
        {
            foreach (TerrainData data in unused)
            {
                frame.Defer(_gpuTerrains[data]);
                _gpuTerrains.Remove(data);
            }
        }

        _terrainStale.Clear();
        foreach ((ulong key, int view) in _terrainSelectors.Keys)
        {
            if (!_terrainKeysSeen.Contains(key))
            {
                _terrainStale.Add((key, view));
            }
        }

        foreach ((ulong, int) key in _terrainStale)
        {
            _terrainSelectors.Remove(key);
        }

        return plan is { Any: true } ? plan : null;
    }

    // The maps of the ground of a terrain on the GPU, brought up to date; the frame has it.
    private GpuTerrain TerrainMapsFor(Frame frame, TerrainData data)
    {
        if (!_gpuTerrains.TryGetValue(data, out GpuTerrain? gpu))
        {
            _gpuTerrains[data] = gpu = new GpuTerrain(_device, data);
        }

        gpu.Seen = true;
        gpu.Update(frame, data);
        return gpu;
    }

    private TerrainSelector SelectorFor(ulong key, int view)
    {
        if (!_terrainSelectors.TryGetValue((key, view), out TerrainSelector? selector))
        {
            _terrainSelectors[(key, view)] = selector = new TerrainSelector();
        }

        return selector;
    }

    private void PlanOneTerrain(Frame frame, Camera camera, in Frustum frustum, in ShadowPlan shadows, in TerrainPlacement terrain, TerrainFramePlan plan)
    {
        TerrainData data = terrain.Data;
        GpuTerrain gpu = TerrainMapsFor(frame, data);
        _terrainKeysSeen.Add(terrain.Key);

        Vector3 origin = terrain.Position.RelativeTo(camera.Position);
        TerrainSelector selector = SelectorFor(terrain.Key, 0);
        int count = selector.Select(data, origin, TerrainCull.ForFrustum(frustum), TerrainSelector.DefaultRangeScale, TerrainNodeCap);
        if (selector.Capped)
        {
            plan.Capped = true;
            if (!_terrainCapWarned)
            {
                _terrainCapWarned = true;
                Log.Warn("Terrain", $"The terrain {data.Asset.Size:0} m wide needs more than {TerrainNodeCap} patches in view: the levels' ranges are made smaller, so the ground is coarser near the camera than the settings say (shown once).");
            }
        }

        plan.CameraPatches += count;
        float rangeScale = selector.RangeScale;
        ulong drawAddress = WriteTerrainDraw(frame, gpu, data, terrain, origin, rangeScale);
        TerrainViewPlan cameraView = WriteTerrainNodes(frame, selector, data, origin, drawAddress);

        var cascades = new TerrainViewPlan[shadows.Cascades.Length];
        if (terrain.CastsShadows)
        {
            for (int c = 0; c < cascades.Length; c++)
            {
                TerrainSelector cascadeSelector = SelectorFor(terrain.Key, 1 + c);
                cascadeSelector.Select(data, origin, TerrainCull.ForCascade(shadows.Cascades[c]), rangeScale, TerrainNodeCap);
                ulong cascadeDraw = Math.Abs(cascadeSelector.RangeScale - rangeScale) < 1e-6f ? drawAddress : WriteTerrainDraw(frame, gpu, data, terrain, origin, cascadeSelector.RangeScale);
                cascades[c] = WriteTerrainNodes(frame, cascadeSelector, data, origin, cascadeDraw);
            }
        }

        // The local lights' shadow tiles: the patches within a light's reach, chosen once for all of its tiles, with the camera's ranges.
        var local = new TerrainViewPlan[terrain.CastsShadows ? shadows.LocalTiles.Count : 0];
        for (int t = 0; t < local.Length; t++)
        {
            LocalShadowTile tile = shadows.LocalTiles[t];
            if (t > 0 && shadows.LocalTiles[t - 1].LightIndex == tile.LightIndex)
            {
                local[t] = local[t - 1];
                continue;
            }

            TerrainSelector lightSelector = SelectorFor(terrain.Key, LocalShadowView + tile.LightIndex);
            lightSelector.Select(data, origin, TerrainCull.ForSphere(tile.Position, tile.Radius), rangeScale, TerrainNodeCap);
            ulong lightDraw = Math.Abs(lightSelector.RangeScale - rangeScale) < 1e-6f ? drawAddress : WriteTerrainDraw(frame, gpu, data, terrain, origin, lightSelector.RangeScale);
            local[t] = WriteTerrainNodes(frame, lightSelector, data, origin, lightDraw);
        }

        plan.Draws.Add(new TerrainDrawPlan(data.Holes is not null, terrain.CastsShadows, cameraView, cascades, local));
    }

    // The record a draw of the terrain reads (GpuTerrainDraw): where it is, its maps, its layers and the ranges its levels morph over.
    private ulong WriteTerrainDraw(Frame frame, GpuTerrain gpu, TerrainData data, in TerrainPlacement terrain, Vector3 origin, float rangeScale)
    {
        FrameAllocation memory = frame.Allocate(sizeof(GpuTerrainDraw), 16);
        var draw = (GpuTerrainDraw*)memory.Memory;
        *draw = default;
        int layers = Math.Clamp(data.Asset.Layers.Count, 1, TerrainAsset.MaxLayers);
        draw->Origin = new Vector4(origin, data.Size);
        draw->Heights = new Vector4(data.MinHeight, data.MaxHeight - data.MinHeight, data.CellSize, data.Samples);
        draw->Maps = new UInt4(gpu.HeightsIndex, _linearClampSamplerIndex, gpu.HolesIndex, _clampSamplerIndex);
        draw->Splats = new UInt4(gpu.SplatIndex(0), gpu.SplatIndex(1), (uint)layers, data.Holes is not null ? TerrainDrawFlags.Holes : 0u);
        draw->Misc = new Vector4(data.LevelCount, 0f, 0f, 0f);
        Span<float> morph = stackalloc float[20];
        morph.Clear();
        for (int level = 0; level < Math.Min(data.LevelCount, 10); level++)
        {
            (float start, float end) = TerrainSelector.MorphRange(data, level, rangeScale);
            morph[level * 2] = start;
            morph[(level * 2) + 1] = end;
        }

        for (int i = 0; i < 5; i++)
        {
            draw->Morph[i] = new Vector4(morph[i * 4], morph[(i * 4) + 1], morph[(i * 4) + 2], morph[(i * 4) + 3]);
        }

        for (int layer = 0; layer < layers; layer++)
        {
            GpuMaterialResource? material = layer < data.Asset.Layers.Count ? _gather.TerrainLayers[terrain.LayerStart + layer] : null;
            draw->Layers[layer] = new GpuTerrainLayer
            {
                Material = (material ?? TerrainDefaultMaterial()).Buffer.Address,
                Tiling = layer < data.Asset.Layers.Count ? data.Asset.Layers[layer].Tiling : 10f,
            };
        }

        for (int layer = layers; layer < TerrainAsset.MaxLayers; layer++)
        {
            draw->Layers[layer].Material = draw->Layers[0].Material;   // never read, but never a null pointer
            draw->Layers[layer].Tiling = 1f;
        }

        return memory.Address;
    }

    // The nodes a selector chose, as the shader reads them (GpuTerrainNode): the corner of each relative to the camera.
    private TerrainViewPlan WriteTerrainNodes(Frame frame, TerrainSelector selector, TerrainData data, Vector3 origin, ulong drawAddress)
    {
        IReadOnlyList<TerrainNode> nodes = selector.Nodes;
        if (nodes.Count == 0)
        {
            return default;
        }

        FrameAllocation memory = frame.Allocate(nodes.Count * sizeof(GpuTerrainNode), 16);
        var written = (GpuTerrainNode*)memory.Memory;
        for (int i = 0; i < nodes.Count; i++)
        {
            TerrainNode node = nodes[i];
            float width = data.NodeSize(node.Level);
            written[i] = new GpuTerrainNode
            {
                X = origin.X + (node.X * width),
                Z = origin.Z + (node.Z * width),
                Info = (uint)node.Level | ((uint)node.Edges << 8),
                Grid = (uint)node.X | ((uint)node.Z << 16),
            };
        }

        return new TerrainViewPlan(drawAddress, memory.Address, nodes.Count);
    }

    /// <summary>
    /// Draws the terrains of the plan into the view <paramref name="view"/> (0 the camera's, 1 + c the sun's cascade c, <see cref="LocalShadowView"/> + t the local lights' shadow tile t): one instanced draw of the patch grid for each, in the depth prepass (<paramref name="pass"/> 0), a cascade (1)
    /// or the forward pass (2). <paramref name="viewProjAddress"/> is the cascade's view-projection (0 for the camera's). <paramref name="instead"/> is a pipeline to draw with in place of the pass's: a debug view's.
    /// </summary>
    private void DrawTerrain(CommandRecorder recorder, ulong frameAddress, int pass, int view, ulong viewProjAddress, Pipeline? instead = null)
    {
        if (_terrainPlan is not { } plan || !_terrainPipelines.IsMade)
        {
            return;
        }

        TerrainPipelines pipelines = _terrainPipelines.Current;
        Pipeline? bound = null;
        bool indicesBound = false;
        foreach (TerrainDrawPlan draw in plan.Draws)
        {
            if (view > 0 && !draw.CastsShadows)
            {
                continue;
            }

            TerrainViewPlan patches = view == 0 ? draw.Camera
                : view >= LocalShadowView ? (view - LocalShadowView < draw.Local.Length ? draw.Local[view - LocalShadowView] : default)
                : view - 1 < draw.Cascades.Length ? draw.Cascades[view - 1] : default;
            if (patches.Count == 0)
            {
                continue;
            }

            Pipeline pipeline = instead ?? pass switch
            {
                0 => draw.Holes ? pipelines.DepthHoles : pipelines.DepthOpaque,
                1 => draw.Holes ? pipelines.ShadowHoles : pipelines.ShadowOpaque,
                _ => plan.RayForward && _terrainRtPipelines.IsMade ? _terrainRtPipelines.Current.Forward : pipelines.Forward,
            };
            if (!ReferenceEquals(pipeline, bound))
            {
                recorder.BindPipeline(pipeline);
                bound = pipeline;
            }

            if (!indicesBound)
            {
                recorder.BindIndexBuffer(_terrainIndices!, IndexFormat.Index16);
                indicesBound = true;
            }

            recorder.PushConstants(new GpuTerrainPush { Frame = frameAddress, Draw = patches.Draw, Nodes = patches.Nodes, ViewProj = viewProjAddress });
            recorder.DrawIndexed(TerrainMath.PatchQuads * TerrainMath.PatchQuads * 6, (uint)patches.Count);
        }
    }

    /// <summary>The camera-relative extent along <paramref name="toSun"/> that the terrains that cast shadows reach, for the cascades' depth range (the furthest toward the sun of their boxes); -infinity when none does.</summary>
    private float TerrainMaxLightZ(Double3 camera, Vector3 toSun)
    {
        float max = float.NegativeInfinity;
        foreach (TerrainPlacement terrain in _gather.Terrains)
        {
            if (!terrain.CastsShadows)
            {
                continue;
            }

            TerrainBox(terrain, camera, out Vector3 center, out Vector3 extents);
            float along = (MathF.Abs(toSun.X) * extents.X) + (MathF.Abs(toSun.Y) * extents.Y) + (MathF.Abs(toSun.Z) * extents.Z);
            max = MathF.Max(max, Vector3.Dot(center, toSun) + along);
        }

        return max;
    }

    private void DisposeTerrain()
    {
        foreach (GpuTerrain gpu in _gpuTerrains.Values)
        {
            gpu.Dispose();
        }

        _gpuTerrains.Clear();
        _terrainIndices?.Dispose();
        _terrainRayTracing?.Dispose();
        _terrainDefaultMaterial?.DisposeAfterWaitIdle();
    }
}
