using System;
using System.IO;
using Weft.Content.Audio;
using Weft.Content.FileSystem;
using Weft.Ecs;
using Xunit;

namespace Weft.Audio.Tests;

// OpenAL's current context is process-wide, so the classes that start an audio system run one at a time: without this one in the collection it ran beside the others and took their context.
[Collection("Audio")]
public class SoundEventPlaybackTests
{
    private static byte[] MakeSilentWav(int sampleRate = 22050, int samples = 4410)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataBytes = samples * 2;
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void PlayEventRespectsCooldownAndMaxVoices()
    {
        string dir = Path.Combine(Path.GetTempPath(), "weft-wsfx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "tone.wav"), MakeSilentWav());
            var evt = new SoundEventAsset
            {
                Bus = "sfx",
                Loop = true,
                VolumeMin = 0.5f,
                VolumeMax = 0.8f,
                PitchMin = 0.9f,
                PitchMax = 1.1f,
                Cooldown = 0.5f,
                MaxVoices = 1,
                Clips = [new("res://tone.wav", 1f)],
            };
            File.WriteAllText(Path.Combine(dir, "step.wsfx"), evt.ToXml());

            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(dir, writable: false));
            using var world = new World();
            using var audio = new AudioSystem(world, new AudioOptions { Output = AudioOutput.None }, files);
            if (!audio.IsActive)
            {
                return; // OpenAL not installed in environment
            }

            AudioVoice v1 = audio.PlayEvent("res://step.wsfx");
            audio.Update(0.05f);
            Assert.True(v1.IsPlaying);
            Assert.InRange(v1.Volume, 0.5f, 0.8f);
            Assert.InRange(v1.Pitch, 0.9f, 1.1f);

            // Immediate second call suppressed by cooldown.
            AudioVoice v2 = audio.PlayEvent("res://step.wsfx");
            Assert.False(v2.IsPlaying);

            // Advance past cooldown, but v1 is still playing -> suppressed by MaxVoices = 1.
            audio.Update(0.6f);
            AudioVoice v3 = audio.PlayEvent("res://step.wsfx");
            Assert.False(v3.IsPlaying);

            v1.Stop();
            audio.Update(0.05f);
            AudioVoice v4 = audio.PlayEvent("res://step.wsfx");
            audio.Update(0.05f);
            Assert.True(v4.IsPlaying);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
