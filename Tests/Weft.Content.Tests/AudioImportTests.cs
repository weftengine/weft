using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.Audio;
using Weft.Content.FileSystem;
using Weft.Content.Formats;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Sounds imported to <c>.wsnd</c> with the real decoders (the tests skip where the 'audio_decode' library is not installed): the meta that is measured, the payloads, the loops, the refusals and the pack.</summary>
public class AudioImportTests
{
    public AudioImportTests() => NativeRequirements.Require(typeof(Weft.Native.AudioDecode.AudioDecode).Assembly, "audio_decode");

    private sealed class Project : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Project()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(Root, writable: true));
        }

        public VirtualFileSystem Files { get; }

        public string Root => Path.Combine(_folder.Root, "game");

        public string OutFolder => Path.Combine(_folder.Root, "out");

        public void Write(string path, byte[] bytes)
        {
            string full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        public void WriteText(string path, string text) => Write(path, System.Text.Encoding.UTF8.GetBytes(text));

        public ImportReport Import(bool force = false) => new AssetImporter(Files, [new AudioImporter()]).Run(force);

        public static string ArtifactPath(string source) => "imported/" + source + ".wsnd";

        public byte[] ArtifactBytes(string source) => File.ReadAllBytes(Path.Combine(Root, ArtifactPath(source)));

        public WsndFile Sound(string source) => WsndFile.Read(ArtifactBytes(source), source);

        public WsndFile Imported(string source, byte[] bytes, string? sidecar = null)
        {
            Write(source, bytes);
            if (sidecar is not null)
            {
                WriteText(source + ".wimp", sidecar);
            }

            ImportReport report = Import();
            Assert.True(report.Success, string.Join("; ", report.Failed.Select(f => f.Message)));
            return Sound(source);
        }

        public void Dispose() => _folder.Dispose();
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", name));

    private static string Failure(Project project, string source)
    {
        ImportReport report = project.Import();
        Assert.False(report.Success);
        (string failed, string message) = Assert.Single(report.Failed);
        Assert.Equal(source, failed);
        Assert.False(File.Exists(Path.Combine(project.Root, Project.ArtifactPath(source))));
        return message;
    }

    // ---- The meta -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AWavImportsToAWsndThatKeepsTheSourceAndSaysWhatItMeasured()
    {
        using var project = new Project();
        byte[] wav = SoundBytes.Sine(48000, 2, 2, 997, 0.1);

        WsndFile sound = project.Imported("sounds/tone.wav", wav);

        WsndInfo info = sound.Info;
        Assert.Equal((48000, 2, 96000, WsndPayload.Source, WsndTraits.None), (info.SampleRate, info.Channels, info.Frames, info.Payload, info.Flags));
        Assert.Equal((0, 0, false, false), (info.LoopStart, info.LoopEnd, info.HasLoop, info.Streams));
        Assert.Equal(-20f, info.LoudnessLufs, 0.1f);
        Assert.Equal(0.1f, info.Peak, 2e-3f);
        Assert.Equal(wav, sound.ReadPayload().ToArray()); // the source as it is: decoded when it is loaded, exactly as a source that was not imported is
        Assert.Equal("imported/sounds/tone.wav.wsnd", Assert.Single(AssetImporter.LoadIndex(project.Files)).Artifact);
        Assert.True(WsndFile.IsWsnd(project.ArtifactBytes("sounds/tone.wav")));
        Assert.Contains("uid=\"uid://", File.ReadAllText(Path.Combine(project.Root, "sounds", "tone.wav.wimp")), StringComparison.Ordinal); // the sound has a UID like every imported asset
    }

    [Fact]
    public void AMonoSoundAtAnotherRateKeepsItsOwn()
    {
        using var project = new Project();

        WsndInfo info = project.Imported("a.wav", SoundBytes.Sine(22050, 1, 0.5, 440, 0.5)).Info;

        Assert.Equal((22050, 1, 11025), (info.SampleRate, info.Channels, info.Frames));
        Assert.Equal(0.5f, info.Peak, 2e-3f);
        Assert.Equal(0.5, info.Seconds, 1e-6);
    }

    [Theory]
    [InlineData("tone.wav", 22050)]
    [InlineData("tone.ogg", 22050)]
    [InlineData("tone.flac", 22050)]
    [InlineData("tone.mp3", 44100)]
    public void EveryFormatTheDecodersReadIsMeasuredByTheDecoderThatPlaysIt(string name, int rate)
    {
        using var project = new Project();
        byte[] file = Fixture(name);

        WsndInfo info = project.Imported("fx/" + name, file).Info;

        using var pinned = new PinnedBytes(file);
        using SoundDecoder decoder = SoundDecoder.Open(pinned)!;
        float[] chunk = new float[4096 * decoder.Channels];
        long frames = 0;
        float peak = 0;
        for (int got; (got = decoder.Read(chunk, 4096)) > 0; frames += got)
        {
            peak = Math.Max(peak, chunk.Take(got * decoder.Channels).Max(MathF.Abs));
        }

        Assert.Equal((rate, 1L, peak), (info.SampleRate, (long)info.Channels, info.Peak));
        Assert.Equal(frames, info.Frames);
        Assert.InRange(info.Seconds, 0.2, 0.3);
        Assert.InRange(info.LoudnessLufs, -60f, 0f);
        Assert.Equal(file, project.Sound("fx/" + name).ReadPayload().ToArray());
    }

    // ---- The payload ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void PcmPreloadKeepsTheSamplesAsTheSourceHadThem()
    {
        using var project = new Project();
        short Sample(int f, int c) => (short)(((f * 37) + (c * 1001)) % 60000 - 30000);
        byte[] wav = SoundBytes.Wav(32000, 2, 3000, Sample);

        WsndFile sound = project.Imported("a.wav", wav, "<Import preload=\"pcm\"/>");

        Assert.Equal((WsndPayload.Pcm16, 3000, 2, 32000), (sound.Info.Payload, sound.Info.Frames, sound.Info.Channels, sound.Info.SampleRate));
        byte[] pcm = sound.ReadPayload().ToArray();
        Assert.Equal(3000 * 2 * 2, pcm.Length);
        for (int f = 0; f < 3000; f++)
        {
            for (int c = 0; c < 2; c++)
            {
                Assert.Equal(Sample(f, c), BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(((f * 2) + c) * 2)));
            }
        }

        float loudest = Enumerable.Range(0, 3000).SelectMany(f => new[] { Math.Abs((int)Sample(f, 0)), Math.Abs((int)Sample(f, 1)) }).Max() / 32768f;
        Assert.Equal(loudest, sound.Info.Peak, 1e-6f); // the loudest sample of the source
    }

    [Fact]
    public void PcmPreloadOfACompressedSoundIsWhatTheDecoderGivesRoundedTo16Bits()
    {
        using var project = new Project();
        byte[] ogg = Fixture("tone.ogg");

        WsndFile sound = project.Imported("a.ogg", ogg, "<Import preload=\"pcm\"/>");

        using var pinned = new PinnedBytes(ogg);
        using SoundDecoder decoder = SoundDecoder.Open(pinned)!;
        float[] all = new float[sound.Info.Frames * decoder.Channels];
        Assert.Equal(sound.Info.Frames, decoder.Read(all, sound.Info.Frames));
        byte[] pcm = sound.ReadPayload().ToArray();
        Assert.Equal(all.Length * 2, pcm.Length);
        for (int i = 0; i < all.Length; i++)
        {
            Assert.Equal((short)Math.Clamp(MathF.Round(all[i] * 32768f), short.MinValue, short.MaxValue), BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2)));
        }

        Assert.Equal(WsndPayload.Pcm16, sound.Info.Payload);
        Assert.True(pcm.Length > ogg.Length); // samples are bigger than the sound they came from: preload is for short effects
    }

    [Fact]
    public void ASoundThatIsToStreamIsFlaggedAndCannotBeSamples()
    {
        using var project = new Project();

        WsndFile music = project.Imported("music/a.ogg", Fixture("tone.ogg"), "<Import stream=\"true\"/>");
        Assert.True(music.Info.Streams);
        Assert.Equal(WsndTraits.Stream, music.Info.Flags);
        Assert.Equal((uint)WsndTraits.Stream, music.Container.Flags);

        project.Write("b.wav", SoundBytes.Sine(8000, 1, 0.5, 440, 0.5));
        project.WriteText("b.wav.wimp", "<Import preload=\"pcm\" stream=\"true\"/>");
        Assert.Contains("cannot go together", Failure(project, "b.wav"), StringComparison.Ordinal);
    }

    // ---- Loops ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnImportedSoundHasTheLoopItsFileDeclares()
    {
        using var project = new Project();

        WsndInfo info = project.Imported("a.wav", SoundBytes.Sine(8000, 1, 2, 440, 0.5, loop: (2000, 11999))).Info;

        Assert.Equal((true, 2000, 12000, WsndTraits.Loops), (info.HasLoop, info.LoopStart, info.LoopEnd, info.Flags));
    }

    [Fact]
    public void AFlacCommentGivesTheLoopToo()
    {
        using var project = new Project();
        byte[] flac = SoundBytes.FlacWithTags(Fixture("tone.flac"), "TITLE=x", "LOOPSTART=1000", "LOOPLENGTH=2000");

        WsndFile sound = project.Imported("a.flac", flac);

        Assert.Equal((1000, 3000), (sound.Info.LoopStart, sound.Info.LoopEnd));
        Assert.Equal(flac, sound.ReadPayload().ToArray());
        Assert.Equal(22050, sound.Info.SampleRate); // the audio frames were not touched by the comment
    }

    [Fact]
    public void TheSidecarSetsTheLoopAndOverridesTheFile()
    {
        using var project = new Project();
        byte[] wav = SoundBytes.Sine(8000, 1, 2, 440, 0.5, loop: (2000, 11999)); // 16000 frames

        Assert.Equal((100, 5000), Pair(project.Imported("a.wav", wav, "<Import loopStart=\"100\" loopEnd=\"5000\"/>")));
        Assert.Equal((300, 16000), Pair(project.Imported("b.wav", wav, "<Import loopStart=\"300\"/>")));   // no end: to the end of the sound
        Assert.Equal((0, 7000), Pair(project.Imported("c.wav", wav, "<Import loopEnd=\"7000\"/>")));      // no start: from the start
        Assert.Equal((0, 16000), Pair(project.Imported("d.wav", wav, "<Import loopStart=\"0\"/>")));       // a loop of the whole sound
        Assert.Equal((2000, 12000), Pair(project.Imported("e.wav", wav, "<Import preload=\"pcm\"/>")));    // a sidecar without a loop leaves the file's own
    }

    private static (int, int) Pair(WsndFile sound) => (sound.Info.LoopStart, sound.Info.LoopEnd);

    [Fact]
    public void ALoopThatIsNotInsideTheSoundIsRefusedInTheSidecarAndLeftOutOfTheFile()
    {
        using var project = new Project();
        byte[] wav = SoundBytes.Sine(8000, 1, 1, 440, 0.5); // 8000 frames
        project.Write("a.wav", wav);

        project.WriteText("a.wav.wimp", "<Import loopStart=\"500\" loopEnd=\"400\"/>");
        Assert.Contains("not inside the 8000 frames", Failure(project, "a.wav"), StringComparison.Ordinal);
        project.WriteText("a.wav.wimp", "<Import loopEnd=\"8001\"/>");
        Assert.Contains("not inside", Failure(project, "a.wav"), StringComparison.Ordinal);
        project.WriteText("a.wav.wimp", "<Import loopStart=\"8000\"/>");
        Assert.Contains("not inside", Failure(project, "a.wav"), StringComparison.Ordinal);
        project.WriteText("a.wav.wimp", "<Import loopEnd=\"0\"/>");
        Assert.Contains("not inside", Failure(project, "a.wav"), StringComparison.Ordinal);
        project.WriteText("a.wav.wimp", "<Import loopStart=\"7999\" loopEnd=\"8000\"/>");
        Assert.True(project.Import().Success); // the last frame alone is a loop

        // What a file claims is a convenience: a loop past its own end is dropped with a warning, the sound is imported.
        using var other = new Project();
        WsndInfo info = other.Imported("b.wav", SoundBytes.Sine(8000, 1, 1, 440, 0.5, loop: (100, 90000))).Info;
        Assert.False(info.HasLoop);
        Assert.Equal((0, 0), (info.LoopStart, info.LoopEnd));
    }

    // ---- Same input, same bytes; keys and status ------------------------------------------------------------------------------------

    [Fact]
    public void TheSameSoundMakesTheSameBytesEverywhere()
    {
        byte[] wav = SoundBytes.Sine(44100, 2, 1.5, 330, 0.4, loop: (100, 2000));
        using var one = new Project();
        using var two = new Project();

        WsndFile sound = one.Imported("a.wav", wav, "<Import preload=\"pcm\"/>");
        byte[] first = one.ArtifactBytes("a.wav");
        two.Imported("a.wav", wav, "<Import preload=\"pcm\"/>");
        Assert.Equal(first, two.ArtifactBytes("a.wav"));

        Assert.Single(one.Import(force: true).Imported);
        Assert.Equal(first, one.ArtifactBytes("a.wav"));
        Assert.Equal(first, WsndFile.Write(sound.Info, sound.ReadPayload())); // a read and a write of the meta and the payload is the same file
    }

    [Fact]
    public void ASoundIsStaleWhenItsSettingsOrItsBytesChangeAndNotWhenTheImporterWritesItsSidecar()
    {
        using var project = new Project();
        var importer = new AssetImporter(project.Files, [new AudioImporter()]);
        project.Imported("a.wav", SoundBytes.Sine(8000, 1, 1, 440, 0.5));
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("a.wav")); // the importer wrote a UID and a hash into the sidecar: not a change

        project.WriteText("a.wav.wimp", File.ReadAllText(Path.Combine(project.Root, "a.wav.wimp")).Replace("<Import ", "<Import loopStart=\"10\" ", StringComparison.Ordinal));
        Assert.Equal(AssetStatus.Stale, importer.StatusOf("a.wav"));
        Assert.Equal(["a.wav"], project.Import().Imported);
        Assert.Equal(10, project.Sound("a.wav").Info.LoopStart);
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("a.wav"));
        Assert.Empty(project.Import().Imported);

        project.Write("a.wav", SoundBytes.Sine(8000, 1, 2, 440, 0.5));
        Assert.Equal(AssetStatus.Stale, importer.StatusOf("a.wav"));
        project.Import();
        Assert.Equal(16000, project.Sound("a.wav").Info.Frames);
    }

    // ---- Hostile sources ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AFileThatIsNotASoundIsAnImportErrorNotACrash()
    {
        using var project = new Project();
        byte[] wav = SoundBytes.Sine(8000, 1, 0.1, 440, 0.5);
        byte[] zeros = new byte[300];
        byte[] noise = new byte[4000];
        new Random(5).NextBytes(noise);
        var cases = new Dictionary<string, byte[]>
        {
            ["empty.wav"] = [],
            ["zeros.wav"] = zeros,
            ["noise.ogg"] = noise,
            ["cut.wav"] = wav[..30],
            ["riff.flac"] = [.. "RIFF"u8, .. new byte[40]],
            ["flac.mp3"] = [.. "fLaC"u8, .. new byte[100]],
            ["slow.wav"] = SoundBytes.Sine(500, 1, 1, 10, 0.5),        // 500 Hz: not a sample rate a sound has
            ["nothing.wav"] = SoundBytes.Wav(8000, 1, 0, (_, _) => 0), // no frames
            ["wide.wav"] = SoundBytes.Wav(8000, 64, 200, (_, _) => 1000), // a header can claim thousands of channels: more than 32 is not opened
        };
        foreach ((string name, byte[] bytes) in cases)
        {
            project.Write(name, bytes);
        }

        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.Empty(report.Imported.Except(["cut.wav"])); // a file cut short may still hold a few frames
        foreach (string name in cases.Keys.Where(n => n != "cut.wav"))
        {
            Assert.Contains(report.Failed, f => f.Source == name);
            Assert.False(File.Exists(Path.Combine(project.Root, Project.ArtifactPath(name))), name);
        }

        Assert.Contains("is not a WAV, FLAC, MP3 or Ogg Vorbis file", report.Failed.First(f => f.Source == "noise.ogg").Message, StringComparison.Ordinal);
        Assert.Contains("sample rate 500", report.Failed.First(f => f.Source == "slow.wav").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFloatWavWithInfinityAndNotANumberStillMakesAFile()
    {
        using var project = new Project();
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        float[] samples = [0.25f, float.PositiveInfinity, float.NaN, -0.5f, float.NegativeInfinity, 0.1f, 0.2f, 0.3f];
        writer.Write("RIFF"u8);
        writer.Write(36 + (samples.Length * 4));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)3); // IEEE float
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(8000 * 4);
        writer.Write((short)4);
        writer.Write((short)32);
        writer.Write("data"u8);
        writer.Write(samples.Length * 4);
        foreach (float sample in samples)
        {
            writer.Write(sample);
        }

        writer.Flush();

        WsndInfo info = project.Imported("odd.wav", data.ToArray()).Info;

        Assert.Equal(WsndInfo.MaxPeak, info.Peak);
        Assert.InRange(info.LoudnessLufs, WsndInfo.MinLoudness, WsndInfo.MaxLoudness);
    }

    [Fact]
    public void AWavThatClaimsMoreThanItHoldsImportsWhatIsThere()
    {
        using var project = new Project();
        byte[] wav = SoundBytes.Sine(8000, 1, 1, 440, 0.5);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(wav.AsSpan().IndexOf("data"u8) + 4), int.MaxValue); // the data chunk says 2 GiB; the file has 16000 bytes

        project.Write("a.wav", wav);
        ImportReport report = project.Import();

        if (report.Success)
        {
            Assert.InRange(project.Sound("a.wav").Info.Frames, 1, 8000);
        }
        else
        {
            Assert.Contains(report.Failed, f => f.Source == "a.wav"); // or it is refused: either way the error says so and nothing else happens
        }
    }

    [Fact]
    public void AFailedImportKeepsTheArtifactOfTheLastGoodOne()
    {
        using var project = new Project();
        project.Imported("a.wav", SoundBytes.Sine(8000, 1, 1, 440, 0.5));
        byte[] before = project.ArtifactBytes("a.wav");

        project.Write("a.wav", new byte[100]);
        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.Equal(before, project.ArtifactBytes("a.wav")); // the game still has a sound to play until the source is fixed
    }

    // ---- Loading, the pack and the dump ---------------------------------------------------------------------------------------------

    [Fact]
    public void TheContentLoaderFindsTheImportedSoundOfASource()
    {
        using var project = new Project();
        var loader = new ContentLoader(project.Files);
        project.Write("sounds/a.wav", SoundBytes.Sine(8000, 1, 1, 440, 0.5));
        Assert.Null(loader.LoadSound("res://sounds/a.wav")); // not imported yet: the caller reads the source

        project.Import();
        loader.Refresh();
        WsndFile sound = loader.LoadSound("res://sounds/a.wav")!;

        Assert.Equal(8000, sound.Info.Frames);
        Assert.Equal("res://imported/sounds/a.wav.wsnd", sound.Name);
        Assert.Equal(8000, loader.LoadSound("res://imported/sounds/a.wav.wsnd")!.Info.Frames); // the artifact itself is read as it is
        Assert.Equal("res://imported/sounds/a.wav.wsnd", loader.ArtifactPathFor("res://sounds/a.wav"));
        Assert.Null(loader.LoadSound("res://sounds/missing.wav"));

        File.WriteAllBytes(Path.Combine(project.Root, "imported", "sounds", "a.wav.wsnd"), new byte[200]);
        Assert.Throws<ContentException>(() => new ContentLoader(project.Files).LoadSound("res://sounds/a.wav"));
    }

    [Fact]
    public void ACookedPackHoldsTheWsndAndNotTheSource()
    {
        using var project = new Project();
        byte[] wav = SoundBytes.Sine(8000, 1, 1, 440, 0.5, loop: (10, 4000));
        project.Imported("sounds/a.wav", wav, "<Import loopStart=\"20\"/>");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = Path.Combine(project.OutFolder, "game.wpak"), Cooked = true });

        using var pack = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        List<string> paths = [.. files.EnumerateFiles("res://", recursive: true).Select(p => p["res://".Length..])];
        Assert.Contains("imported/sounds/a.wav.wsnd", paths);
        Assert.Contains("imported/index.xml", paths);
        Assert.DoesNotContain("sounds/a.wav", paths);
        Assert.DoesNotContain("sounds/a.wav.wimp", paths);
        Assert.Equal(GamePacker.PathsOf(new PackRequest { Folder = project.Root, Output = "x.wpak", Cooked = true }), paths);

        // A game that runs from the pack finds the sound by its source's name, with its source gone.
        WsndFile sound = new ContentLoader(files).LoadSound("res://sounds/a.wav")!;
        Assert.Equal((20, 8000), (sound.Info.LoopStart, sound.Info.LoopEnd));
        Assert.Equal(wav, sound.ReadPayload().ToArray());
        Assert.False(files.FileExists("res://sounds/a.wav"));
    }

    [Fact]
    public void DumpShowsWhatWasMeasured()
    {
        using var project = new Project();
        project.Imported("a.wav", SoundBytes.Sine(48000, 2, 2, 997, 0.1, loop: (1000, 47999)));
        var text = new StringWriter();

        AssetDumpers.Dump(project.ArtifactBytes("a.wav"), "a.wav.wsnd", text);

        string dump = text.ToString();
        foreach (string line in new[] { "WSND (Imported sound)", "sample_rate = 48000", "channels = 2", "frames = 96000", "seconds = 2.000", "loop = 1000 to 48000", "loudness = -20.", "stream = no", "payload = source file", "flags = Loops" })
        {
            Assert.Contains(line, dump, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheSoundImporterIsOneOfTheDefaultsAndHasAFingerprintOfItsOwn()
    {
        Assert.Contains(AssetImporter.Defaults, i => i is AudioImporter);
        var importer = new AudioImporter();
        Assert.Equal("sound", importer.Name);
        Assert.Contains("wsnd 1", importer.Fingerprint, StringComparison.Ordinal);
        Assert.Contains("BS.1770", importer.Fingerprint, StringComparison.Ordinal);
        Assert.Equal(AssetFormats.ExtensionsOfType("sound"), importer.Extensions);
    }
}
