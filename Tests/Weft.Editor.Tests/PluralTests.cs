using Xunit;

namespace Weft.Editor.Tests;

public sealed class PluralTests
{
    [Theory]
    [InlineData(0, "0 files")]
    [InlineData(1, "1 file")]
    [InlineData(2, "2 files")]
    [InlineData(1234, "1234 files")]
    public void ACountTakesTheFormThatGoesWithIt(int count, string expected) => Assert.Equal(expected, Plural.Of(count, "file"));

    [Theory]
    [InlineData(1, "1 entity")]
    [InlineData(3, "3 entities")]
    public void AnIrregularPluralIsGiven(int count, string expected) => Assert.Equal(expected, Plural.Of(count, "entity", "entities"));
}
