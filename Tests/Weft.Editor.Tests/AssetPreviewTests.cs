using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Audio;
using Weft.Editor.Preview;
using Weft.Editor.Thumbnails;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Editor.Tests;

/// <summary>What the preview area shows: which kind an asset gets, what a channel makes of the pixels, a waveform from samples, and the preview that loads off the thread and puts one picture at a time on the GPU.</summary>
[Collection("editor")]
public sealed class AssetPreviewTests
{
    public AssetPreviewTests()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static ThumbnailBitmap Pixel(byte r, byte g, byte b, byte a) => new(1, 1, [r, g, b, a]);

    [Fact]
    public void TheKindOfPreviewComesFromTheTableOfFormats()
    {
        Assert.Equal(PreviewKind.Image, PreviewKinds.Of("res://a/b.png"));
        Assert.Equal(PreviewKind.Image, PreviewKinds.Of("res://a/b.JPG"));
        Assert.Equal(PreviewKind.Model, PreviewKinds.Of("res://car.glb"));
        Assert.Equal(PreviewKind.Material, PreviewKinds.Of("res://materials/base.wmat"));
        Assert.Equal(PreviewKind.Sound, PreviewKinds.Of("res://boom.wav"));
        Assert.Equal(PreviewKind.Sound, PreviewKinds.Of("res://music.ogg"));
        Assert.Equal(PreviewKind.None, PreviewKinds.Of("res://main.luau"));
        Assert.Equal(PreviewKind.None, PreviewKinds.Of("res://no extension"));
    }

    [Fact]
    public void AChannelShowsOneChannelAsGreyAndAlphaAsGreyToo()
    {
        ThumbnailBitmap source = Pixel(10, 20, 30, 40);
        Assert.Same(source, PreviewKinds.Apply(source, PreviewChannels.Rgba));
        Assert.Equal([10, 20, 30, 255], PreviewKinds.Apply(source, PreviewChannels.Rgb).Rgba);
        Assert.Equal([10, 10, 10, 255], PreviewKinds.Apply(source, PreviewChannels.Red).Rgba);
        Assert.Equal([20, 20, 20, 255], PreviewKinds.Apply(source, PreviewChannels.Green).Rgba);
        Assert.Equal([30, 30, 30, 255], PreviewKinds.Apply(source, PreviewChannels.Blue).Rgba);
        Assert.Equal([40, 40, 40, 255], PreviewKinds.Apply(source, PreviewChannels.Alpha).Rgba);
        Assert.Equal([10, 20, 30, 40], source.Rgba);   // the source stays as it was
    }

    [Fact]
    public void AWaveformIsTheLowestAndHighestSampleOfEachColumn()
    {
        short[] samples = [short.MaxValue, short.MinValue, 0, 16384];
        byte[] pcm = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, pcm, 0, pcm.Length);
        float[] peaks = PreviewKinds.Waveform(pcm, channels: 1, columns: 2);
        Assert.Equal(4, peaks.Length);
        Assert.Equal(-1f, peaks[0], 3);        // column 0: 32767 and -32768
        Assert.Equal(1f, peaks[1], 3);
        Assert.Equal(0f, peaks[2], 3);         // column 1: 0 and 16384
        Assert.Equal(0.5f, peaks[3], 3);

        // Two channels are averaged.
        short[] stereo = [short.MaxValue, short.MinValue, 8192, 8192];
        byte[] stereoBytes = new byte[stereo.Length * 2];
        Buffer.BlockCopy(stereo, 0, stereoBytes, 0, stereoBytes.Length);
        float[] mixed = PreviewKinds.Waveform(stereoBytes, channels: 2, columns: 2);
        Assert.Equal(0f, mixed[0], 3);
        Assert.Equal(0.25f, mixed[2], 3);
        Assert.Equal(new float[6], PreviewKinds.Waveform([], 1, 3));
        Assert.Equal("0.50 s", PreviewKinds.Duration(0.5));
        Assert.Equal("12.5 s", PreviewKinds.Duration(12.5));
        Assert.Equal("2:05", PreviewKinds.Duration(125));
    }

    private static Func<Action, Task> Inline() => work =>
    {
        work();
        return Task.CompletedTask;
    };

    [Fact]
    public void AnImageIsLoadedOnceAndUploadedAgainOnlyWhenTheLevelOrChannelsChange()
    {
        using var rig = new ProjectRig();
        File.WriteAllBytes(Path.Combine(rig.Root, "game", "shade.png"), TestAssets.Png(40));
        var gpu = new FakeThumbnailGpu();
        var preview = new AssetPreview(rig.Project, () => gpu, Inline());
        var deferred = new List<IDisposable>();

        preview.Show("res://shade.png");
        Assert.Equal(PreviewKind.Image, preview.Kind);
        Assert.Null(preview.Image);
        preview.Update(deferred.Add);
        Assert.NotNull(preview.Image);
        Assert.Equal((2, 2), (preview.Image!.Width, preview.Image.Height));
        Assert.Equal(2, preview.Image.Levels.Count);          // 2x2 and 1x1
        Assert.False(preview.Image.Imported);                 // never imported: the source itself
        Assert.Equal(1, gpu.Uploads);
        Assert.NotNull(preview.Texture);

        preview.Update(deferred.Add);                          // nothing changed: nothing is uploaded
        preview.Show("res://shade.png");
        preview.Update(deferred.Add);
        Assert.Equal(1, gpu.Uploads);

        preview.Channels = PreviewChannels.Alpha;
        preview.Update(deferred.Add);
        Assert.Equal(2, gpu.Uploads);
        preview.Update(deferred.Add);                          // the next frame hands the replaced one to its deferred disposal
        Assert.Single(deferred);                               // the picture it replaced goes to the frame's deferred disposal, not freed at once
        Assert.False(gpu.Made[0].Disposed);

        preview.Level = 9;                                     // clamped to the last level
        Assert.Equal(1, preview.Level);
        preview.Update(deferred.Add);
        Assert.Equal(3, gpu.Uploads);
        Assert.Equal((1, 1), (gpu.Made[2].Width, gpu.Made[2].Height));

        foreach (IDisposable d in deferred)
        {
            d.Dispose();
        }

        preview.Dispose();
        Assert.All(gpu.Made, t => Assert.True(t.Disposed));    // everything freed once, after the GPU was waited for
        Assert.Contains("wait", gpu.Events);
    }

    [Fact]
    public void ThePictureOfTheOldVersionStaysUntilTheNewOneIsThere()
    {
        using var rig = new ProjectRig();
        string file = Path.Combine(rig.Root, "game", "shade.png");
        File.WriteAllBytes(file, TestAssets.Png(40));
        var gpu = new FakeThumbnailGpu();
        var queued = new List<Action>();
        var preview = new AssetPreview(rig.Project, () => gpu, work =>
        {
            queued.Add(work);
            return Task.CompletedTask;
        });
        var deferred = new List<IDisposable>();

        preview.Show("res://shade.png");
        queued.Single()();
        preview.Update(deferred.Add);
        IThumbnailTexture first = preview.Texture!;
        File.WriteAllBytes(file, TestAssets.Png(200));
        rig.Project.NotifyAssetsChanged();
        preview.Show("res://shade.png");                       // the files changed: a new load, not yet run
        preview.Update(deferred.Add);
        Assert.Same(first, preview.Texture);                   // the old picture is still what is shown
        queued[1]();
        preview.Update(deferred.Add);
        Assert.NotSame(first, preview.Texture);
        preview.Update(deferred.Add);                          // the next frame hands the replaced picture to its deferred disposal
        Assert.Contains(first, deferred);
        preview.Dispose();
    }

    [Fact]
    public void AFileThatCannotBeReadAndAKindWithoutAPictureSayWhy()
    {
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        var preview = new AssetPreview(rig.Project, () => new FakeThumbnailGpu(), Inline());
        preview.Show("res://gone.png");
        preview.Update(_ => { });
        Assert.NotNull(preview.Error);
        Assert.Null(preview.Image);

        preview.Show("res://notes.txt");
        preview.Update(_ => { });
        Assert.Equal(PreviewKind.None, preview.Kind);
        Assert.Null(preview.Error);
        Assert.Null(preview.Texture);
        preview.Dispose();
        preview.Show("res://shade.png");                       // after Dispose nothing happens
        Assert.Equal(PreviewKind.None, preview.Kind);
    }

    [Fact]
    public void ASoundFileTellsItsLoopLoudnessAndWaveformFromItsMeta()
    {
        using var rig = new ProjectRig();
        short[] samples = [.. Enumerable.Range(0, 1000).Select(i => (short)(i % 2 == 0 ? 20000 : -20000))];
        byte[] pcm = new byte[samples.Length * sizeof(short)];
        Buffer.BlockCopy(samples, 0, pcm, 0, pcm.Length);
        var info = new WsndInfo
        {
            SampleRate = 8000,
            Frames = 1000,
            Channels = 1,
            Payload = WsndPayload.Pcm16,
            Flags = WsndTraits.Loops,
            LoopStart = 100,
            LoopEnd = 900,
            LoudnessLufs = -18.5f,
            Peak = 0.61f,
        };
        File.WriteAllBytes(Path.Combine(rig.Root, "game", "tone.wsnd"), WsndFile.Write(info, pcm));
        var preview = new AssetPreview(rig.Project, () => new FakeThumbnailGpu(), Inline());
        preview.Show("res://tone.wsnd");                       // the file is the imported one: read as it is
        Assert.Equal(PreviewKind.None, preview.Kind);          // (the table gives no preview to the artifact itself)

        SoundPreviewData sound = ImagePreviewLoader.LoadSound(rig.Project.Session.Files!, [], "res://tone.wsnd", CancellationToken.None);
        Assert.NotNull(sound.Info);
        Assert.Equal((8000, 1000, 100, 900), (sound.Info!.SampleRate, sound.Info.Frames, sound.Info.LoopStart, sound.Info.LoopEnd));
        Assert.Equal(-18.5f, sound.Info.LoudnessLufs);
        Assert.Equal(ImagePreviewLoader.WaveformColumns * 2, sound.Peaks!.Length);
        Assert.True(sound.Peaks.Max() > 0.5f && sound.Peaks.Min() < -0.5f);

        // A sound that was never imported has nothing to show.
        File.WriteAllBytes(Path.Combine(rig.Root, "game", "boom.wav"), [0]);
        SoundPreviewData none = ImagePreviewLoader.LoadSound(rig.Project.Session.Files!, [], "res://boom.wav", CancellationToken.None);
        Assert.Null(none.Info);
        Assert.Null(none.Peaks);
        preview.Dispose();
    }

    /// <summary>A stream that does not say how long it is, and produces zeros without end (a pipe, a file from a pack that does not know its size).</summary>
    private sealed class EndlessStream : Stream
    {
        public long Produced { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            Produced += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void ASoundThatCannotSeekIsStoppedOnceItIsOverTheLimitAndNotReadToItsEnd()
    {
        using var endless = new EndlessStream();
        var error = Assert.Throws<ContentException>(() => ImagePreviewLoader.ReadBounded(endless, 1024 * 1024, "res://pipe.wsnd", CancellationToken.None));
        Assert.Contains("more than 1 MB", error.Message, StringComparison.Ordinal);
        Assert.InRange(endless.Produced, 1024 * 1024, 2 * 1024 * 1024);       // it stopped a chunk after the limit, not at the end of a stream that has none

        using var small = new MemoryStream(new byte[100]);
        using var nonSeekable = new ForwardOnlyStream(small);
        Assert.Equal(100, ImagePreviewLoader.ReadBounded(nonSeekable, 1024, "res://small.wsnd", CancellationToken.None).Length);
        using var exact = new ForwardOnlyStream(new MemoryStream(new byte[1024]));
        Assert.Equal(1024, ImagePreviewLoader.ReadBounded(exact, 1024, "res://exact.wsnd", CancellationToken.None).Length);   // the limit itself is allowed
        using var over = new ForwardOnlyStream(new MemoryStream(new byte[1025]));
        Assert.Throws<ContentException>(() => ImagePreviewLoader.ReadBounded(over, 1024, "res://over.wsnd", CancellationToken.None));
    }

    /// <summary>A stream over another that cannot seek and does not know its length.</summary>
    private sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
