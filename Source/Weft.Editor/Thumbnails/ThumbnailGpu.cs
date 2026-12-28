using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Materials;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Graphics;
using Weft.Rendering;
using Weft.Rendering.Shaders;

namespace Weft.Editor.Thumbnails;

/// <summary>A thumbnail's image and its place in the bindless heap. <see cref="Dispose"/> frees both at once, so it is called only when no frame in flight samples the image.</summary>
public sealed class GpuThumbnail : IThumbnailTexture
{
    private readonly GraphicsDevice _device;
    private bool _disposed;

    internal GpuThumbnail(GraphicsDevice device, GpuImage image, uint index)
    {
        _device = device;
        Image = image;
        Index = index;
    }

    /// <summary>The image, in <see cref="ImageState.ShaderRead"/> from the moment the frame that made it has finished.</summary>
    public GpuImage Image { get; }

    /// <inheritdoc/>
    public uint Index { get; }

    /// <inheritdoc/>
    public int Width => (int)Image.Width;

    /// <inheritdoc/>
    public int Height => (int)Image.Height;

    /// <inheritdoc/>
    public long Bytes => (long)Image.Width * Image.Height * 4;

    /// <summary>Frees the image and its slot. A second call does nothing.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _device.Bindless.RemoveSampledImage(Index);
        Image.Dispose();
    }
}

/// <summary>
/// The GPU side of thumbnails: draws models into small images with <b>its own</b> <see cref="SceneRenderer"/> and its own headless frame loop, and uploads the pixels of images, so that it never touches the viewport's
/// renderer, its per-frame buffers or its frames (a <see cref="SceneRenderer"/> keeps one set of buffers per frame in flight and records one view per frame; the thumbnails are many views a frame).
/// <para>
/// <b>Who owns what.</b> The editor makes one of these per device (<see cref="ThumbnailGpuSource"/>) and disposes it <i>after</i> every project's <see cref="ThumbnailService"/> (which frees the textures this made) and
/// <i>before</i> the device. Each thumbnail it returns is a <see cref="GpuThumbnail"/> owned by the caller. The models it draws are its own (<see cref="GpuModel"/>s it makes from the data it is given, not the
/// models of the session's <see cref="ModelLibrary"/>), so a session that is replaced or a viewport renderer that is disposed does not touch them.
/// </para>
/// <para>
/// <b>Frames.</b> Each thumbnail is one frame of the private loop, submitted at once to the device's queue: it runs before the editor's own frame of the same iteration (same queue, in order), and the image is in
/// <see cref="ImageState.ShaderRead"/> when it is done, so the editor's frame can sample it. Uploads copy from a staging buffer that the frame frees when it has finished (<see cref="Frame.Defer"/>). A model that
/// was drawn is kept until its frame is finished and then freed with a few others: the device is waited for once (a stall of the whole queue), and every finished model is freed after that wait, so a burst of
/// thumbnails costs one wait for a batch of models and not one each; <see cref="WaitIdle"/> frees all that are left.
/// </para>
/// <para>
/// <b>Failures.</b> A call that throws leaves the loop usable unless it broke the frame it was recording: then <see cref="IsUsable"/> is false for good and the service stops asking. There is no device-lost event in
/// the graphics layer: a lost device shows as exceptions from the calls, which end up here.
/// </para>
/// </summary>
public sealed class ThumbnailGpu : IThumbnailGpu, IDisposable
{
    /// <summary>The side of a rendered thumbnail, in pixels.</summary>
    public const int DefaultSize = 128;

    private static readonly Vector3 s_sunDirection = Vector3.Normalize(new Vector3(-0.35f, 0.75f, 0.55f));

    private readonly GraphicsDevice _device;
    private readonly ShaderLibrary _shaders;
    private readonly FrameLoop _loop;
    private readonly List<(RenderScene Scene, GpuMaterialResource? Material, ulong Frame)> _drawn = [];
    private readonly List<LiveModel> _live = [];
    private SceneRenderer? _renderer;
    private bool _broken;
    private bool _disposed;

    /// <summary>A renderer of thumbnails <paramref name="size"/> pixels on a side. It makes its frame loop now and its <see cref="SceneRenderer"/> when the first model is drawn (an editor that only shows images never pays for it).</summary>
    /// <param name="device">The device; it outlives this.</param>
    /// <param name="shaders">The shader library the viewport's renderer uses too (shaders are compiled once).</param>
    /// <param name="size">The width and height of a rendered thumbnail.</param>
    public ThumbnailGpu(GraphicsDevice device, ShaderLibrary shaders, int size = DefaultSize)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(shaders);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 16);
        _device = device;
        _shaders = shaders;
        Size = size;
        _loop = device.CreateFrameLoop(null, framesInFlight: 3);
    }

    /// <summary>The side of a rendered thumbnail, in pixels.</summary>
    public int Size { get; }

    /// <summary>The models that were drawn and are not freed yet (for tests: it stays small however many thumbnails are drawn, and is 0 after <see cref="WaitIdle"/>).</summary>
    internal int RetainedModels => _drawn.Count;

    /// <summary>Called with the scene once its material is made and before the frame is recorded; a test makes it throw to see what a picture that fails leaves behind.</summary>
    internal Action<RenderScene>? BeforeDrawing { get; set; }

    /// <summary>How many custom material shaders the renderer holds for materials that are alive (tests: a picture that failed must not leave one behind).</summary>
    internal int HeldShaders => _renderer?.CustomShaderCount ?? 0;

    /// <inheritdoc/>
    public bool IsUsable => !_broken && !_disposed;

    /// <inheritdoc/>
    public IThumbnailTexture Upload(ThumbnailBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ThrowIfUnusable();
        GpuImage image = _device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, (uint)bitmap.Width, (uint)bitmap.Height, ImageUsage.Sampled | ImageUsage.TransferDestination), "Thumbnail");
        uint index = 0;
        GpuBuffer? staging = null;
        bool deferred = false;
        bool submitted = false;
        try
        {
            index = _device.Bindless.AddSampledImage(image);
            staging = _device.CreateBuffer((ulong)bitmap.Rgba.Length, BufferUsage.TransferSource, MemoryKind.Upload, "Thumbnail staging");
            staging.Write(bitmap.Rgba);
            Frame frame = BeginFrame();
            try
            {
                CommandRecorder recorder = frame.Recorder;
                recorder.Barrier(ImageBarrier.For(image, ImageState.Undefined, ImageState.TransferDestination));
                recorder.CopyBufferToImage(staging, image, [new ImageRegion(0, 0, 0, (uint)bitmap.Width, (uint)bitmap.Height)]);
                recorder.Barrier(ImageBarrier.For(image, ImageState.TransferDestination, ImageState.ShaderRead));
                frame.Defer(staging); // the frame frees it when the GPU has finished the copy
                deferred = true;
            }
            catch
            {
                Abandon(frame);
                throw;
            }

            Submit(frame);
            submitted = true;
            return new GpuThumbnail(_device, image, index);
        }
        catch
        {
            if (!submitted)
            {
                Release(image, index, deferred ? null : staging);
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public IThumbnailTexture Render(ModelData model, MaterialShader? shader = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ThrowIfUnusable();
        FreeFinished();
        SceneRenderer renderer = Renderer;
        GpuImage image = _device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, (uint)Size, (uint)Size, ImageUsage.ColorAttachment | ImageUsage.Sampled), "Thumbnail");
        uint index = 0;
        RenderScene? scene = null;
        GpuMaterialResource? materialOverride = null;
        bool submitted = false;
        try
        {
            index = _device.Bindless.AddSampledImage(image);
            scene = renderer.CreateScene(model);
            if (shader is not null && model.Materials.Count > 0)
            {
                // The picture is made once and kept, so the shader's pipelines are waited for: a thumbnail drawn before they are built would show the material without its shader for good.
                materialOverride = renderer.CreateMaterial(model.Materials[0], model.Textures, shader, waitForShader: true);
                scene.MaterialOverride = materialOverride;
            }
            BeforeDrawing?.Invoke(scene);
            ulong number = Draw(renderer, scene, ThumbnailFraming.For(model, scene.BoundsMin, scene.BoundsMax), image, index);
            submitted = true;
            _drawn.Add((scene, materialOverride, number)); // freed a few calls from now (FreeFinished), by WaitIdle or by Dispose: the frame that drew it may still be running
            return new GpuThumbnail(_device, image, index);
        }
        catch
        {
            if (!submitted)
            {
                materialOverride?.Dispose();   // nothing was submitted, so nothing draws with it: its buffer, its textures and its hold on the shader go
                scene?.Dispose();
                Release(image, index, null);
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public ILiveModel Open(ModelData model)
    {
        ArgumentNullException.ThrowIfNull(model);
        ThrowIfUnusable();
        FreeFinished();
        var live = new LiveModel(this, model);
        _live.Add(live);
        return live;
    }

    // What is drawn is kept: every texture in full.
    private SceneRenderer Renderer => _renderer ??= new SceneRenderer(_device, _shaders, framesInFlight: _loop.FramesInFlight) { TextureStreaming = false };

    /// <summary>One frame of the loop, with the scene drawn into the image. Returns the frame's number.</summary>
    private ulong Draw(SceneRenderer renderer, RenderScene scene, in ThumbnailView view, GpuImage image, uint index)
    {
        // The scene's own lights and sun are left out: every thumbnail is lit the same way, by a key light from above and in front, and a soft sky.
        scene.Lights.Clear();
        scene.SunDirection = s_sunDirection;
        scene.SunColor = new Vector3(3f, 2.95f, 2.85f);
        scene.AmbientSky = new Vector3(0.45f, 0.5f, 0.6f);
        scene.AmbientGround = new Vector3(0.18f, 0.16f, 0.15f);

        Frame frame = BeginFrame();
        try
        {
            renderer.Render(frame, scene, view.ToCamera(), RenderTarget.Texture(image, index), _settings);
        }
        catch
        {
            Abandon(frame);
            throw;
        }

        ulong number = frame.Number;
        Submit(frame);
        return number;
    }

    /// <summary>
    /// A model that stays, and the few images it is drawn into in turn. The editor's frame that shows a picture is submitted after the next one was drawn, so an image is drawn into again only when a frame of the loop that was
    /// submitted after that editor's frame is finished: one image more than the loop has frames in flight, and the one that is shown.
    /// </summary>
    private sealed class LiveModel : ILiveModel
    {
        private readonly ThumbnailGpu _gpu;
        private readonly RenderScene _scene;
        private readonly (GpuImage Image, uint Index)[] _pictures;
        private int _last;
        private ulong _frame;
        private bool _disposed;

        public LiveModel(ThumbnailGpu gpu, ModelData model)
        {
            _gpu = gpu;
            _pictures = new (GpuImage, uint)[gpu._loop.FramesInFlight + 2];
            _scene = gpu.Renderer.CreateScene(model);
        }

        public uint Picture { get; private set; }

        public void Draw(ReadOnlyMemory<Matrix4x4> joints, in ThumbnailView view)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _gpu.ThrowIfUnusable();
            _gpu.FreeFinished();
            int next = (_last + 1) % _pictures.Length;
            if (_pictures[next].Image is null)
            {
                GpuImage image = _gpu._device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, (uint)_gpu.Size, (uint)_gpu.Size, ImageUsage.ColorAttachment | ImageUsage.Sampled), "Preview");
                _pictures[next] = (image, _gpu._device.Bindless.AddSampledImage(image));
            }

            _scene.JointMatrices = joints;
            _frame = _gpu.Draw(_gpu.Renderer, _scene, view, _pictures[next].Image, _pictures[next].Index);
            _last = next;
            Picture = _pictures[next].Index;
        }

        /// <summary>The picture that was drawn last, for tests.</summary>
        internal GpuImage Image => _pictures[_last].Image;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _ = _gpu._live.Remove(this);
            foreach ((GpuImage image, uint index) in _pictures)
            {
                if (image is not null)
                {
                    _gpu._device.Bindless.RemoveSampledImage(index);
                    image.Dispose();
                }
            }

            _gpu._drawn.Add((_scene, null, _frame)); // freed with the models of the thumbnails
        }
    }

    /// <summary>The image a model of <see cref="Open"/> was drawn into last (tests read it).</summary>
    internal static GpuImage ImageOf(ILiveModel live) => ((LiveModel)live).Image;

    /// <summary>What is behind the thing in every picture, as ImGui packs a colour: <see cref="_settings"/>' background as it comes out.</summary>
    public const uint Background = 0xFF292929;

    /// <summary>Fixed exposure and the neutral tone mapper, so that a thumbnail does not depend on what the viewport's auto-exposure has adapted to; the background is a dark neutral.</summary>
    private readonly RenderSettings _settings = new()
    {
        Tonemapper = Tonemapper.PbrNeutral,
        ExposureMode = ExposureMode.Fixed,
        Ev100 = -MathF.Log2(ExposureMath.SaturationFactor),
        SkyColor = new Vector3(0.06f),
    };

    /// <inheritdoc/>
    public void WaitIdle()
    {
        if (!_disposed)
        {
            _device.WaitIdle(); // the whole device, not only this renderer's frames: the editor's frames sample the thumbnails
            FreeDrawn();        // and the models that were drawn are free to go: a project that closes gives their memory back
        }
    }

    /// <summary>Submits the frame; a loop that fails to is not trusted again.</summary>
    private void Submit(Frame frame)
    {
        try
        {
            _loop.EndFrame(frame);
        }
        catch
        {
            _broken = true;
            throw;
        }
    }

    private Frame BeginFrame() => _loop.BeginFrame() ?? throw new InvalidOperationException("The thumbnail frame loop gave no frame.");

    /// <summary>A frame that failed in the middle of being recorded still has to be ended (the loop allows one open frame); what it recorded is not trusted again, so the renderer is given up.</summary>
    private void Abandon(Frame frame)
    {
        _broken = true;
        try
        {
            _loop.EndFrame(frame);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Warn("Thumbnails", $"A thumbnail frame could not be closed: {e.Message}");
        }
    }

    private void Release(GpuImage image, uint index, GpuBuffer? staging)
    {
        // Nothing was submitted that reads these (or the submission itself failed): they can go at once.
        if (index != 0)
        {
            _device.Bindless.RemoveSampledImage(index);
        }

        image.Dispose();
        staging?.Dispose();
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_broken)
        {
            throw new InvalidOperationException("The thumbnail renderer failed while recording a frame and is not used again.");
        }
    }

    /// <summary>The number of drawn models that are freed together, with one wait for the device between them (<see cref="GpuModel.DisposeAfterWaitIdle"/>).</summary>
    private const int FreeBatch = 4;

    /// <summary>
    /// Frees the models whose frames are finished, in batches. A frame of the private loop is finished once the loop has begun <see cref="FrameLoop.FramesInFlight"/> more frames after it (beginning one waits for
    /// the frame that used its slot), so that is the test; and they are freed <see cref="FreeBatch"/> at a time, after one wait for the device, so that a burst of thumbnails stalls the queue once for several models
    /// and not once each. That one wait is a real stall (the editor's own frames wait with it), which is why it is paid once per batch of at least <see cref="FreeBatch"/> and not for each model.
    /// </summary>
    private void FreeFinished()
    {
        ulong begun = _loop.FrameNumber;
        int finished = _drawn.Count(d => d.Frame + (ulong)_loop.FramesInFlight < begun);
        if (finished < FreeBatch)
        {
            return;
        }

        _device.WaitIdle(); // once for the batch
        for (int i = _drawn.Count - 1; i >= 0; i--)
        {
            if (_drawn[i].Frame + (ulong)_loop.FramesInFlight < begun)
            {
                _drawn[i].Material?.Dispose();
                _drawn[i].Scene.DisposeAfterWaitIdle();
                _drawn.RemoveAt(i);
            }
        }
    }

    /// <summary>Frees every drawn model; the GPU has to be done with them (the device was waited for).</summary>
    private void FreeDrawn()
    {
        foreach ((RenderScene scene, GpuMaterialResource? material, _) in _drawn)
        {
            material?.Dispose();
            scene.DisposeAfterWaitIdle();
        }

        _drawn.Clear();
    }

    /// <summary>
    /// Waits for the GPU, frees the models that were drawn, the renderer and the frame loop. The thumbnails it returned are the callers' to dispose, before this (they are separate images, and the device frees nothing
    /// that a caller still owns); the editor disposes every project's service first.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _device.WaitIdle();
        foreach (LiveModel live in _live.ToArray())
        {
            live.Dispose();
        }

        FreeDrawn();
        _disposed = true;
        _renderer?.Dispose();
        _loop.Dispose();
    }
}

/// <summary>
/// The editor's renderers of thumbnails, made when the first one needs them and disposed with the editor, after the projects and before the device: <see cref="Get"/> for the asset browser's small thumbnails and
/// <see cref="GetPreview"/> for the preview of the asset selected, the same renderer at <see cref="PreviewSize"/> (each has its own frame loop and scene renderer, so a big preview never waits behind the tiles). With no
/// GPU they give none (the thumbnails are icons). A renderer that cannot be made (a shader that does not compile, no memory) is reported once and not tried again.
/// </summary>
public sealed class ThumbnailGpuSource : IDisposable
{
    /// <summary>The side of a rendered preview, in pixels.</summary>
    public const int PreviewSize = 384;

    /// <summary>The side of the picture in a window that shows a model large (the skeleton editor), in pixels.</summary>
    public const int ViewSize = 1024;

    private readonly GraphicsDevice? _device;
    private readonly ShaderLibrary? _shaders;
    private ThumbnailGpu? _gpu;
    private ThumbnailGpu? _preview;
    private ThumbnailGpu? _view;
    private bool _failed;
    private bool _previewFailed;
    private bool _viewFailed;
    private bool _disposed;

    /// <summary>The source for <paramref name="device"/>; null for a machine with no GPU (headless): <see cref="Get"/> gives none.</summary>
    public ThumbnailGpuSource(GraphicsDevice? device, ShaderLibrary? shaders)
    {
        _device = device;
        _shaders = shaders;
    }

    /// <summary>The compressed texture formats the device samples, which models loaded for a thumbnail are transcoded for.</summary>
    public TextureCaps Caps => _device is null ? TextureCaps.None : new TextureCaps(_device.SupportsBc, _device.SupportsAstc);

    /// <summary>The renderer, made on the first call; null when there is no GPU, it could not be made, or the source was disposed.</summary>
    public IThumbnailGpu? Get() => Make(ref _gpu, ref _failed, ThumbnailGpu.DefaultSize, "The thumbnail renderer could not be made; the asset browser shows icons");

    /// <summary>The renderer of previews (<see cref="PreviewSize"/> pixels), made on the first call; null when there is no GPU, it could not be made, or the source was disposed.</summary>
    public IThumbnailGpu? GetPreview() => Make(ref _preview, ref _previewFailed, PreviewSize, "The preview renderer could not be made; the preview of the selected asset shows its icon");

    /// <summary>The renderer of the large 3D views (<see cref="ViewSize"/> pixels), made on the first call; null when there is no GPU, it could not be made, or the source was disposed.</summary>
    public IThumbnailGpu? GetView() => Make(ref _view, ref _viewFailed, ViewSize, "The renderer of the 3D view could not be made; the window shows no model");

    private ThumbnailGpu? Make(ref ThumbnailGpu? gpu, ref bool failed, int size, string failure)
    {
        if (gpu is null && !failed && !_disposed && _device is not null && _shaders is not null)
        {
            try
            {
                gpu = new ThumbnailGpu(_device, _shaders, size);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failed = true;
                Log.Error("Thumbnails", $"{failure}: {e.Message}");
            }
        }

        return gpu;
    }

    /// <summary>Disposes the renderers, if there are any.</summary>
    public void Dispose()
    {
        _disposed = true;
        _gpu?.Dispose();
        _gpu = null;
        _preview?.Dispose();
        _preview = null;
        _view?.Dispose();
        _view = null;
    }
}
