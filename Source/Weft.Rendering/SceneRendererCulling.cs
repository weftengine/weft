using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Core.Diagnostics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The GPU culling's share of <see cref="SceneRenderer"/>: the cull pass that lists the opaque and masked draws of the camera's view and of the shadow views, the two phases of occlusion culling against the depth
/// pyramid, the depth prepasses, the indirect draws of what the cull pass listed, the CPU culling of the blended draws, and the statistics the GPU's counters come back as.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private static readonly ProfilerSite s_cullZone = Profiler.Site("Cull blended draws");
    private static readonly ProfilerSite s_layoutZone = Profiler.Site("Lay out draw commands");

    private readonly ReloadablePipelines<CullPipelines> _cull;
    private readonly ReloadablePipelines<HizPipelines> _hiz;
    private readonly DrawRanges _ranges = new();
    private readonly List<GpuClusterChunk> _clusterChunks = [];
    private readonly GpuBuffer?[] _drawCountReadback;
    private readonly FrameCounts[] _pendingCounts;
    private readonly int[]?[] _viewWeights;
    private readonly bool[]?[] _clusteredRanges;
    private readonly List<GpuCullView> _cullViews = [];
    private readonly List<int> _viewOfTile = [];
    private DrawCounts _publishedCounts;
    private FrameCounts _lastCounts;
    private int _lastSlot = -1;
    private BoxSet _boxes = new(0); // the blended draws' boxes, which the CPU culls
    private byte[] _visible = [];

    // The depth pyramid of the last frame that culled with occlusion, and the camera it was seen from: what the next frame's first phase tests against (valid while the image keeps its size and every frame builds it).
    private DepthPyramid? _pyramid;
    private bool _pyramidValid;
    private Double3 _pyramidCameraPosition;
    private Matrix4x4 _pyramidViewProj = Matrix4x4.Identity;

    private sealed record CullPipelines(Pipeline Cull, Pipeline Occluded);

    private sealed record HizPipelines(Pipeline FromDepth, Pipeline Downsample);

    /// <summary>The depth pyramid (<c>hiz.slang</c>): an image with a mip chain down to one texel, kept from one frame to the next. Its state is where the last frame left it.</summary>
    private sealed class DepthPyramid : IDisposable
    {
        private readonly GraphicsDevice _device;

        public DepthPyramid(GraphicsDevice device, uint depthWidth, uint depthHeight)
        {
            _device = device;
            DepthWidth = depthWidth;
            DepthHeight = depthHeight;
            (Width, Height) = OcclusionMath.FirstLevelSize(depthWidth, depthHeight);
            Image = device.CreateImage(new ImageDescription(PixelFormat.R32Sfloat, Width, Height, ImageUsage.Sampled | ImageUsage.Storage, MipLevels: OcclusionMath.LevelCount(Width, Height)), "Depth pyramid");
            SampledIndex = device.Bindless.AddSampledImage(Image);
            Parts = new TransientPool.PartViews(device, Image);

            // A view of all the levels cannot be written; a pyramid of one level is its own view.
            StorageIndex = Levels == 1 ? device.Bindless.AddStorageImage(Image.View) : 0;
        }

        public GpuImage Image { get; }

        /// <summary>The views of its levels: every frame reads and writes each on its own.</summary>
        public TransientPool.PartViews Parts { get; }

        public uint SampledIndex { get; }

        public uint StorageIndex { get; }

        /// <summary>The size of the depth image it is made from.</summary>
        public uint DepthWidth { get; }
        public uint DepthHeight { get; }

        /// <summary>The size of its first level.</summary>
        public uint Width { get; }
        public uint Height { get; }

        public uint Levels => Image.Description.MipLevels;

        public ImageState State { get; set; } = ImageState.Undefined;

        public void Dispose()
        {
            if (StorageIndex != 0)
            {
                _device.Bindless.RemoveStorageImage(StorageIndex);
            }

            _device.Bindless.RemoveSampledImage(SampledIndex);
            Parts.Dispose();
            Image.Dispose();
        }
    }

    /// <summary>The cull shaders' workgroup: <see cref="CullGroupSize"/> instances, or a chunk of as many clusters (<see cref="GpuClusterChunk"/>).</summary>
    private const uint CullGroupSize = 64;

    /// <summary>
    /// What the cull passes' workgroups test: the first <see cref="InstanceGroups"/> the frame's <see cref="Instances"/>, the others one of the <see cref="ChunkCount"/> chunks of clusters at <see cref="Chunks"/>
    /// each, chosen by <see cref="Lod"/> (<see cref="GpuCullData.Lod"/>). A thread's number is also its place in the occlusion marks.
    /// </summary>
    private readonly record struct CullWork(uint Instances, uint ChunkCount, ulong Chunks, LodChoice Lod)
    {
        public uint InstanceGroups => (Instances + CullGroupSize - 1) / CullGroupSize;

        public uint Groups => InstanceGroups + ChunkCount;

        /// <summary>The occlusion marks: one for each thread.</summary>
        public uint Threads => Groups * CullGroupSize;
    }

    /// <summary>
    /// The buffers the cull passes made and the draw passes read, and what a later pass needs of the first: <see cref="Views"/> is the number of the camera's and the shadows' views (the second phase's view, when
    /// there is one, comes after them), <see cref="ViewWeights"/> how many draws into shadow maps a command of each view stands for. The default, of a frame without opaque or masked draws (or that is path traced),
    /// is not <see cref="IsValid"/>: nothing reads it.
    /// </summary>
    private readonly record struct CullHandles(BufferHandle Commands, BufferHandle Counts, BufferHandle Marks, ulong RangeTable, GpuBuffer Readback, int CounterCount, int Views, CullWork Work, int[] ViewWeights)
    {
        public bool IsValid => Commands.IsValid;

        /// <summary>Declares that <paramref name="pass"/> draws from the commands and the counts (nothing when there are none).</summary>
        public void DeclareReads(PassBuilder pass)
        {
            if (IsValid)
            {
                pass.ReadIndirect(Commands);
                pass.ReadIndirect(Counts);
            }
        }
    }

    /// <summary>What a frame does about occlusion culling (<see cref="RenderSettings.OcclusionCulling"/>).</summary>
    private readonly record struct OcclusionPlan(DepthPyramid? Pyramid, bool TwoPhases, Matrix4x4 PreviousViewProj, Vector3 CameraDelta, Matrix4x4 ViewProj, float Near);

    /// <summary>What the GPU's counters of a frame come to (<see cref="RenderStats.Draws"/>, <see cref="RenderStats.Culled"/>, <see cref="RenderStats.ShadowDraws"/> and the others of the GPU).</summary>
    private readonly record struct DrawCounts(int Draws, int Culled, int ShadowDraws, int Occluded, int LodClusters, long LodTriangles);

    /// <summary>What a frame counted on the CPU, which its readback of the GPU's counts completes into <see cref="RenderStats"/> once the frame is done.</summary>
    private struct FrameCounts
    {
        /// <summary>Whether the frame had a second phase of occlusion culling: its view (the one after the others) and the count of what stayed hidden are in the readback.</summary>
        public bool TwoPhases;

        /// <summary>The frame's cull ranges and views (the counters its readback holds: a counter for each range in each view), and the instances in the ranges: what the GPU culled or kept.</summary>
        public int Ranges;
        public int Views;
        public int Ranged;

        /// <summary>By view: how many draws into shadow maps a command of the view stands for (the camera's view 0: none; a cascade's: one; a local light's: one for each of its tiles, which all draw what the light's view lists).</summary>
        public int[]? ViewWeights;

        /// <summary>By range: whether its commands are clusters (<see cref="DrawRanges.Range.Clustered"/>).</summary>
        public bool[]? Clustered;

        /// <summary>The blended draws the CPU drew, and left out.</summary>
        public int BlendDrawn;
        public int BlendCulled;
        public bool Valid;
    }

    /// <summary>
    /// Whether the depth and forward passes take the number of draws of a range of commands from the GPU (<c>DrawIndexedIndirectCount</c>); without, they draw the range's whole capacity, whose unused commands
    /// have an instance count of 0 (the cull pass's clearing makes them so). On when the device supports it; a test turns it off to run the fallback Metal uses.
    /// </summary>
    internal bool UseDrawIndirectCount { get; set; }

    /// <summary>How the last frame's opaque and masked instances were laid out in the cull pass's commands, for tests.</summary>
    internal DrawRanges DrawRangeLayout => _ranges;

    /// <summary>The statistics of the frame rendered last, all of them exact: waits for the GPU to finish it (a stall: for tests and tools, not for a frame loop). Null before the first frame.</summary>
    internal RenderStats? ReadExactStats()
    {
        if (_lastSlot < 0)
        {
            return null;
        }

        _device.WaitIdle();
        FrameCounts counts = _lastCounts;
        DrawCounts exact = CompleteDrawCounts(_lastSlot, counts);
        return LastStats! with { Draws = exact.Draws, Culled = exact.Culled, ShadowDraws = exact.ShadowDraws, Occluded = exact.Occluded, LodClusters = exact.LodClusters, LodTriangles = exact.LodTriangles };
    }

    /// <summary>
    /// The views the cull pass of the frame rendered last tested against (the camera's first, then the sun's cascades, then each shadow-casting light's), and for each how many instances it listed (waits for the GPU, like
    /// <see cref="ReadExactStats"/>); empty before a frame with opaque or masked instances. For tests.
    /// </summary>
    internal (GpuCullView[] Views, int[] Survivors) ReadExactViewCounts()
    {
        if (_lastSlot < 0 || _lastCounts.Ranges == 0)
        {
            return ([], []);
        }

        _device.WaitIdle();
        FrameCounts counts = _lastCounts;
        byte[] bytes = _drawCountReadback[_lastSlot]!.Read(0, counts.Views * counts.Ranges * sizeof(uint));
        var survivors = new int[counts.Views];
        for (int view = 0; view < counts.Views; view++)
        {
            for (int i = 0; i < counts.Ranges; i++)
            {
                survivors[view] += (int)BitConverter.ToUInt32(bytes, ((view * counts.Ranges) + i) * sizeof(uint));
            }
        }

        return (_cullViews.ToArray(), survivors);
    }

    /// <summary>
    /// The depth pyramid the last frame left (waits for the GPU, like <see cref="ReadExactStats"/>), its levels from the first one down, and the size of the first; null when no frame made one (occlusion culling was off,
    /// or nothing was drawn). For tests.
    /// </summary>
    internal (float[][] Levels, uint Width, uint Height)? ReadDepthPyramid()
    {
        if (_pyramid is not { } pyramid || !_pyramidValid)
        {
            return null;
        }

        _device.WaitIdle();
        var levels = new float[pyramid.Levels][];
        for (uint level = 0; level < pyramid.Levels; level++)
        {
            byte[] bytes = _device.ReadImage(pyramid.Image, ImageState.ShaderRead, level);
            levels[level] = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, levels[level], 0, bytes.Length);
        }

        return (levels, pyramid.Width, pyramid.Height);
    }

    /// <summary>
    /// The blended draws are drawn far to near, which needs them on the CPU: culled here against <paramref name="frustum"/> (the planes the cull pass tests, with SIMD; a skinned draw's box is not where its vertices
    /// go, so it is kept), then sorted. Returns how many were left out.
    /// </summary>
    private int CullBlendDraws(in Frustum frustum, bool cullDraws)
    {
        List<Draw> blend = _blendDraws;
        int culled = 0;
        if (cullDraws && blend.Count > 0)
        {
            if (_boxes.Count < blend.Count)
            {
                _boxes = new BoxSet((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(blend.Count, 64)));
                _visible = new byte[_boxes.ResultLength];
            }

            for (int i = 0; i < blend.Count; i++)
            {
                _boxes.Set(i, blend[i].Center, blend[i].Extents);
            }

            using (Profiler.Zone(s_cullZone))
            {
                FrustumCulling.Cull(frustum, _boxes, _visible);
            }

            int kept = 0;
            for (int i = 0; i < blend.Count; i++)
            {
                if (!blend[i].IsSkinned && !FrustumCulling.IsVisible(_visible, i))
                {
                    culled++;
                    continue;
                }

                blend[kept++] = blend[i];
            }

            blend.RemoveRange(kept, blend.Count - kept);
        }

        // The centers are offsets from the camera.
        blend.Sort((a, b) => b.Center.LengthSquared().CompareTo(a.Center.LengthSquared()));
        return culled;
    }

    /// <summary>
    /// What the frame does about occlusion culling: the camera's view is also tested against the pyramid of the frame before when there is one (it was made at this size, and by the frame right before), and what it hides
    /// is tested again after the depth prepass. The pyramid is made from every frame's final depth, whatever the first phase did; it is made again when the size changes.
    /// </summary>
    private OcclusionPlan PlanOcclusion(Frame frame, RenderSettings settings, bool pathTracing, Double3 cameraPosition, Matrix4x4 viewProj, float near, uint width, uint height)
    {
        DepthPyramid? pyramid = null;
        bool twoPhases = false;
        if (settings.OcclusionCulling && _frozenView is null && settings.CullDraws && !pathTracing && _ranges.Count > 0 && width >= 1 && height >= 1)
        {
            if (_pyramid is null || _pyramid.DepthWidth != width || _pyramid.DepthHeight != height)
            {
                if (_pyramid is not null)
                {
                    frame.Defer(_pyramid);
                }

                _pyramid = new DepthPyramid(_device, width, height);
                _pyramidValid = false;
            }

            pyramid = _pyramid;
            twoPhases = _pyramidValid;
        }
        else
        {
            _pyramidValid = false;
        }

        return new OcclusionPlan(pyramid, twoPhases, _pyramidViewProj, twoPhases ? (Vector3)(cameraPosition - _pyramidCameraPosition) : Vector3.Zero, viewProj, near);
    }

    /// <summary>The frame has run: its pyramid is what the next frame's first phase tests against.</summary>
    private void FinishOcclusion(in OcclusionPlan occlusion, Double3 cameraPosition)
    {
        if (occlusion.Pyramid is { } pyramid)
        {
            pyramid.State = ImageState.ShaderRead;
            _pyramidValid = true;
            _pyramidCameraPosition = cameraPosition;
            _pyramidViewProj = occlusion.ViewProj;
        }
    }

    /// <summary>
    /// The cull pass of the frame: one thread per instance and view tests the instance's box against the view and appends the draw of a survivor to its range of commands in that view's copy of them (cull.slang). The views
    /// are the main camera's frustum, each cascade's box and each shadow-casting light's sphere (the six tiles of a point light draw what one sphere lists). The counters are zeroed first (and, without draws that take
    /// their count from the GPU, the commands: an unused one has an instance count of 0); a copy of them goes to this slot's readback buffer for the statistics. It comes before every pass that draws.
    /// </summary>
    private CullHandles AddFrameCull(RenderGraph graph, Frame frame, int slot, ulong frameAddress, in Frustum frustum, in ShadowPlan shadows, bool cullEnabled, int instanceCount, in OcclusionPlan occlusion, ImageHandle pyramid, LodChoice lod)
    {
        List<GpuCullView> views = _cullViews;
        views.Clear();
        _viewOfTile.Clear();
        views.Add(new GpuCullView { Kind = CullViewKind.Frustum, Data0 = frustum.Left, Data1 = frustum.Right, Data2 = frustum.Bottom, Data3 = frustum.Top, Data4 = frustum.Near });
        foreach (CascadeData cascade in shadows.Cascades)
        {
            Matrix4x4 toLight = cascade.LightView;
            views.Add(new GpuCullView
            {
                Kind = CullViewKind.Ortho,
                Data0 = new Vector4(toLight.M11, toLight.M21, toLight.M31, 0f),
                Data1 = new Vector4(toLight.M12, toLight.M22, toLight.M32, 0f),
                Data2 = new Vector4(toLight.M13, toLight.M23, toLight.M33, 0f),
                Data3 = new Vector4(cascade.Left, cascade.Right, cascade.Bottom, cascade.Top),
                Data4 = new Vector4(cascade.ZMin, cascade.ZMax, 0f, 0f),
            });
        }

        // The tiles of one light follow each other and share its sphere.
        List<LocalShadowTile> tiles = shadows.LocalTiles;
        for (int t = 0; t < tiles.Count; t++)
        {
            if (t == 0 || tiles[t].LightIndex != tiles[t - 1].LightIndex)
            {
                views.Add(new GpuCullView { Kind = CullViewKind.Sphere, Data0 = new Vector4(tiles[t].Position, tiles[t].Radius) });
            }

            _viewOfTile.Add(views.Count - 1);
        }

        int[] viewWeights = _viewWeights[slot] is { } kept && kept.Length >= views.Count ? kept : (_viewWeights[slot] = new int[Math.Max(views.Count, 8)]);
        Array.Clear(viewWeights);
        for (int c = 0; c < shadows.Cascades.Length; c++)
        {
            viewWeights[1 + c] = 1;
        }

        foreach (int tileView in _viewOfTile)
        {
            viewWeights[tileView]++;
        }

        CullHandles cull = AddCullPasses(graph, frame, slot, frameAddress, CollectionsMarshal.AsSpan(views), cullEnabled, instanceCount, occlusion, pyramid, viewWeights, lod);
        if (!occlusion.TwoPhases)
        {
            AddReadCounts(graph, cull);
        }

        return cull;
    }

    /// <summary>
    /// Adds the passes that clear the draw counts and cull the instances against every one of <paramref name="views"/> into the commands; returns what the draw passes read.
    /// View v's commands are those of the layout (<see cref="DrawRanges"/>) shifted by v times the commands of all the ranges, and its counters those of the ranges shifted by v times their number. With
    /// <paramref name="occlusion"/> in two phases the commands and counters have one more view, after the others (the second phase's), and the counters one more number, after those (what the second phase found
    /// hidden); the camera's view then tests against the pyramid and marks what it hides in a buffer with a number for every thread. The workgroups after the instances' test the frame's chunks of clusters
    /// (<see cref="CullWork"/>), each cluster chosen by <paramref name="lod"/>.
    /// </summary>
    private CullHandles AddCullPasses(RenderGraph graph, Frame frame, int slot, ulong frameAddress, ReadOnlySpan<GpuCullView> views, bool cullEnabled, int instanceCount, in OcclusionPlan occlusion, ImageHandle pyramid, int[] viewWeights, LodChoice lod)
    {
        bool countFromGpu = UseDrawIndirectCount;
        bool twoPhases = occlusion.TwoPhases;
        ReadOnlySpan<DrawRanges.Range> ranges = _ranges.Ranges;
        int cameraAndShadowViews = views.Length;
        int viewCount = cameraAndShadowViews + (twoPhases ? 1 : 0);

        FrameAllocation cullData;
        FrameAllocation table;
        CullWork work;
        using (Profiler.Zone(s_layoutZone))
        {
            ReadOnlySpan<GpuClusterChunk> chunks = CollectionsMarshal.AsSpan(_clusterChunks);
            FrameAllocation chunkMemory = frame.Allocate(Math.Max(1, chunks.Length) * sizeof(GpuClusterChunk), 16);
            chunks.CopyTo(new Span<GpuClusterChunk>(chunkMemory.Memory, chunks.Length));
            work = new CullWork((uint)instanceCount, (uint)chunks.Length, chunkMemory.Address, lod);

            // What the GPU needs of a range: where its commands start and how many instances it was given.
            table = frame.Allocate(ranges.Length * sizeof(GpuCullRange), 16);
            var gpuRanges = (GpuCullRange*)table.Memory;
            for (int i = 0; i < ranges.Length; i++)
            {
                gpuRanges[i] = new GpuCullRange { FirstCommand = ranges[i].FirstCommand, Capacity = ranges[i].Capacity };
            }

            FrameAllocation viewMemory = frame.Allocate(views.Length * sizeof(GpuCullView), 16);
            views.CopyTo(new Span<GpuCullView>(viewMemory.Memory, views.Length));

            cullData = frame.Allocate(sizeof(GpuCullData), 16);
            *(GpuCullData*)cullData.Memory = CompleteCullData(new GpuCullData
            {
                Views = viewMemory.Address,
                Ranges = table.Address,
                ViewCount = (uint)views.Length,
                RangeCount = (uint)ranges.Length,
                TotalCommands = _ranges.TotalCommands,
                CullEnabled = cullEnabled ? 1u : 0u,
                Occlusion = twoPhases ? 1u : 0u,
            }, occlusion, work, viewCount);
        }

        int counterCount = (viewCount * ranges.Length) + DrawRanges.ExtraCounters;
        GpuBuffer readback = DrawCountReadback(frame, slot, counterCount);
        BufferHandle commands = graph.CreateBuffer("Draw commands", _ranges.CommandBytes(viewCount), BufferUsage.Storage | BufferUsage.Indirect);
        BufferHandle counts = graph.CreateBuffer("Draw counts", _ranges.CounterBytes(viewCount), BufferUsage.Storage | BufferUsage.Indirect);
        BufferHandle marks = twoPhases ? graph.CreateBuffer("Occlusion marks", BitOperations.RoundUpToPowerOf2(Math.Max(work.Threads, 16u)) * sizeof(uint), BufferUsage.Storage) : default;

        graph.AddPass("Clear draw counts", PassType.Transfer, pass =>
        {
            pass.CopyTo(counts);
            if (!countFromGpu)
            {
                pass.CopyTo(commands);
            }

            pass.Execute(context =>
            {
                context.Recorder.FillBuffer(context.Buffer(counts));
                if (!countFromGpu)
                {
                    context.Recorder.FillBuffer(context.Buffer(commands));
                }
            });
        });

        graph.AddPass("Cull", PassType.Compute, pass =>
        {
            pass.ReadWrite(counts);
            if (countFromGpu)
            {
                pass.Write(commands);
            }
            else
            {
                pass.ReadWrite(commands);
            }

            if (twoPhases)
            {
                pass.Write(marks);
                pass.ReadSampled(pyramid);
            }

            pass.Execute(context =>
            {
                var data = (GpuCullData*)cullData.Memory;
                data->Commands = context.Buffer(commands).Address;
                data->Counters = context.Buffer(counts).Address;
                if (twoPhases)
                {
                    data->Marks = context.Buffer(marks).Address;
                    data->Pyramid = context.Image(pyramid).SampledIndex;
                }

                context.Recorder.BindPipeline(_cull.Current.Cull);
                context.Recorder.PushConstants(new GpuCullPush { Frame = frameAddress, Data = cullData.Address });
                context.Recorder.Dispatch(work.Groups, (uint)cameraAndShadowViews);
            });
        });

        return new CullHandles(commands, counts, marks, table.Address, readback, counterCount, cameraAndShadowViews, work, viewWeights);
    }

    /// <summary>
    /// Fills in what both cull passes test (<paramref name="work"/>: the instances, and the clusters, whose triangles the camera's views count in the counter after those of <paramref name="viewCount"/> views' ranges),
    /// and what they need to test the camera's view against the depth pyramid.
    /// </summary>
    private GpuCullData CompleteCullData(GpuCullData data, in OcclusionPlan occlusion, in CullWork work, int viewCount)
    {
        data.InstanceCount = work.Instances;
        data.Chunks = work.Chunks;
        data.InstanceGroups = work.InstanceGroups;
        data.Lod = work.Lod.Parameters;
        data.Eye = new Vector4(work.Lod.Eye, 0f);
        data.LodTriangleCounter = (uint)DrawRanges.LodTriangleCounter(viewCount, _ranges.Count);
        if (occlusion.Pyramid is not { } pyramid || !occlusion.TwoPhases)
        {
            return data;
        }

        data.PyramidMips = pyramid.Levels;
        data.PyramidWidth = pyramid.Width;
        data.PyramidHeight = pyramid.Height;
        data.DepthWidth = pyramid.DepthWidth;
        data.DepthHeight = pyramid.DepthHeight;
        data.Params = new Vector4(occlusion.Near, OcclusionMath.Epsilon, 0f, 0f);
        data.ViewProj = occlusion.PreviousViewProj;
        data.CameraDelta = new Vector4(occlusion.CameraDelta, 0f);
        return data;
    }

    /// <summary>
    /// The depth prepass of what the cull pass listed for the camera; with occlusion in two phases, then the pyramid of the depth it drew, the instances the first phase marked tested against it, and a second depth prepass
    /// that adds what they leave to the same depth (the second phase's view, after the others); and the pyramid of the final depth, which is the next frame's.
    /// </summary>
    private void AddDepthPasses(RenderGraph graph, Frame frame, ulong frameAddress, ImageHandle depth, in CullHandles cull, in OcclusionPlan occlusion, ImageHandle pyramid, BufferHandle skinnedVertices)
    {
        CullHandles handles = cull;
        graph.AddPass("Depth prepass", PassType.Graphics, pass =>
        {
            pass.WriteDepth(depth);
            ReadIfValid(pass, skinnedVertices);
            handles.DeclareReads(pass);
            pass.Execute(context =>
            {
                if (handles.IsValid)
                {
                    DrawDepth(context, frameAddress, handles, 0);
                }

                DrawTerrain(context.Recorder, frameAddress, 0, 0, 0);   // in the first prepass, so that the depth pyramid the occlusion test reads has the ground in it
            });
        });

        if (occlusion.TwoPhases)
        {
            AddPyramidPasses(graph, depth, pyramid, occlusion.Pyramid!, "Depth pyramid");
            AddCullOccluded(graph, frame, frameAddress, cull, occlusion, pyramid, cull.Views);
            AddReadCounts(graph, cull);
            graph.AddPass("Depth prepass 2", PassType.Graphics, pass =>
            {
                pass.WriteDepth(depth, clear: null);
                ReadIfValid(pass, skinnedVertices);
                handles.DeclareReads(pass);
                pass.Execute(context => DrawDepth(context, frameAddress, handles, handles.Views));
            });
        }

        if (occlusion.Pyramid is { } final)
        {
            AddPyramidPasses(graph, depth, pyramid, final, "Final depth pyramid");
        }
    }

    /// <summary>
    /// The cull pass's second phase: tests the instances the first marked as hidden against the pyramid of the depth the first phase drew, seen from this frame's camera, and lists those that are not hidden in
    /// <paramref name="targetView"/>; the instances that stay hidden are counted.
    /// </summary>
    private void AddCullOccluded(RenderGraph graph, Frame frame, ulong frameAddress, in CullHandles cull, in OcclusionPlan occlusion, ImageHandle pyramid, int targetView)
    {
        FrameAllocation cullData = frame.Allocate(sizeof(GpuCullData), 16);
        *(GpuCullData*)cullData.Memory = CompleteCullData(new GpuCullData
        {
            Ranges = cull.RangeTable,
            ViewCount = (uint)(cull.Views + 1),
            RangeCount = (uint)_ranges.Count,
            TotalCommands = _ranges.TotalCommands,
            CullEnabled = 1,
            Occlusion = 1,
            TargetView = (uint)targetView,
            OccludedCounter = (uint)DrawRanges.OccludedCounter(cull.Views + 1, _ranges.Count),
        }, occlusion with { PreviousViewProj = occlusion.ViewProj, CameraDelta = Vector3.Zero }, cull.Work, cull.Views + 1);

        BufferHandle commands = cull.Commands;
        BufferHandle counts = cull.Counts;
        BufferHandle marks = cull.Marks;
        uint groups = cull.Work.Groups;
        graph.AddPass("Cull occluded", PassType.Compute, pass =>
        {
            pass.Read(marks);
            pass.ReadWrite(counts);
            pass.ReadWrite(commands);
            pass.ReadSampled(pyramid);
            pass.Execute(context =>
            {
                var data = (GpuCullData*)cullData.Memory;
                data->Commands = context.Buffer(commands).Address;
                data->Counters = context.Buffer(counts).Address;
                data->Marks = context.Buffer(marks).Address;
                data->Pyramid = context.Image(pyramid).SampledIndex;
                context.Recorder.BindPipeline(_cull.Current.Occluded);
                context.Recorder.PushConstants(new GpuCullPush { Frame = frameAddress, Data = cullData.Address });
                context.Recorder.Dispatch(groups);
            });
        });
    }

    /// <summary>The counters of all the views, copied to the slot's host-visible buffer for the statistics (after every pass that counts).</summary>
    private static void AddReadCounts(RenderGraph graph, in CullHandles cull)
    {
        BufferHandle counts = cull.Counts;
        GpuBuffer readback = cull.Readback;
        int counterCount = cull.CounterCount;
        BufferHandle counted = graph.ImportBuffer("Draw counts readback", readback, BufferState.TransferDestination, BufferState.HostRead, output: true);
        graph.AddPass("Read draw counts", PassType.Transfer, pass =>
        {
            pass.CopyFrom(counts);
            pass.CopyTo(counted);
            pass.Execute(context => context.Recorder.CopyBuffer(context.Buffer(counts), readback, (ulong)counterCount * sizeof(uint)));
        });
    }

    /// <summary>
    /// Adds the passes that make the depth pyramid from <paramref name="depth"/>, a level each (<c>hiz.slang</c>): the first reads every depth pixel its texel covers, the others the 2 x 2 texels above. Each level
    /// is a view of the one image, which the graph transitions on its own.
    /// </summary>
    private void AddPyramidPasses(RenderGraph graph, ImageHandle depth, ImageHandle pyramid, DepthPyramid pyramidImage, string name)
    {
        for (uint level = 0; level < pyramidImage.Levels; level++)
        {
            uint mip = level;
            graph.AddPass($"{name} {mip}", PassType.Compute, pass =>
            {
                if (mip == 0)
                {
                    pass.ReadSampled(depth);
                }
                else
                {
                    pass.ReadSampled(pyramid, SubresourceRange.Mip(mip - 1));
                }

                pass.WriteStorage(pyramid, SubresourceRange.Mip(mip));
                pass.Execute(context =>
                {
                    ResolvedImage source = mip == 0 ? context.Image(depth) : context.Image(pyramid, SubresourceRange.Mip(mip - 1));
                    ResolvedImage output = context.Image(pyramid, SubresourceRange.Mip(mip));
                    context.Recorder.BindPipeline(mip == 0 ? _hiz.Current.FromDepth : _hiz.Current.Downsample);
                    context.Recorder.PushConstants(new GpuHizPush
                    {
                        Source = source.SampledIndex,
                        Output = output.StorageIndex,
                        SourceWidth = source.Width,
                        SourceHeight = source.Height,
                        Width = output.Width,
                        Height = output.Height,
                    });
                    context.Recorder.Dispatch((output.Width + 7) / 8, (output.Height + 7) / 8);
                });
            });
        }
    }

    /// <summary>This slot's buffer the counts of the cull pass are copied to, big enough for <paramref name="ranges"/> of them. A frame that used the one it replaces has finished and been read.</summary>
    private GpuBuffer DrawCountReadback(Frame frame, int slot, int ranges)
    {
        ulong needed = Math.Max(16UL, BitOperations.RoundUpToPowerOf2((uint)ranges)) * sizeof(uint);
        GpuBuffer? buffer = _drawCountReadback[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            buffer = _drawCountReadback[slot] = _device.CreateBuffer(needed, BufferUsage.TransferDestination, MemoryKind.Readback, $"Draw counts {slot}");
        }

        return buffer;
    }

    /// <summary>
    /// What a finished frame's draw statistics were: the commands the camera's view wrote are the opaque and masked draws that were seen (each is drawn in the depth prepass and in the forward pass, so counts twice, as a draw
    /// of those passes always did), the rest of its instances were culled; the commands of the shadow views are the draws into shadow maps (a local light's, once for each of its tiles); the blended draws the CPU culled and
    /// drew come with the frame. The slot's readback buffer must hold the frame's counts.
    /// </summary>
    private DrawCounts CompleteDrawCounts(int slot, in FrameCounts counts)
    {
        int survivors = 0;
        int shadowDraws = 0;
        int rescued = 0;
        int occluded = 0;
        int clusters = 0;
        long clusterTriangles = 0;
        if (counts.Ranges > 0)
        {
            int views = counts.Views + (counts.TwoPhases ? 1 : 0);
            ReadOnlySpan<uint> counters = MemoryMarshal.Cast<byte, uint>(_drawCountReadback[slot]!.ReadSpan(0, ((views * counts.Ranges) + DrawRanges.ExtraCounters) * sizeof(uint)));
            for (int view = 0; view < views; view++)
            {
                int whole = 0;
                int clustered = 0;
                for (int i = 0; i < counts.Ranges; i++)
                {
                    int written = (int)counters[(view * counts.Ranges) + i];
                    if (counts.Clustered![i])
                    {
                        clustered += written;
                    }
                    else
                    {
                        whole += written;
                    }
                }

                if (view == 0)
                {
                    survivors = whole;
                    clusters += clustered;
                }
                else if (view == counts.Views)
                {
                    // The camera's second phase: what the old depth hid wrongly.
                    rescued = whole;
                    clusters += clustered;
                }
                else
                {
                    shadowDraws += (whole + clustered) * counts.ViewWeights![view];
                }
            }

            occluded = (int)counters[DrawRanges.OccludedCounter(views, counts.Ranges)];
            clusterTriangles = counters[DrawRanges.LodTriangleCounter(views, counts.Ranges)];
        }

        return new DrawCounts((2 * (survivors + rescued + clusters)) + counts.BlendDrawn, counts.Ranged - survivors - rescued - occluded + counts.BlendCulled, shadowDraws, occluded, clusters, clusterTriangles);
    }

    /// <summary>Declares that <paramref name="pass"/> reads <paramref name="buffer"/> (the skinned vertices, the adapted exposure: what a frame may not have), when the frame has it.</summary>
    private static void ReadIfValid(PassBuilder pass, BufferHandle buffer)
    {
        if (buffer.IsValid)
        {
            pass.Read(buffer);
        }
    }

    /// <summary>Draws what the cull pass listed for <paramref name="view"/> into depth (the prepasses).</summary>
    private void DrawDepth(PassContext context, ulong frameAddress, in CullHandles cull, int view) =>
        DrawIndirect(context.Recorder, frameAddress, context.Buffer(cull.Commands), context.Buffer(cull.Counts), view, 0, _depth.Current.Opaque, _depth.Current.Mask, null, static custom => custom.Depth?.Mask);

    /// <summary>Draws what the cull pass listed for shadow view <paramref name="view"/> into a shadow map, with the view-projection at <paramref name="viewProjAddress"/>.</summary>
    private void DrawShadow(CommandRecorder recorder, ulong frameAddress, GpuBuffer commands, GpuBuffer counts, int view, ulong viewProjAddress) =>
        DrawIndirect(recorder, frameAddress, commands, counts, view, viewProjAddress, _shadow.Current.Opaque, _shadow.Current.Mask, null, static custom => custom.Shadow?.Mask);

    /// <summary>
    /// Draws what the cull pass listed for one view: for each range of commands (the instances of one bucket, with their indices in one block of the geometry pool), the pipeline the pass has for the bucket, the block's index
    /// buffer, and one indirect draw, of as many commands as the cull pass wrote (or, when the count does not come from the GPU, of the range's capacity: the commands it did not write are zeroed, so draw nothing).
    /// <paramref name="view"/> is the view's number in the cull pass (0 for the camera); a nonzero <paramref name="viewProjAddress"/> is the address of the view-projection a shadow pass draws with (its push constants are
    /// <see cref="GpuShadowPush"/>, else <see cref="GpuDrawPush"/>). <paramref name="standardOpaque"/> and <paramref name="standardMask"/> are the pass's pipelines by cull mode, <paramref name="customOpaque"/> and
    /// <paramref name="customMask"/> pick a custom shader's.
    /// </summary>
    private void DrawIndirect(
        CommandRecorder recorder,
        ulong frameAddress,
        GpuBuffer commands,
        GpuBuffer counts,
        int view,
        ulong viewProjAddress,
        Pipeline[] standardOpaque,
        Pipeline[] standardMask,
        Func<CustomPipelines, Pipeline[]?>? customOpaque,
        Func<CustomPipelines, Pipeline[]?>? customMask)
    {
        Pipeline? bound = null;
        bool boundMirrored = false;
        GpuBuffer? indices = null;
        bool countFromGpu = UseDrawIndirectCount;
        ReadOnlySpan<DrawRanges.Range> ranges = _ranges.Ranges;
        ulong commandBase = (ulong)view * _ranges.TotalCommands;
        ulong counterBase = (ulong)view * (ulong)ranges.Length;
        for (int i = 0; i < ranges.Length; i++)
        {
            ref readonly DrawRanges.Range range = ref ranges[i];
            if (range.Capacity == 0)
            {
                continue;
            }

            bool isMask = DrawBuckets.ClassOf(range.Bucket) == DrawClass.Mask;
            uint shader = DrawBuckets.CustomShaderOf(range.Bucket);
            Pipeline pipeline = PipelineOf(shader == 0 ? null : _customByNumber[(int)shader - 1], DrawBuckets.IsDoubleSided(range.Bucket), isMask ? standardMask : standardOpaque, isMask ? customMask : customOpaque);
            if (!ReferenceEquals(pipeline, bound))
            {
                recorder.BindPipeline(pipeline);
                if (viewProjAddress != 0)
                {
                    recorder.PushConstants(new GpuShadowPush { Frame = frameAddress, ViewProj = viewProjAddress });
                }

                bound = pipeline;
                boundMirrored = false;
            }

            FaceMirrored(recorder, DrawBuckets.IsMirrored(range.Bucket), ref boundMirrored);

            if (!ReferenceEquals(range.Indices, indices))
            {
                indices = range.Indices;
                recorder.BindIndexBuffer(indices);
            }

            ulong offset = (commandBase + range.FirstCommand) * DrawIndexedIndirectCommand.Size;
            if (viewProjAddress == 0)
            {
                // Each range's own: the debug view of the clusters finds a draw's command from its number in this indirect draw.
                recorder.PushConstants(new GpuDrawPush { Frame = frameAddress, Commands = commands.Address + offset });
            }

            if (countFromGpu)
            {
                recorder.DrawIndexedIndirectCount(commands, offset, counts, (counterBase + (ulong)i) * sizeof(uint), range.Capacity);
            }
            else
            {
                recorder.DrawIndexedIndirect(commands, offset, range.Capacity);
            }
        }
    }

    /// <summary>Draws <paramref name="draws"/> with the pipeline of their cull mode: <paramref name="standard"/>'s, or, for a draw whose material has a custom shader that is built, the one <paramref name="custom"/> picks from its pipelines (null when the pass has none for it).</summary>
    private static void DrawAll(CommandRecorder recorder, Pipeline[] standard, List<Draw> draws, ulong frameAddress, Func<CustomPipelines, Pipeline[]?>? custom = null)
    {
        Pipeline? bound = null;
        bool boundMirrored = false;
        GpuBuffer? indices = null;
        foreach (Draw draw in draws)
        {
            Pipeline pipeline = PipelineOf(draw.Custom, draw.DoubleSided, standard, custom);
            if (!ReferenceEquals(pipeline, bound))
            {
                recorder.BindPipeline(pipeline);
                recorder.PushConstants(new GpuDrawPush { Frame = frameAddress });
                bound = pipeline;
                boundMirrored = false;
            }

            FaceMirrored(recorder, draw.Mirrored, ref boundMirrored);

            // The indices of every model are in the geometry pool: one bind, again only when a draw is in another block of it.
            if (!ReferenceEquals(draw.Indices, indices))
            {
                indices = draw.Indices;
                recorder.BindIndexBuffer(indices);
            }

            // The first instance is the draw's instance record (the vertex shader reads it).
            recorder.DrawIndexed(draw.IndexCount, 1, draw.FirstIndex, 0, draw.Instance);
        }
    }

    /// <summary>Turns the front face over between draws that are mirrored and draws that are not (every pipeline is made for those that are not).</summary>
    private static void FaceMirrored(CommandRecorder recorder, bool mirrored, ref bool bound)
    {
        if (mirrored != bound)
        {
            recorder.SetFrontFace(mirrored ? FrontFace.Clockwise : FrontFace.CounterClockwise);
            bound = mirrored;
        }
    }

    private static Pipeline PipelineOf(CustomPipelines? shader, bool doubleSided, Pipeline[] standard, Func<CustomPipelines, Pipeline[]?>? custom) =>
        ((shader is not null ? custom?.Invoke(shader) : null) ?? standard)[doubleSided ? 1 : 0];
}
