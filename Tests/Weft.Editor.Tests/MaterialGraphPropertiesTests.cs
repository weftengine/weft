using Weft.Editor.Panels;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The text of a number property of a node in the material graph editor: read with the node type's default as the fallback, written so that it reads back the same.</summary>
public sealed class MaterialGraphPropertiesTests
{
    [Fact]
    public void NumbersAreReadWithTheDefaultForWhatIsMissingOrUnreadable()
    {
        Assert.Equal([0.25f, 2f, 3f], MaterialGraphProperties.ParseFloats("0.25 2 3", [0f, 0f, 0f]));
        Assert.Equal([0.25f, 9f], MaterialGraphProperties.ParseFloats("0.25", [0f, 9f]));            // the second is missing
        Assert.Equal([0.5f], MaterialGraphProperties.ParseFloats("abc", [0.5f]));                   // not a number
        Assert.Equal([1f, 1f, 1f, 1f], MaterialGraphProperties.ParseFloats("", [1f, 1f, 1f, 1f]));
        Assert.Equal([1f, 2f], MaterialGraphProperties.ParseFloats("1  2   3 4", [0f, 0f]));         // more than the widget has: ignored
        Assert.Equal([1.5f], MaterialGraphProperties.ParseFloats("1.5", [0f]));
    }

    [Fact]
    public void NumbersAreWrittenWithTheInvariantCultureAndReadBackTheSame()
    {
        float[] values = [0.1f, -2.5f, 1e-5f, 123456.79f];
        string text = MaterialGraphProperties.FormatFloats(values);

        Assert.DoesNotContain(',', text);
        Assert.Equal(values, MaterialGraphProperties.ParseFloats(text, new float[4]));
    }
}
