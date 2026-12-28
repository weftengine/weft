using Weft.Editor.Inspector;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The words the inspector shows for names that come from code and data.</summary>
public sealed class FieldLabelsTests
{
    [Theory]
    [InlineData("enabled", "Enabled")]
    [InlineData("max_speed", "Max speed")]
    [InlineData("_hidden_value", "Hidden value")]
    [InlineData("CastsShadows", "Casts shadows")]
    [InlineData("UVScale", "UV scale")]
    [InlineData("max_FPS", "Max FPS")]
    [InlineData("Lod2Bias", "Lod2 bias")]
    [InlineData("IkGoal", "IK goal")]
    [InlineData("foot_ik", "Foot IK")]
    [InlineData("GiVolume", "GI volume")]
    [InlineData("MinEv100", "Min EV100")]
    [InlineData("GtaoRadius", "GTAO radius")]
    [InlineData("PbrNeutral", "PBR neutral")]
    [InlineData("PositionX", "Position X")]
    [InlineData("FOV", "FOV")]
    [InlineData("Density (kg/m³)", "Density (kg/m³)")]
    [InlineData("[3]", "[3]")]
    [InlineData("_", "_")]
    [InlineData("castsShadows##real_id", "Casts shadows##real_id")]
    public void ANameReadsAsWords(string name, string shown) => Assert.Equal(shown, FieldLabels.Humanize(name));

    [Theory]
    [InlineData("CameraComponent", "Camera")]
    [InlineData("MainCamera", "Main camera")]
    [InlineData("Component", "Component")]
    public void AComponentIsNotCalledOne(string name, string shown) => Assert.Equal(shown, FieldLabels.HumanizeComponent(name));

    [Theory]
    [InlineData("CastsShadows", "Casts shadows")]
    [InlineData("head|leg", "Head, Leg")]
    [InlineData("129", "129")]
    public void AnEnumValueReadsAsWords(string name, string shown) => Assert.Equal(shown, FieldLabels.HumanizeEnum(name));
}
