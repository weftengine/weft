using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

[StructLayout(LayoutKind.Sequential)]
internal struct GpuPanelPush
{
    public ulong Frame;
    public uint Picture;
    public uint Sampler;
    public Vector4 Center;
    public Vector4 Right;
    public Vector4 Up;
    public uint Depth;
    public uint Flags;
}

/// <summary>
/// The panels' share of <see cref="SceneRenderer"/> (Docs/engine/graphics/panels.md): those with a brightness are drawn into the HDR picture after the anti-aliasing, among the particles by distance; the others
/// over the finished image.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private const uint PanelInScene = 1;
    private const uint PanelOnTop = 2;

    private readonly OnDemandPipelines<PanelPipelines> _panelPipelines = new("Panels: the panel shader did not build, panels in the world are not drawn");
    private readonly List<ScenePanel> _scenePanels = [];
    private GpuSampler? _panelSampler;
    private uint _panelSamplerIndex;

    /// <summary>The panels drawn in the last frame, for tests.</summary>
    internal int LastPanelsDrawn { get; private set; }

    private sealed class PanelPipelines(GraphicsDevice device, PipelineScope scope, CompiledShader shader)
    {
        private readonly Dictionary<PixelFormat, Pipeline> _pipelines = [];

        public Pipeline For(PixelFormat format)
        {
            if (!_pipelines.TryGetValue(format, out Pipeline? pipeline))
            {
                pipeline = scope.Add(device.CreateGraphicsPipeline(
                    new GraphicsPipelineDescription(shader.Code("panelVs"), shader.Code("panelFs"), [format], CullMode: CullMode.None, Blend: BlendMode.Premultiplied), $"Panels {format}"));
                _pipelines[format] = pipeline;
            }

            return pipeline;
        }
    }

    /// <summary>The panels of a frame that are seen, each with what its quad needs, far to near: those in the scene and those over the image.</summary>
    private sealed class PanelDraws
    {
        public List<(ImageHandle Picture, double DistanceSquared, GpuPanelPush Push)> Scene { get; } = [];

        public List<(ImageHandle Picture, double DistanceSquared, GpuPanelPush Push)> Over { get; } = [];

        public void DeclareReads(PassBuilder pass, bool inScene)
        {
            foreach ((ImageHandle picture, _, _) in inScene ? Scene : Over)
            {
                pass.ReadSampled(picture);
            }
        }

        /// <summary>Draws the scene's panels from <paramref name="next"/> on that are at least <paramref name="distanceSquared"/> away; true when it drew one.</summary>
        public bool Draw(PassContext context, SceneRenderer renderer, ulong frameAddress, uint depth, ref int next, double distanceSquared)
        {
            bool any = false;
            while (next < Scene.Count && Scene[next].DistanceSquared >= distanceSquared)
            {
                renderer.DrawPanel(context, PixelFormat.R16G16B16A16Sfloat, Scene[next].Picture, Scene[next].Push, frameAddress, depth);
                any = true;
                next++;
            }

            return any;
        }
    }

    private void DrawPanel(PassContext context, PixelFormat format, ImageHandle picture, GpuPanelPush push, ulong frameAddress, uint depth)
    {
        CommandRecorder recorder = context.Recorder;
        recorder.BindPipeline(_panelPipelines.Current.For(format));
        recorder.PushConstants(push with { Frame = frameAddress, Depth = depth, Picture = context.Image(picture).SampledIndex });
        recorder.Draw(6);
    }

    /// <summary>What the source has of panels, with their pictures brought up to date; null when nothing of them is seen.</summary>
    private PanelDraws? PlanPanels(RenderGraph graph, Frame frame, Camera camera, uint width, uint height, bool drawn)
    {
        LastPanelsDrawn = 0;
        _scenePanels.Clear();
        if (_gather.Panels is not { } source)
        {
            return null;
        }

        source.Prepare(graph, frame, camera, width, height, _scenePanels);
        if (!drawn || _scenePanels.Count == 0 || !_panelPipelines.TryEnsure(() => new ReloadablePipelines<PanelPipelines>(_shaders, "Panel pipelines", ["shaders://panels.slang"], scope =>
                new PanelPipelines(_device, scope, _shaders.Load("shaders://panels.slang", backend: _device.ShaderBackend)))))
        {
            return null;
        }

        if (_panelSampler is null)
        {
            _panelSampler = _device.CreateSampler(new SamplerDescription(AddressMode: AddressMode.ClampToEdge, MaxAnisotropy: 8f), "Panel sampler");
            _panelSamplerIndex = _device.Bindless.AddSampler(_panelSampler);
        }

        var draws = new PanelDraws();
        Vector3 forward = camera.Forward;
        Vector3 cameraRight = camera.Right;
        foreach (ScenePanel panel in _scenePanels)
        {
            Vector3 center = panel.Position.RelativeTo(camera.Position);
            float radius = panel.Size.Length() * 0.5f;
            if (Vector3.Dot(center, forward) < -radius)
            {
                continue; // behind the camera
            }

            (Vector3 right, Vector3 up, Vector3 normal) = ScenePanelAxes.Of(panel.Facing, panel.Rotation, -center, forward, cameraRight);
            if (Vector3.Dot(normal, center) > 0f)
            {
                if (!panel.TwoSided)
                {
                    continue;
                }

                right = -right; // seen from behind, the picture is turned back so that it reads
            }

            var push = new GpuPanelPush
            {
                Sampler = _panelSamplerIndex,
                Center = new Vector4(center, panel.Luminance),
                Right = new Vector4(right * (panel.Size.X * 0.5f), 0f),
                Up = new Vector4(up * (panel.Size.Y * 0.5f), 0f),
                Flags = (panel.Luminance > 0f ? PanelInScene : 0u) | (panel.OnTop ? PanelOnTop : 0u),
            };
            (panel.Luminance > 0f ? draws.Scene : draws.Over).Add((panel.Picture, center.LengthSquared(), push));
        }

        static int FarFirst((ImageHandle, double DistanceSquared, GpuPanelPush) a, (ImageHandle, double DistanceSquared, GpuPanelPush) b) => b.DistanceSquared.CompareTo(a.DistanceSquared);
        draws.Scene.Sort(FarFirst);
        draws.Over.Sort(FarFirst);
        LastPanelsDrawn = draws.Scene.Count + draws.Over.Count;
        return LastPanelsDrawn > 0 ? draws : null;
    }

    /// <summary>"Panels": the scene's panels when there is no particle pass to draw them in, or the ones over the finished image.</summary>
    private void AddPanelPass(RenderGraph graph, PanelDraws panels, bool inScene, ImageHandle depth, ImageHandle target, PixelFormat format, ulong frameAddress)
    {
        List<(ImageHandle Picture, double DistanceSquared, GpuPanelPush Push)> list = inScene ? panels.Scene : panels.Over;
        if (list.Count == 0)
        {
            return;
        }

        graph.AddPass(inScene ? "Panels" : "Panels over the image", PassType.Graphics, pass =>
        {
            pass.ReadSampled(depth);
            pass.WriteColor(target);
            panels.DeclareReads(pass, inScene);
            pass.Execute(context =>
            {
                uint depthIndex = context.Image(depth).SampledIndex;
                foreach ((ImageHandle picture, _, GpuPanelPush push) in list)
                {
                    DrawPanel(context, format, picture, push, frameAddress, depthIndex);
                }
            });
        });
    }

    private void DisposePanels()
    {
        if (_panelSampler is not null)
        {
            _device.Bindless.RemoveSampler(_panelSamplerIndex);
            _panelSampler.Dispose();
            _panelSampler = null;
        }
    }
}
