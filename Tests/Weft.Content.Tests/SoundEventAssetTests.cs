using System;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Audio;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Xml;
using Weft.Core.Assets;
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

    private static SchemaSet Schema()
    {
        using Stream stream = typeof(AssetFormats).Assembly.GetManifestResourceStream(AssetFormats.SoundEvent.SchemaResource!) ?? throw new InvalidOperationException("The schema is not embedded.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "sfx.xsd");
        return set;
    }

    [Fact]
    public void TheFormatIsARegisteredAuthoredOneWithASchemaAndAnAssetType()
    {
        AssetFormat format = AssetFormats.SoundEvent;
        Assert.Same(format, AssetFormats.FindExtension(SoundEventAsset.Extension));
        Assert.Same(format, AssetFormats.Find("res://sounds/step.WSFX"));
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Equal("SoundEvent", format.RootElement);
        Assert.Equal("soundevent", format.AssetType);
        Assert.Equal(CookRule.Xml, format.Cook);
        Assert.True(AuthoredAssets.IsAuthored("res://sounds/step.wsfx"));
        Assert.NotNull(typeof(AssetFormats).Assembly.GetManifestResourceStream(format.SchemaResource!));
    }

    [Fact]
    public void WhatTheEngineWritesMatchesTheSchemaAndKeepsItsUid()
    {
        AssetUid uid = AssetUid.New();
        var original = new SoundEventAsset
        {
            Uid = uid,
            Bus = "ui",
            Loop = true,
            VolumeMin = 0.5f,
            Cooldown = 0.1f,
            MaxVoices = 2,
            Clips = [new("res://a.wav", 3f), new("res://b.ogg")],
        };
        string xml = original.ToXml();

        AuthoredDocument document = AuthoredDocument.Read(Encoding.UTF8.GetBytes(xml), AssetFormats.SoundEvent, "step.wsfx", Schema());
        Assert.Equal(uid, document.Uid);
        Assert.Equal(AssetFormats.SoundEvent.Version, document.Version);
        Assert.Equal(uid, SoundEventAsset.Parse(xml, "step.wsfx").Uid);
        Assert.Equal(uid, AuthoredAssets.ReadUid(Encoding.UTF8.GetBytes(xml)));

        // No UID yet: the attribute is left out and the document still matches.
        string bare = new SoundEventAsset().ToXml();
        Assert.DoesNotContain("uid=", bare, StringComparison.Ordinal);
        Assert.Equal(AssetUid.None, SoundEventAsset.Parse(bare, "bare.wsfx").Uid);
        _ = AuthoredDocument.Read(Encoding.UTF8.GetBytes(bare), AssetFormats.SoundEvent, "bare.wsfx", Schema());
    }

    [Fact]
    public void ADocumentWrittenBeforeTheFormatHadARowStillLoads()
    {
        // No version, no uid, attributes only some of which are there: what files made by hand look like.
        SoundEventAsset parsed = SoundEventAsset.Parse("<SoundEvent bus=\"music\" loop=\"true\"><Clip path=\"res://m.ogg\"/></SoundEvent>", "old.wsfx");
        Assert.Equal("music", parsed.Bus);
        Assert.True(parsed.Loop);
        Assert.Equal(AssetUid.None, parsed.Uid);
        Assert.Equal("res://m.ogg", Assert.Single(parsed.Clips).Path);
    }

    [Fact]
    public void ALoadReadsTextWithAByteOrderMarkAndCookedXml()
    {
        var original = new SoundEventAsset { Uid = AssetUid.New(), Clips = [new("res://a.wav", 2f)] };
        string xml = original.ToXml();

        using var folder = new TempFolder();
        File.WriteAllBytes(Path.Combine(folder.Root, "text.wsfx"), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(xml)]);
        File.WriteAllBytes(Path.Combine(folder.Root, "cooked.wsfx"), XmlBinary.Write(XmlNode.Parse(xml)));
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));

        foreach (string name in new[] { "text", "cooked" })
        {
            SoundEventAsset loaded = SoundEventAsset.Load(files, $"res://{name}.wsfx");
            Assert.Equal(original.Uid, loaded.Uid);
            Assert.Equal("res://a.wav", Assert.Single(loaded.Clips).Path);
            Assert.Equal(2f, loaded.Clips[0].Weight);
        }
    }

    [Fact]
    public void ABigOrDamagedFileIsAContentException()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(new SoundEventAsset().ToXml()));
        Assert.Throws<ContentException>(() => SoundEventAsset.Parse(cooked.AsSpan(0, 9), "damaged.wsfx"));
        Assert.Throws<ContentException>(() => SoundEventAsset.Parse(new byte[SoundEventAsset.MaxBytes + 1], "big.wsfx"));
        Assert.ThrowsAny<ContentException>(() => SoundEventAsset.Parse("not xml {"u8, "text.wsfx"));
    }

    [Fact]
    public void TheImportGivesAFileWithoutAUidItsOwn()
    {
        using var folder = new TempFolder();
        folder.Write("sounds/step.wsfx", "<SoundEvent bus=\"sfx\"><Clip path=\"res://a.wav\"/></SoundEvent>");
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));

        _ = new AssetImporter(files, []).Run();

        string written = File.ReadAllText(Path.Combine(folder.Root, "sounds", "step.wsfx"));
        AssetUid uid = AuthoredAssets.ReadUid(Encoding.UTF8.GetBytes(written));
        Assert.False(uid.IsNone);
        Assert.Equal(uid, SoundEventAsset.Load(files, "res://sounds/step.wsfx").Uid);
        Assert.Equal("res://a.wav", Assert.Single(SoundEventAsset.Load(files, "res://sounds/step.wsfx").Clips).Path);
    }
}
