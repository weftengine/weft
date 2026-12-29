using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Rendering.Graph;
using Weft.Graphics.Shaders;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The debug views' share of <see cref="SceneRenderer"/> (Docs/engine/graphics/debug-views.md): the pass that draws the edges of the triangles or counts the surfaces, the boxes around the meshes, and the culling that stays where
/// it was. The views of light and of surfaces are the forward pass's (<c>forward_common.slang</c>).
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    /// <summary>What a view of data is drawn over, where there is nothing: values of the display, like the view.</summary>
    private static readonly Vector3 s_dataBackground = new(0.09f, 0.1f, 0.12f);

    private static readonly uint s_boundsColor = DebugColor.FromVector(new Vector4(1f, 0.8f, 0.2f, 0.9f));
    private static readonly uint s_frozenColor = DebugColor.FromVector(new Vector4(0.2f, 0.9f, 1f, 1f));

    /// <summary>How far the lines of a frozen view volume (which has no end) go, in metres.</summary>
    private const float FrozenViewLength = 200f;

    /// <summary>The pipelines of the views of geometry: by cull mode (0 culls back faces, 1 does not) where that matters.</summary>
    private sealed record GeometryViewPipelines(Pipeline Edges, Pipeline EdgesOverPicture, Pipeline[] Count);

    private sealed record TerrainViewPipelines(Pipeline Edges, Pipeline EdgesOverPicture, Pipeline Count);

    private readonly OnDemandPipelines<GeometryViewPipelines> _geometryViewPipelines = new("Debug views: the shader did not build, the wireframe and the overdraw are not drawn");
    private readonly OnDemandPipelines<TerrainViewPipelines> _terrainViewPipelines = new("Debug views: the terrain's shader did not build, its wireframe and overdraw are not drawn");

    /// <summary>Where the camera was when the culling was frozen (<see cref="DebugViewOptions.FreezeCulling"/>), and what it saw; null while it follows the camera.</summary>
    private FrozenView? _frozenView;

    /// <summary>A camera's view volume: its planes and the four corners of its picture (directions of a depth of 1), relative to its position.</summary>
    private sealed record FrozenView(Double3 Position, Frustum Frustum, Vector3[] Corners, float Near)
    {
        /// <summary>The place of the frozen camera relative to one at <paramref name="camera"/>.</summary>
        public Vector3 EyeFrom(Double3 camera) => Position.RelativeTo(camera);
    }

    /// <summary>What the clusters of the meshes are chosen by: <see cref="ClusterLodMath.Parameters"/>, and the place they are seen from, relative to the camera.</summary>
    private readonly record struct LodChoice(Vector4 Parameters, Vector3 Eye);

    /// <summary>The volume the frame's draws are tested against, relative to the camera: <paramref name="live"/>, the camera's own, or the one it had when the culling was frozen.</summary>
    private Frustum CullFrustum(RenderSettings settings, Camera camera, in Frustum live, Vector3 right, Vector3 up, Vector3 forward, float aspect)
    {
        if (!settings.DebugOptions.FreezeCulling)
        {
            _frozenView = null;
            return live;
        }

        if (_frozenView is null)
        {
            float tanY = MathF.Tan(camera.VerticalFov * 0.5f);
            Vector3 x = right * (tanY * aspect);
            Vector3 y = up * tanY;
            _frozenView = new FrozenView(camera.Position, live, [forward - x - y, forward + x - y, forward + x + y, forward - x + y], camera.Near);
        }

        // A plane holds n.p + d for places relative to the frozen camera; relative to this one they are further by its place.
        return _frozenView.Frustum.Offset(-_frozenView.EyeFrom(camera.Position));
    }

    private bool EnsureGeometryViewPipelines() => _device.SupportsEdges && _geometryViewPipelines.TryEnsure(() => new ReloadablePipelines<GeometryViewPipelines>(_shaders, "Debug view pipelines", ["shaders://view_modes.slang"], scope =>
    {
        CompiledShader shader = _shaders.Load("shaders://view_modes.slang", backend: _device.ShaderBackend);
        Pipeline Make(string vertex, string name, CullMode cull, bool depthTest, bool edges, BlendMode blend) => scope.Add(_device.CreateGraphicsPipeline(
            new GraphicsPipelineDescription(shader.Code(vertex), shader.Code("viewFs"), [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: cull, DepthTest: depthTest, Blend: blend, Edges: edges), name));
        return new GeometryViewPipelines(
            Make("wireVs", "Wireframe", CullMode.None, depthTest: false, edges: true, BlendMode.Alpha),
            Make("wireVs", "Wireframe over the picture", CullMode.None, depthTest: true, edges: true, BlendMode.Alpha),
            [
                Make("overdrawVs", "Overdraw", CullMode.Back, depthTest: false, edges: false, BlendMode.Additive),
                Make("overdrawVs", "Overdraw (double sided)", CullMode.None, depthTest: false, edges: false, BlendMode.Additive),
            ]);
    }));

    private bool EnsureTerrainViewPipelines() => _device.SupportsEdges && _terrainViewPipelines.TryEnsure(() => new ReloadablePipelines<TerrainViewPipelines>(_shaders, "Debug view pipelines (terrain)", ["shaders://terrain.slang"], scope =>
    {
        CompiledShader shader = _shaders.Load("shaders://terrain.slang", backend: _device.ShaderBackend);
        Pipeline Make(string name, CullMode cull, bool depthTest, bool edges, BlendMode blend) => scope.Add(_device.CreateGraphicsPipeline(
            new GraphicsPipelineDescription(shader.Code("terrainViewVs"), shader.Code("terrainViewFs"), [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: cull, DepthTest: depthTest, Blend: blend, Edges: edges), name));
        return new TerrainViewPipelines(
            Make("Terrain wireframe", CullMode.None, depthTest: false, edges: true, BlendMode.Alpha),
            Make("Terrain wireframe over the picture", CullMode.None, depthTest: true, edges: true, BlendMode.Alpha),
            Make("Terrain overdraw", CullMode.Back, depthTest: false, edges: false, BlendMode.Additive));
    }));

    /// <summary>
    /// The pass of <see cref="DebugView.Wireframe"/>, <see cref="DebugView.ShadedWireframe"/> and <see cref="DebugView.Overdraw"/>: what the cull pass listed for the camera, the ground and the blended meshes, drawn into
    /// <paramref name="target"/> as edges, or so that every surface adds a little.
    /// </summary>
    private void AddGeometryView(RenderGraph graph, DebugView view, ulong frameAddress, ImageHandle depth, ImageHandle target, CullHandles cull, bool twoPhases, BufferHandle skinnedVertices)
    {
        if (!EnsureGeometryViewPipelines())
        {
            return;
        }

        bool terrain = _terrainPlan is not null && EnsureTerrainViewPipelines();
        graph.AddPass("Geometry view", PassType.Graphics, pass =>
        {
            pass.ReadDepth(depth);
            pass.WriteColor(target);
            ReadIfValid(pass, skinnedVertices);
            cull.DeclareReads(pass);
            pass.Execute(context =>
            {
                CommandRecorder recorder = context.Recorder;
                GeometryViewPipelines pipelines = _geometryViewPipelines.Current;
                Pipeline edges = view == DebugView.ShadedWireframe ? pipelines.EdgesOverPicture : pipelines.Edges;
                Pipeline[] bySides = view == DebugView.Overdraw ? pipelines.Count : [edges, edges];
                if (cull.IsValid)
                {
                    DrawIndirect(recorder, frameAddress, context.Buffer(cull.Commands), context.Buffer(cull.Counts), 0, 0, bySides, bySides, null, null);
                    if (twoPhases)
                    {
                        DrawIndirect(recorder, frameAddress, context.Buffer(cull.Commands), context.Buffer(cull.Counts), cull.Views, 0, bySides, bySides, null, null);
                    }
                }

                if (terrain)
                {
                    TerrainViewPipelines ground = _terrainViewPipelines.Current;
                    DrawTerrain(recorder, frameAddress, 2, 0, 0, view switch { DebugView.Overdraw => ground.Count, DebugView.ShadedWireframe => ground.EdgesOverPicture, _ => ground.Edges });
                }

                DrawAll(recorder, bySides, _blendDraws, frameAddress);
            });
        });
    }

    /// <summary>The boxes around the frame's <paramref name="instances"/> meshes (<see cref="DebugViewOptions.ShowBounds"/>), and the view volume the culling is frozen at, over the picture in <paramref name="color"/>.</summary>
    private void AddCullingLines(RenderGraph graph, Frame frame, RenderSettings settings, Double3 camera, ulong frameAddress, int instances, ImageHandle depth, ImageHandle color)
    {
        bool boxes = settings.DebugOptions.ShowBounds && instances > 0;
        ulong frozen = 0;
        int frozenLines = 0;
        if (_frozenView is { } view)
        {
            // Four edges from the near plane outwards, the near rectangle and the one where the lines end.
            Vector3 eye = view.EyeFrom(camera);
            var lines = new List<(Vector3 From, Vector3 To)>(12);
            for (int i = 0; i < 4; i++)
            {
                Vector3 corner = view.Corners[i];
                Vector3 next = view.Corners[(i + 1) % 4];
                lines.Add((eye + (corner * view.Near), eye + (corner * FrozenViewLength)));
                lines.Add((eye + (corner * view.Near), eye + (next * view.Near)));
                lines.Add((eye + (corner * FrozenViewLength), eye + (next * FrozenViewLength)));
            }

            frozenLines = lines.Count;
            FrameAllocation memory = frame.Allocate(frozenLines * 2 * sizeof(Vector4), 16);
            var written = (Vector4*)memory.Memory;
            for (int i = 0; i < frozenLines; i++)
            {
                written[i * 2] = new Vector4(lines[i].From, BitConverter.UInt32BitsToSingle(s_frozenColor));
                written[(i * 2) + 1] = new Vector4(lines[i].To, 0f);
            }

            frozen = memory.Address;
        }

        if (!boxes && frozenLines == 0)
        {
            return;
        }

        graph.AddPass("Culling lines", PassType.Graphics, pass =>
        {
            pass.ReadDepth(depth);
            pass.WriteColor(color);
            pass.Execute(context =>
            {
                CommandRecorder recorder = context.Recorder;
                DebugPipelines pipelines = _debugPipelines.Current;
                if (frozenLines > 0)
                {
                    recorder.BindPipeline(pipelines.Lines);
                    recorder.PushConstants(new GpuDebugPush { Frame = frameAddress, Data = frozen, Thickness = settings.DebugLineWidth, Alpha = 1f });
                    recorder.Draw((uint)frozenLines * 6);
                }

                if (boxes)
                {
                    recorder.BindPipeline(pipelines.Bounds);
                    recorder.PushConstants(new GpuDebugPush { Frame = frameAddress, Thickness = 1f, Alpha = 1f, Color = s_boundsColor });
                    recorder.Draw(12 * 6, (uint)instances);
                }
            });
        });
    }
}
