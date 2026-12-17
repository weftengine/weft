using System;
using Weft.Content.Audio;
using Xunit;

namespace Weft.Content.Tests;

public class SoundEventAssetTests
{
    [Fact]
    public void RoundTripPreservesAllFieldsAndClips()
    {
        var original = new SoundEventAsset
        {
            Bus = "sfx",
            Is3D = true,
            Loop = false,
            VolumeMin = 0.75f,
            VolumeMax = 0.95f,
            PitchMin = 0.9f,
            PitchMax = 1.1f,
            Cooldown = 0.25f,
            MaxVoices = 4,
            MinDistance = 2f,
            MaxDistance = 40f,
            Occlusion = true,
            Clips = [new("res://a.wav", 2f), new("res://b.wav", 1f)],
        };

        SoundEventAsset parsed = SoundEventAsset.Parse(original.ToXml(), "step.wsfx");
        Assert.Equal("sfx", parsed.Bus);
        Assert.True(parsed.Is3D);
        Assert.False(parsed.Loop);
        Assert.Equal(0.75f, parsed.VolumeMin, 3);
        Assert.Equal(0.95f, parsed.VolumeMax, 3);
        Assert.Equal(0.9f, parsed.PitchMin, 3);
        Assert.Equal(1.1f, parsed.PitchMax, 3);
        Assert.Equal(0.25f, parsed.Cooldown, 3);
        Assert.Equal(4, parsed.MaxVoices);
        Assert.Equal(2f, parsed.MinDistance, 3);
        Assert.Equal(40f, parsed.MaxDistance, 3);
        Assert.True(parsed.Occlusion);
        Assert.Equal(2, parsed.Clips.Count);
        Assert.Equal("res://a.wav", parsed.Clips[0].Path);
        Assert.Equal(2f, parsed.Clips[0].Weight, 3);
    }

    [Fact]
    public void PickClipIndexAvoidsImmediateRepeat()
    {
        var evt = new SoundEventAsset
        {
            Clips = [new("res://a.wav", 1f), new("res://b.wav", 1f)],
        };
        var rng = new Random(42);
        int last = -1;
        for (int i = 0; i < 20; i++)
        {
            int next = evt.PickClipIndex(rng, last);
            Assert.NotEqual(last, next);
            last = next;
        }
    }

    [Fact]
    public void RejectsMalformedOrInvalidRanges()
    {
        Assert.Throws<ContentException>(() => SoundEventAsset.Parse("<Other />", "bad.wsfx"));
        Assert.Throws<ContentException>(() => SoundEventAsset.Parse("<SoundEvent volumeMin=\"1.5\" volumeMax=\"1.0\" />", "bad.wsfx"));
        Assert.Throws<ContentException>(() => SoundEventAsset.Parse("<SoundEvent pitchMin=\"0\" />", "bad.wsfx"));
        Assert.Throws<ContentException>(() => SoundEventAsset.Parse("<SoundEvent><Clip /></SoundEvent>", "bad.wsfx"));
    }
}
