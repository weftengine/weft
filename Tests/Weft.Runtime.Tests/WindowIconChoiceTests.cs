using Weft.Content.Packages;
using Xunit;

namespace Weft.Runtime.Tests;

public class WindowIconChoiceTests
{
    private static GameManifest Manifest(bool icon)
    {
        string body = icon ? "<Icon path=\"art/icon.png\"/>" : string.Empty;
        Assert.True(GameManifest.TryParse($"<Game name=\"Fixture Game\" organization=\"Test Studio\" version=\"1.0.0\" executable=\"FixtureGame\" identifier=\"org.test.fixturegame\">{body}</Game>", "game.wgam", out GameManifest? manifest, out var problems), string.Join(", ", problems));
        return manifest!;
    }

    [Fact]
    public void AGamesOwnIconAlwaysWins()
    {
        Assert.Equal(WindowIconSource.GameFile, WindowIconChoice.Choose(Manifest(icon: true), shipped: false));
        Assert.Equal(WindowIconSource.GameFile, WindowIconChoice.Choose(Manifest(icon: true), shipped: true));
    }

    [Fact]
    public void ADevelopmentRunWithoutAnIconShowsTheEngineMark()
    {
        Assert.Equal(WindowIconSource.EngineMark, WindowIconChoice.Choose(Manifest(icon: false), shipped: false));
        Assert.Equal(WindowIconSource.EngineMark, WindowIconChoice.Choose(null, shipped: false)); // --run of a script, a game folder without a manifest
    }

    [Fact]
    public void AShippedGameWithoutAnIconKeepsTheSystemDefault()
    {
        Assert.Equal(WindowIconSource.None, WindowIconChoice.Choose(Manifest(icon: false), shipped: true));
    }
}
