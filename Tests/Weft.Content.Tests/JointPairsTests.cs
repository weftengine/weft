using System.Linq;
using Weft.Content.Animation;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Which joints are the left and the right of each other.</summary>
public class JointPairsTests
{
    private static string[] PairsOf(string tree)
    {
        SkinData skin = HumanoidMapTests.Tree(tree);
        int[] pairs = JointPairs.Of(skin);
        Assert.All(pairs.Select((pair, i) => (pair, i)), p => Assert.Equal(p.i, pairs[p.pair]));
        return [.. pairs.Select((pair, i) => (pair, i)).Where(p => p.pair > p.i).Select(p => $"{skin.Joints[p.i].Name}={skin.Joints[p.pair].Name}")];
    }

    [Theory]
    [InlineData("mixamorig:LeftHand", "mixamorig:RightHand")]
    [InlineData("paw.L", "paw.R")]
    [InlineData("l_wing_02", "r_wing_02")]
    [InlineData("leftear", "rightear")]
    [InlineData("Bip01 L Toe0", "Bip01 R Toe0")]
    public void TheSidesOfAnyBodyAreFoundByName(string left, string right) => Assert.Equal([$"{left}={right}"], PairsOf($"root\n  {left}\n  middle\n  {right}\n  other_l"));

    [Fact]
    public void AJointWithoutAnotherSideIsItsOwn() => Assert.Empty(PairsOf("root\n  hand.L\n  hand\n  wing.R\n  tail"));

    [Fact]
    public void TwoOfOneNameMakeOnePair() => Assert.Equal(["hand.L=hand.R"], PairsOf("root\n  hand.L\n  hand_l\n  hand.R"));
}
