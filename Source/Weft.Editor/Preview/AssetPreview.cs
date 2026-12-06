using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.Audio;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Textures;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Editor.Thumbnails;

namespace Weft.Editor.Preview;

/// <summary>An image ready to preview: the pixels of every mip level (none bigger than <see cref="ImagePreviewLoader.MaxSide"/>), and what the file says about it.</summary>
/// <param name="Width">The width of the first level in the file, in pixels.</param>
/// <param name="Height">The height of the first level in the file.</param>
/// <param name="Levels">The levels, the biggest first, each made to fit the preview.</param>
/// <param name="Format">How the file stores the pixels, as the loader reads them back.</param>
/// <param name="Srgb">The colours are sRGB.</param>
/// <param name="Imported">What is shown is the imported texture (it has the import settings applied), not the source image.</param>
public sealed record ImagePreviewData(int Width, int Height, IReadOnlyList<ThumbnailBitmap> Levels, string Format, bool Srgb, bool Imported);

/// <summary>A sound ready to preview: what its imported file says (<see cref="WsndInfo"/>) and, for a file that holds samples, the peaks to draw a waveform with.</summary>
/// <param name="Info">What the file says about the sound; null when the sound has not been imported (there is no such file to read).</param>
/// <param name="Peaks">Pairs of lowest and highest sample, -1 to 1, one pair for each column of <see cref="ImagePreviewLoader.WaveformColumns"/>; null when the file holds the source sound and not the samples (nothing is decoded for a preview).</param>
public sealed record SoundPreviewData(WsndInfo? Info, float[]? Peaks);

/// <summary>Loads what the preview shows, on a worker: reads the project's files and nothing else of the editor.</summary>
public static class ImagePreviewLoader
{
    /// <summary>The longest side of a level kept for the preview, in pixels; a bigger one is made smaller (the box filter of the thumbnails).</summary>
    public const int MaxSide = 1024;

    /// <summary>The most mip levels offered.</summary>
    public const int MaxLevels = 14;

    /// <summary>The columns of a waveform.</summary>
    public const int WaveformColumns = 512;

    /// <summary>The largest sound file read for a preview, in bytes.</summary>
    public const long MaxSoundBytes = 128L * 1024 * 1024;

    /// <summary>
    /// The image at <paramref name="path"/> as <see cref="ImagePreviewData"/>: its imported texture when it has one (so the preview shows what the import settings made), the file itself otherwise. Refused, with the
    /// reason, when it is too big to decode (<see cref="ThumbnailBitmap.MaxSourcePixels"/>) or is stored in a form the preview does not read.
    /// </summary>
    /// <exception cref="ContentException">The file cannot be read as an image, or is too big.</exception>
    public static ImagePreviewData LoadImage(VirtualFileSystem files, string[] roots, string path, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(files);
        ContentLoader loader = ProjectThumbnailContent.NewLoader(files, roots);
        bool imported = loader.ArtifactPathFor(path) is not null;
        TextureData texture = ProjectThumbnailContent.LoadTextureChecked(files, loader, path, srgb: true, TextureCaps.None, mipmaps: true, token);
        if (texture.Format is not (PixelFormat.R8G8B8A8Unorm or PixelFormat.R8G8B8A8Srgb))
        {
            throw new ContentException($"{path} is stored as {texture.Format}, which the preview does not read (it needs plain pixels).");
        }

        var levels = new List<ThumbnailBitmap>();
        for (int i = 0; i < Math.Min(texture.LevelCount, MaxLevels); i++)
        {
            token.ThrowIfCancellationRequested();
            levels.Add(ThumbnailBitmap.Fit(Math.Max(1, texture.Width >> i), Math.Max(1, texture.Height >> i), texture.Mips[i], MaxSide));
        }

        return new ImagePreviewData(texture.Width, texture.Height, levels, texture.Format.ToString(), texture.Srgb, imported);
    }

    /// <summary>
    /// What the imported sound file of the asset at <paramref name="path"/> says (<see cref="WsndFile"/>'s <c>META</c>), and for a file that holds samples their peaks; no info when the sound has not been imported.
    /// </summary>
    /// <exception cref="ContentException">The file is not a sound this engine reads, or is too big to read for a preview.</exception>
    public static SoundPreviewData LoadSound(VirtualFileSystem files, string[] roots, string path, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(files);
        string? artifact = AssetFormats.Sound.Matches(path) ? path : ProjectThumbnailContent.NewLoader(files, roots).ArtifactPathFor(path);
        if (artifact is null)
        {
            return new SoundPreviewData(null, null);
        }

        token.ThrowIfCancellationRequested();
        byte[] bytes;
        using (Stream stream = files.OpenRead(artifact))
        {
            bytes = ReadBounded(stream, MaxSoundBytes, artifact, token);
        }

        token.ThrowIfCancellationRequested();
        WsndFile file = WsndFile.Read(bytes, artifact);
        float[]? peaks = file.Info.Payload == WsndPayload.Pcm16 ? PreviewKinds.Waveform(file.ReadPayload().Span, file.Info.Channels, WaveformColumns) : null;
        return new SoundPreviewData(file.Info, peaks);
    }

    /// <summary>
    /// All of <paramref name="stream"/>, read in chunks that are checked against <paramref name="limit"/> as they come (a stream that can seek is also refused by its length before a byte is read; one that cannot,
    /// a file in a pack or a pipe, is stopped once it has given more than the limit), so a stream that says nothing about its size cannot grow the memory without bound.
    /// </summary>
    /// <exception cref="ContentException">The stream has more than <paramref name="limit"/> bytes.</exception>
    internal static byte[] ReadBounded(Stream stream, long limit, string name, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek && stream.Length > limit)
        {
            throw new ContentException($"{name} is {stream.Length / (1024 * 1024)} MB, more than a preview reads.");
        }

        using var copy = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (copy.Length + read > limit)
            {
                throw new ContentException($"{name} is more than {limit / (1024 * 1024)} MB, more than a preview reads.");
            }

            copy.Write(buffer, 0, read);
        }

        return copy.ToArray();
    }
}

/// <summary>
/// What the preview area shows for the asset selected: an image (the texture of its import, a channel at a time, any mip level) or a sound (what its imported file says). It loads on a worker, puts the pixels on the
/// GPU through the thumbnail renderer's upload (<see cref="IThumbnailGpu.Upload"/>), and owns the one texture it has: replaced textures go to the frame's deferred disposal, so a frame in flight never samples a freed
/// image. A model is not here: the panel draws it from a <see cref="ThumbnailService"/> that renders at the preview's size. Everything but the worker's load runs on the main thread.
/// <para>
/// Kept apart from the settings on purpose: the panel asks this for a picture and draws it above the form, so the preview can be improved (zoom, a turntable for models, playing a sound) without touching them.
/// </para>
/// </summary>
public sealed class AssetPreview : IDisposable
{
    private const string LogCategory = "Preview";

    private readonly EditorProject _project;
    private readonly Func<IThumbnailGpu?> _gpu;
    private readonly Func<Action, Task> _runWorker;
    private readonly List<IThumbnailTexture> _retired = [];
    private CancellationTokenSource _cancel = new();
    private readonly List<Task> _workers = [];   // every load that was started and may still read the project's files
    private Task<object>? _task;
    private string? _path;
    private int _version = -1;
    private object? _session;
    private IThumbnailTexture? _texture;
    private (int Level, PreviewChannels Channels, ImagePreviewData Image)? _shown;
    private bool _disposed;
    private PreviewChannels _channels;
    private int _level;

    /// <summary>A preview over <paramref name="project"/>'s files that puts images on the GPU <paramref name="gpu"/> gives (null: no GPU, nothing is shown).</summary>
    /// <param name="project">The open project.</param>
    /// <param name="gpu">The renderer that uploads pictures; asked when there is something to upload.</param>
    /// <param name="runWorker">Starts a load on a worker; the thread pool by default, a test runs it at once.</param>
    public AssetPreview(EditorProject project, Func<IThumbnailGpu?> gpu, Func<Action, Task>? runWorker = null)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        _runWorker = runWorker ?? (static work => Task.Run(work));
    }

    /// <summary>The asset shown, or null.</summary>
    public string? Path => _path;

    /// <summary>What kind of preview the asset gets.</summary>
    public PreviewKind Kind { get; private set; }

    /// <summary>A worker is loading.</summary>
    public bool Loading => _task is { IsCompleted: false };

    /// <summary>Why there is no picture (the file does not read, is too big, the GPU failed); null when there is one or it is still loading.</summary>
    public string? Error { get; private set; }

    /// <summary>The image that was loaded, for <see cref="PreviewKind.Image"/>.</summary>
    public ImagePreviewData? Image { get; private set; }

    /// <summary>The sound that was loaded, for <see cref="PreviewKind.Sound"/>.</summary>
    public SoundPreviewData? Sound { get; private set; }

    /// <summary>The picture on the GPU for the image's current level and channels, or null until it is there.</summary>
    public IThumbnailTexture? Texture => _texture;

    /// <summary>The channels shown.</summary>
    public PreviewChannels Channels
    {
        get => _channels;
        set => _channels = value;
    }

    /// <summary>The mip level shown, 0 to <c>Image.Levels.Count - 1</c>.</summary>
    public int Level
    {
        get => _level;
        set => _level = Math.Max(0, Image is null ? value : Math.Min(value, Image.Levels.Count - 1));
    }

    /// <summary>
    /// Says which asset the preview is for, every frame the panel shows it. A new path, a changed file (<see cref="EditorProject.AssetsVersion"/>: an import ended) or a new session starts a load; the picture of
    /// the old version stays until the new one is there, so it does not flash.
    /// </summary>
    public void Show(string? path)
    {
        if (_disposed)
        {
            return;
        }

        object session = _project.Session;
        if (path == _path && _version == _project.AssetsVersion && ReferenceEquals(session, _session))
        {
            return;
        }

        bool samePath = path == _path;
        StopLoad();
        _path = path;
        _version = _project.AssetsVersion;
        _session = session;
        Error = null;
        Kind = path is null ? PreviewKind.None : PreviewKinds.Of(path);
        if (!samePath)
        {
            Image = null;
            Sound = null;
            _level = 0;
            Retire();
        }

        if (path is null || Kind is PreviewKind.None or PreviewKind.Model || _project.Session.Files is not { } files)
        {
            return;
        }

        string[] roots = [.. _project.Session.World.Assets?.Roots ?? []];
        CancellationToken token = _cancel.Token;
        string target = path;
        PreviewKind kind = Kind;
        var source = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        _task = source.Task;
        _workers.RemoveAll(w => w.IsCompleted);
        _workers.Add(_runWorker(() =>
        {
            try
            {
                source.SetResult(kind == PreviewKind.Image ? ImagePreviewLoader.LoadImage(files, roots, target, token) : ImagePreviewLoader.LoadSound(files, roots, target, token));
            }
#pragma warning disable CA1031 // The worker's last line of defence: whatever went wrong is the preview's error text.
            catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                source.SetException(e);
            }
        }));
    }

    /// <summary>
    /// Once a frame, before the frame is recorded: takes in a load that ended and puts the picture for the current level and channels on the GPU. Textures that were replaced are handed to <paramref name="defer"/>
    /// (the frame's deferred disposal); with no frame (<c>null</c>) nothing is put on the GPU.
    /// </summary>
    public void Update(Action<IDisposable>? defer)
    {
        if (_disposed)
        {
            return;
        }

        if (_task is { IsCompleted: true } done)
        {
            _task = null;
            if (done.IsCompletedSuccessfully)
            {
                Error = null;
                switch (done.Result)
                {
                    case ImagePreviewData image:
                        Image = image;
                        Level = _level;
                        break;
                    case SoundPreviewData sound:
                        Sound = sound;
                        break;
                    default:
                        break;
                }
            }
            else if (done.Exception?.GetBaseException() is not OperationCanceledException)
            {
                Error = done.Exception?.GetBaseException().Message ?? "The preview could not be loaded.";
                Log.Warn(LogCategory, $"{_path}: {Error}");
            }
        }

        if (defer is not null)
        {
            foreach (IThumbnailTexture old in _retired)
            {
                defer(old);
            }

            _retired.Clear();
        }

        if (defer is null || Kind != PreviewKind.Image || Image is not { Levels.Count: > 0 } image2)
        {
            return;
        }

        int level = Math.Clamp(_level, 0, image2.Levels.Count - 1);
        if (_shown is { } shown && shown.Level == level && shown.Channels == _channels && ReferenceEquals(shown.Image, image2))
        {
            return;
        }

        if (_gpu() is not { IsUsable: true } gpu)
        {
            return;
        }

        try
        {
            IThumbnailTexture fresh = gpu.Upload(PreviewKinds.Apply(image2.Levels[level], _channels));
            if (_texture is not null)
            {
                _retired.Add(_texture);
            }

            _texture = fresh;
            _shown = (level, _channels, image2);
            Error = null;
        }
#pragma warning disable CA1031 // The GPU's failure (a lost device, out of memory) is the preview's error text; the editor goes on.
        catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            _shown = (level, _channels, image2);   // not tried again every frame: a change of level or channel tries again
            Error = $"The preview could not be put on the GPU: {e.Message}";
            Log.Warn(LogCategory, Error);
        }
    }

    // A load that is replaced is told to stop and is not waited for: its result is dropped when it comes. It stays in _workers, which CancelLoads and Dispose wait for before the files go.
    private void StopLoad()
    {
        _cancel.Cancel();
        _cancel = new CancellationTokenSource();
        _task = null;
    }

    private void JoinWorkers()
    {
        try
        {
            Task.WaitAll([.. _workers], TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // A worker's failure (or its stop) was the preview's error text, or is of no interest: the load was replaced.
        }

        _workers.Clear();
    }

    private void Retire()
    {
        if (_texture is not null)
        {
            _retired.Add(_texture);
            _texture = null;
        }

        _shown = null;
    }

    /// <summary>Stops the load that is running and waits for it (the files it reads go next: a session that is replaced); what is shown stays, and the next <see cref="Show"/> loads again.</summary>
    public void CancelLoads()
    {
        if (_disposed)
        {
            return;
        }

        _cancel.Cancel();
        JoinWorkers();
        _cancel.Dispose();
        _cancel = new CancellationTokenSource();
        _task = null;
        _version = -1;
    }

    /// <summary>Stops the worker, waits for the GPU and frees the textures. Called before the project's files and the GPU go: no frame that draws the preview may be in flight after it.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancel.Cancel();
        JoinWorkers();
        _cancel.Dispose();
        _task = null;
        _gpu()?.WaitIdle();
        foreach (IThumbnailTexture texture in _retired.Concat(_texture is null ? [] : [_texture]))
        {
            texture.Dispose();
        }

        _retired.Clear();
        _texture = null;
    }
}
