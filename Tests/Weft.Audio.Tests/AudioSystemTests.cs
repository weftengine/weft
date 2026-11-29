using System;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Audio;
using Weft.Content.Import;
using Weft.Reflection;
using Xunit;

namespace Weft.Audio.Tests;

// OpenAL's current context is process-wide, so the classes that start an audio system run one at a time.
/// <summary>Sounds that were imported (<c>imported/…wsnd</c>): the audio system plays them from the artifact, with the source gone, as it plays a source that was never imported.</summary>
[Collection("Audio")]
public class AudioSystemTests : AudioFixture
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", name));

    private void Import()
    {
        ImportReport report = new AssetImporter(Files, [new AudioImporter()]).Run();
        Assert.True(report.Success, string.Join("; ", report.Failed.Select(f => f.Message)));
    }

    /// <summary>The imported sound at <paramref name="path"/> with its source deleted, which is what a cooked game has.</summary>
    private string ImportedWithoutItsSource(string path, byte[] bytes, string? sidecar = null)
    {
        string virtualPath = Write(path, bytes);
        if (sidecar is not null)
        {
            Files.WriteAllText(virtualPath + ".wimp", sidecar);
        }

        Import();
        Files.Delete(virtualPath);
        Assert.False(Files.FileExists(virtualPath));
        return virtualPath;
    }

    private void AssertPlaysAboutOneSecond(AudioSound sound)
    {
        Listener();
        AudioVoice voice = sound.Play();
        Run(0.5);
        bool playing = voice.IsPlaying;
        Run(1.5);
        WavFile wav = Finish();

        Assert.True(playing);
        double early = wav.Rms(0, 0.1, 0.5);
        double late = wav.Rms(0, 1.4, 1.9);
        Assert.True(early > 0.2, $"rms {early}"); // a half-scale sine
        Assert.True(late < 0.001, $"rms {late}");  // it ended
    }

    [Fact]
    public void PlaysAnImportedSound()
    {
        string path = ImportedWithoutItsSource("sounds/tone.wav", WavFile.Tone(440, 1));
        Assert.True(Files.FileExists("res://imported/sounds/tone.wav.wsnd"));

        AudioSound sound = Audio.LoadSound(path, is3D: false);

        Assert.Equal(1f, sound.Length, 0.01f);
        Assert.NotNull(sound.Imported);
        Assert.Equal((48000, 1, 48000, WsndPayload.Source), (sound.Imported!.SampleRate, sound.Imported.Channels, sound.Imported.Frames, sound.Imported.Payload));
        Assert.InRange(sound.Imported.LoudnessLufs, -12f, -8f); // a mono sine of a peak of 0.5
        Assert.False(sound.IsStream);
        AssertPlaysAboutOneSecond(sound);
    }

    [Fact]
    public void ASourceThatWasNotImportedIsReadAsItIs()
    {
        string path = Write("tone.wav", WavFile.Tone(440, 1));

        AudioSound sound = Audio.LoadSound(path, is3D: false);

        Assert.Null(sound.Imported);
        AssertPlaysAboutOneSecond(sound);
    }

    [Fact]
    public void ASoundImportedAsSamplesPlaysWithoutADecoder()
    {
        string path = ImportedWithoutItsSource("tone.wav", WavFile.Tone(440, 1), "<Import preload=\"pcm\"/>");

        AudioSound sound = Audio.LoadSound(path, is3D: false);

        Assert.Equal(WsndPayload.Pcm16, sound.Imported!.Payload);
        Assert.False(sound.IsStream);
        AssertPlaysAboutOneSecond(sound);
    }

    [Fact]
    public void ASoundImportedAsSamplesPlaysAsAStreamToo()
    {
        string path = ImportedWithoutItsSource("tone.wav", WavFile.Tone(440, 1), "<Import preload=\"pcm\"/>");

        AudioSound sound = Audio.LoadSound(path, stream: true, is3D: false);

        Assert.True(sound.IsStream);
        Assert.Equal(1f, sound.Length, 0.01f);
        AssertPlaysAboutOneSecond(sound);
    }

    [Fact]
    public void ASoundImportedToStreamStreamsUnlessTheCallerSaysNothingElse()
    {
        string path = ImportedWithoutItsSource("music.ogg", Fixture("tone.ogg"), "<Import stream=\"true\"/>");

        AudioSound sound = Audio.LoadSound(path, is3D: false);

        Assert.True(sound.IsStream);
        Assert.True(sound.Imported!.Streams);
        Assert.Equal(0.25f, sound.Length, 0.02f);
        Listener();
        sound.Play();
        Run(0.2);
        WavFile wav = Finish();
        Assert.True(wav.Rms(0, 0.03, 0.18) > 0.03, $"rms {wav.Rms(0, 0.03, 0.18)}");
    }

    [Theory]
    [InlineData("tone.wav")]
    [InlineData("tone.flac")]
    [InlineData("tone.ogg")]
    [InlineData("tone.mp3")]
    public void EveryImportedFormatPlays(string file)
    {
        string path = ImportedWithoutItsSource(file, Fixture(file));
        Listener();

        AudioSound sound = Audio.LoadSound(path, is3D: false);
        sound.Play();
        Run(0.2);
        WavFile wav = Finish();

        Assert.Equal(0.25f, sound.Length, 0.02f);
        Assert.True(wav.Rms(0, 0.03, 0.18) > 0.03, $"rms {wav.Rms(0, 0.03, 0.18)}");
    }

    [Fact]
    public void TheLoopAndLoudnessTheImportMeasuredAreOnTheSound()
    {
        string path = ImportedWithoutItsSource("a.wav", WavFile.Tone(440, 2), "<Import loopStart=\"4800\" loopEnd=\"72000\"/>");

        WsndInfo info = Audio.LoadSound(path, is3D: false).Imported!;

        Assert.Equal((true, 4800, 72000), (info.HasLoop, info.LoopStart, info.LoopEnd));
        Assert.True(info.LoudnessLufs is > -30f and < 0f);
        Assert.Equal(0.5f, info.Peak, 0.01f);
    }

    [Fact]
    public void AnArtifactCanBeLoadedByItsOwnPath()
    {
        ImportedWithoutItsSource("a.wav", WavFile.Tone(440, 1));

        AudioSound sound = Audio.LoadSound("res://imported/a.wav.wsnd", is3D: false);

        Assert.Equal(1f, sound.Length, 0.01f);
        AssertPlaysAboutOneSecond(sound);
    }

    [Fact]
    public void ADamagedOrLyingArtifactIsAnErrorWithTheReason()
    {
        string path = ImportedWithoutItsSource("a.wav", WavFile.Tone(440, 1));
        byte[] good = Files.ReadAllBytes("res://imported/a.wav.wsnd");

        // Not an artifact at all.
        Files.WriteAllBytes("res://imported/a.wav.wsnd", new byte[300]);
        ValueException damaged = Assert.Throws<ValueException>(() => Audio.LoadSound(path));
        Assert.Contains("could not load the sound", damaged.Message, StringComparison.Ordinal);

        // A payload that was changed after the import.
        byte[] flipped = (byte[])good.Clone();
        flipped[^10] ^= 0xFF;
        Files.WriteAllBytes("res://imported/a.wav.wsnd", flipped);
        Assert.Contains("checksum", Assert.Throws<ValueException>(() => Audio.LoadSound(path)).Message, StringComparison.Ordinal);

        // A sound that says it is 100 frames long and holds a second: the decoding stops at what the file says.
        WsndInfo shorter = WsndFile.Read(good).Info with { Frames = 100 };
        Files.WriteAllBytes("res://imported/a.wav.wsnd", WsndFile.Write(shorter, WavFile.Tone(440, 1)));
        Assert.Contains("longer than the 100 frames", Assert.Throws<ValueException>(() => Audio.LoadSound(path)).Message, StringComparison.Ordinal);

        // A payload that is not a sound.
        Files.WriteAllBytes("res://imported/a.wav.wsnd", WsndFile.Write(WsndFile.Read(good).Info, new byte[500]));
        Assert.Contains("not a WAV", Assert.Throws<ValueException>(() => Audio.LoadSound(path)).Message, StringComparison.Ordinal);

        Files.WriteAllBytes("res://imported/a.wav.wsnd", good);
        Assert.Equal(1f, Audio.LoadSound(path).Length, 0.01f);
    }

    [Fact]
    public void AnAudioSystemWithAContentLoaderUsesIt()
    {
        string path = ImportedWithoutItsSource("a.wav", WavFile.Tone(440, 1));
        var loader = new ContentLoader(Files);
        Audio.Content = loader;

        Assert.NotNull(Audio.LoadSound(path).Imported);
        Assert.Same(loader, Audio.Content);
    }
}
