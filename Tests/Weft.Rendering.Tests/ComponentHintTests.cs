using System.Linq;
using System.Runtime.CompilerServices;
using Weft.Reflection;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>What the registry says about the light component, for inspectors: its colour is a colour and its kind names an enum. No GPU.</summary>
public class ComponentHintTests
{
    private static ComponentInfo LightInfo()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(Light).Module.ModuleHandle);
        return TypeRegistry.GetComponent<Light>();
    }

    [Fact]
    public void TheColorOfALightIsAColor()
    {
        FieldDef color = LightInfo().FindField("Color")!;
        Assert.Equal(FieldKind.Vector3, color.Kind);
        Assert.True(color.Meta!.Color);
        Assert.Equal("Light", color.Meta.Category);   // the other hints stay
        Assert.False(LightInfo().FindField("Intensity")!.Meta!.Color);
    }

    [Fact]
    public void TheKindOfALightNamesItsEnumAndStaysAByte()
    {
        FieldDef kind = LightInfo().FindField("Kind")!;
        Assert.Equal(FieldKind.UInt8, kind.Kind);
        Assert.Equal("LightKind", kind.Enum);

        EnumInfo info = TypeRegistry.GetEnum(kind.Enum!);
        Assert.False(info.IsFlags);
        Assert.Equal([("directional", 0L), ("point", 1L), ("spot", 2L)], info.Members.Select(m => (m.Name, m.Value)));
        Assert.Equal("point", info.GetName(Light.Point(default, 1).Kind));   // what the helpers store is a member
    }

    [Fact]
    public void TheExposureModeAndTheToneMapperOfThePostProcessNameTheirEnumsAndStayBytes()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(PostProcess).Module.ModuleHandle);
        ComponentInfo post = TypeRegistry.GetComponent<PostProcess>();

        FieldDef mode = post.FindField("ExposureMode")!;
        Assert.Equal(FieldKind.UInt8, mode.Kind);
        Assert.Equal("ExposureMode", mode.Enum);
        Assert.Equal("Exposure", mode.Meta!.Category);
        Assert.Equal([("auto", 0L), ("fixed", 1L), ("camera", 2L)], TypeRegistry.GetEnum(mode.Enum!).Members.Select(m => (m.Name, m.Value)));

        FieldDef tonemapper = post.FindField("Tonemapper")!;
        Assert.Equal(FieldKind.UInt8, tonemapper.Kind);
        Assert.Equal("Tonemapper", tonemapper.Enum);
        Assert.Equal("Tone mapping", tonemapper.Meta!.Category);
        Assert.Equal([("gt7", 0L), ("pbr_neutral", 1L)], TypeRegistry.GetEnum(tonemapper.Enum!).Members.Select(m => (m.Name, m.Value)));

        // Zero is what a scene that says nothing holds: automatic exposure and GT7.
        Assert.Equal(ExposureMode.Auto, (ExposureMode)default(PostProcess).ExposureMode);
        Assert.Equal(Tonemapper.Gt7, (Tonemapper)default(PostProcess).Tonemapper);
        Assert.Equal(0, PostProcess.Default.ExposureMode);
    }
}
