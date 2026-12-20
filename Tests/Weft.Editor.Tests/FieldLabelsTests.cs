using Weft.Editor.Inspector;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The words the inspector shows for names that come from code and data.</summary>
public sealed class FieldLabelsTests
{
    [Theory]
    [InlineData("enabled", "Enabled")]
    [InlineData("speed", "Speed")]
    [InlineData("max_speed", "Max speed")]
    [InlineData("_hidden_value", "Hidden value")]
    [InlineData("__x", "X")]
    [InlineData("CastsShadows", "Casts shadows")]
    [InlineData("InnerCone", "Inner cone")]
    [InlineData("WorldTransform", "World transform")]
    [InlineData("castsShadows", "Casts shadows")]
    [InlineData("BaseGameNewScript", "Base game new script")]
    [InlineData("UVScale", "UV scale")]
    [InlineData("MaxFPS", "Max FPS")]
    [InlineData("max_FPS", "Max FPS")]
    [InlineData("Lod2Bias", "Lod2 bias")]
    [InlineData("lod2", "Lod2")]
    [InlineData("PositionX", "Position X")]
    [InlineData("Intensity", "Intensity")]
    [InlineData("FOV", "FOV")]
    [InlineData("Casts shadows", "Casts shadows")]
    [InlineData("alpha mode", "Alpha mode")]
    [InlineData("Density (kg/m³)", "Density (kg/m³)")]
    [InlineData("shadowBias value", "ShadowBias value")]
    [InlineData("[3]", "[3]")]
    [InlineData("(none)", "(none)")]
    [InlineData("", "")]
    [InlineData("_", "_")]
    [InlineData("castsShadows##real_id", "Casts shadows##real_id")]
    public void ANameReadsAsWords(string name, string shown) => Assert.Equal(shown, FieldLabels.Humanize(name));

    [Theory]
    [InlineData("point", "Point")]
    [InlineData("CastsShadows", "Casts shadows")]
    [InlineData("head|leg", "Head, Leg")]
    [InlineData("None", "None")]
    [InlineData("129", "129")]
    public void AnEnumValueReadsAsWords(string name, string shown) => Assert.Equal(shown, FieldLabels.HumanizeEnum(name));
}
