using System.Collections.Generic;
using Weft.Content.Saves;
using Xunit;

namespace Weft.Content.Tests;

public class SaveFileTests
{
    [Fact]
    public void RoundTripPreservesMetadataSceneAndValues()
    {
        var meta = new SaveMetadata(2, "Chapter 1", 1700000000, 123.5, ["core", "dlc1"]);
        var values = new Dictionary<string, string> { ["gold"] = "250", ["quest"] = "done" };
        var data = new SaveData(meta, "<Scene />", values);

        byte[] bytes = SaveFile.Write(data);

        SaveMetadata readMeta = SaveFile.ReadMetadata(bytes, "slot1.wsav");
        Assert.Equal(2, readMeta.SchemaVersion);
        Assert.Equal("Chapter 1", readMeta.Title);
        Assert.Equal(123.5, readMeta.PlayTimeSeconds);
        Assert.Equal(["core", "dlc1"], readMeta.Mods);

        SaveData read = SaveFile.Read(bytes, "slot1.wsav");
        Assert.Equal("<Scene />", read.SceneXml);
        Assert.Equal("250", read.Values["gold"]);
        Assert.Equal("done", read.Values["quest"]);
    }

    [Fact]
    public void CorruptedPayloadFails()
    {
        byte[] bytes = SaveFile.Write(new SaveData(new SaveMetadata(1, "T", 0, 0, []), "", new Dictionary<string, string>()));
        bytes[^1] ^= 0xFF;
        Assert.ThrowsAny<ContentException>(() => SaveFile.Read(bytes, "corrupt.wsav"));
    }
}
