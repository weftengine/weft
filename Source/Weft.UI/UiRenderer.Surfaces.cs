using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Rendering.Graph;

namespace Weft.UI;

// Contexts drawn into textures of their own, with mip levels, for the panels in the world. RmlUi says of every update that something may have changed, so what it asks to draw is compared with what the
// texture holds, and the passes are added only when that differs.
public sealed unsafe partial class UiRenderer
{
    private readonly List<Surface> _surfaces = [];

    /// <summary>A picture of one context: the image with its mips, the buffers its geometry goes through and what was drawn into it.</summary>
    internal sealed class Surface : IDisposable
    {
        private readonly UiRenderer _owner;

        internal Surface(UiRenderer owner, int width, int height)
        {
            _owner = owner;
            Width = width;
            Height = height;
            MipLevels = (uint)BitOperations.Log2((uint)Math.Max(width, height)) + 1;
            Image = owner._device.CreateImage(new ImageDescription(LayerFormat, (uint)width, (uint)height, ImageUsage.ColorAttachment | ImageUsage.Sampled, MipLevels: MipLevels), "UI panel");
            SampledIndex = owner._device.Bindless.AddSampledImage(Image);
            Buffers = new FrameBuffers(owner._framesInFlight);
        }

        public int Width { get; }

        public int Height { get; }

        public uint MipLevels { get; }

        public GpuImage Image { get; }

        public uint SampledIndex { get; }

        internal FrameBuffers Buffers { get; }

        /// <summary>What the image holds; null until it was drawn.</summary>
        internal object[]? Drawn { get; set; }

        /// <summary>How many times it was drawn, for tests.</summary>
        public int Draws { get; internal set; }

        public bool Disposed { get; private set; }

        public void Dispose()
        {
            if (Disposed)
            {
                return;
            }

            Disposed = true;
            _owner._device.Bindless.RemoveSampledImage(SampledIndex);
            Image.Dispose();
            Buffers.Dispose();
        }
    }

    internal Surface CreateSurface(int width, int height)
    {
        var surface = new Surface(this, width, height);
        _surfaces.Add(surface);
        return surface;
    }

    /// <summary>Whether this renderer made the surface and has not let it go.</summary>
    internal bool Owns(Surface surface) => _surfaces.Contains(surface);

    /// <summary>Frees a surface now, for one that no frame can still sample.</summary>
    internal void Release(Surface surface)
    {
        if (_surfaces.Remove(surface))
        {
            _device.WaitIdle();
            surface.Dispose();
        }
    }

    /// <summary>Frees a surface when the frames that may sample it are done.</summary>
    internal void Retire(Surface surface, Frame frame)
    {
        _surfaces.Remove(surface);
        frame.Defer(surface);
    }

    /// <summary>
    /// Brings <paramref name="surface"/> up to date with what <paramref name="render"/> draws and gives its image of this frame's graph.
    /// </summary>
    internal ImageHandle DrawSurface(RenderGraph graph, Frame frame, Surface surface, Action render)
    {
        BeginWork(frame);
        Collect(surface.Width, surface.Height, render);
        object[] now = [.. _ops.SelectMany(Signature)];
        bool changed = surface.Drawn is not { } drawn || !drawn.AsSpan().SequenceEqual(now);
        ImageHandle image = graph.ImportImage("UI panel", surface.Image, surface.Drawn is null ? ImageState.Undefined : ImageState.ShaderRead, ImageState.ShaderRead, output: true,
            sampledIndex: surface.SampledIndex);
        if (!changed)
        {
            return image;
        }

        surface.Drawn = now;
        surface.Draws++;

        // RmlUi's passes expect a target of one level: they draw into one of the graph's own, which is copied into the first level, and each further level is half of the one before.
        ImageHandle flat = graph.CreateImage("UI panel flat", new ImageDescription(LayerFormat, (uint)surface.Width, (uint)surface.Height, ImageUsage.ColorAttachment | ImageUsage.Sampled));
        graph.AddPass("UI panel clear", PassType.Graphics, pass =>
        {
            pass.WriteColor(flat, Vector4.Zero);
            pass.NoCull();
        });
        if (_ops.Count > 0)
        {
            _ = Emit(graph, flat, frame, surface.Buffers, surface.Width, surface.Height);
        }

        for (uint level = 0; level < surface.MipLevels; level++)
        {
            AddCopy(graph, image, level, level == 0 ? flat : image, level == 0 ? null : SubresourceRange.Mip(level - 1), surface);
        }

        return image;
    }

    private void AddCopy(RenderGraph graph, ImageHandle target, uint level, ImageHandle source, SubresourceRange? sourceRange, Surface surface)
    {
        var size = new Vector2(Math.Max(1, surface.Width >> (int)level), Math.Max(1, surface.Height >> (int)level));
        graph.AddPass("UI panel level", PassType.Graphics, pass =>
        {
            pass.ReadSampled(source, sourceRange);
            pass.WriteColor(target, Vector4.Zero, SubresourceRange.Mip(level)); // cleared, not loaded: all of the level is drawn over
            pass.NoCull();
            pass.Execute(context =>
            {
                ResolvedImage from = sourceRange is { } range ? context.Image(source, range) : context.Image(source);
                CommandRecorder recorder = context.Recorder;
                recorder.BindPipeline(PipelinesFor(LayerFormat).Replace(LayerFormat));
                recorder.SetScissor(0, 0, (uint)size.X, (uint)size.Y);
                recorder.PushConstants(new FxPush { Source = from.SampledIndex, Sampler = _samplerIndex, Mode = 4, Viewport = size });
                recorder.Draw(3, 1, 0, 0);
            });
        });
    }

    /// <summary>What of an operation decides the picture, as values that compare: a composite's filters are a new array every time.</summary>
    private static IEnumerable<object> Signature(Op op)
    {
        if (op is CompositeOp composite)
        {
            yield return composite with { Filters = [] };
            foreach (UiFilter filter in composite.Filters)
            {
                yield return filter;
            }
        }
        else
        {
            yield return op;
        }
    }

    private void DisposeSurfaces()
    {
        foreach (Surface surface in _surfaces)
        {
            surface.Dispose();
        }

        _surfaces.Clear();
    }
}
