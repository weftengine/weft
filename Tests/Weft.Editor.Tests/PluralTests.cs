using Xunit;

namespace Weft.Editor.Tests;

public sealed class PluralTests
{
    [Theory]
    [InlineData(0, "0 files")]
    [InlineData(1, "1 file")]
    [InlineData(2, "2 files")]
    public void ACountTakesTheFormThatGoesWithIt(int count, string expected) => Assert.Equal(expected, Plural.Of(count, "file"));

    [Fact]
    public void AnIrregularPluralIsGiven() => Assert.Equal("3 entities", Plural.Of(3, "entity", "entities"));
}
