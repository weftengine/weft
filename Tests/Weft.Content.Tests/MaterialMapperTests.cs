using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Materials;
using Xunit;

namespace Weft.Content.Tests;

public class MaterialMapperTests
{
    private static TextureData SolidTexture() => new("white", Weft.Core.Graphics.PixelFormat.R8G8B8A8Unorm, 1, 1, [[255, 255, 255, 255]], false, SamplerData.Default);

    [Fact]
    public void MapsFullBsdfParametersAndExtensions()
    {
        string xml = """
            <Material version="1" shader="res://shaders/lit.slang" alphaMode="mask" alphaCutoff="0.4" doubleSided="true">
              <Color name="baseColor" value="0.2 0.4 0.6 0.8"/>
              <Float name="metallic" value="0.9"/>
              <Float name="roughness" value="0.25"/>
              <Float name="normalScale" value="1.5"/>
              <Float name="occlusionStrength" value="0.7"/>
              <Vec3 name="emissive" value="1.5 0.5 0"/>
              <Bool name="unlit" value="true"/>
              <Float name="clearcoat" value="0.8"/>
              <Float name="clearcoatRoughness" value="0.1"/>
              <Float name="clearcoatNormalScale" value="0.6"/>
              <Color name="sheenColor" value="0.9 0.8 0.7 1"/>
              <Float name="sheenRoughness" value="0.35"/>
              <Float name="specular" value="0.5"/>
              <Color name="specularColor" value="0.3 0.6 0.9 1"/>
              <Float name="ior" value="1.8"/>
              <Float name="anisotropyStrength" value="0.75"/>
              <Float name="anisotropyRotation" value="1.2"/>
            </Material>
            """;

        ResolvedMaterial resolved = MaterialAsset.Parse(xml, "res://m.wmat").Resolve(new AssetDatabase(new VirtualFileSystem()), "res://m.wmat");
        (MaterialData data, List<TextureData> textures) = MaterialMapper.ToMaterialData(resolved, "m", new Dictionary<string, TextureData>());

        Assert.Empty(textures);
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 0.8f), data.BaseColorFactor);
        Assert.Equal(0.9f, data.MetallicFactor);
        Assert.Equal(0.25f, data.RoughnessFactor);
        Assert.Equal(1.5f, data.NormalScale);
        Assert.Equal(0.7f, data.OcclusionStrength);
        Assert.Equal(new Vector3(1.5f, 0.5f, 0f), data.EmissiveFactor);
        Assert.True(data.Unlit);
        Assert.Equal(AlphaMode.Mask, data.AlphaMode);
        Assert.Equal(0.4f, data.AlphaCutoff);
        Assert.True(data.DoubleSided);
        Assert.Equal(0.8f, data.ClearcoatFactor);
        Assert.Equal(0.1f, data.ClearcoatRoughnessFactor);
        Assert.Equal(0.6f, data.ClearcoatNormalScale);
        Assert.Equal(new Vector3(0.9f, 0.8f, 0.7f), data.SheenColorFactor);
        Assert.Equal(0.35f, data.SheenRoughnessFactor);
        Assert.Equal(0.5f, data.SpecularFactor);
        Assert.Equal(new Vector3(0.3f, 0.6f, 0.9f), data.SpecularColorFactor);
        Assert.Equal(1.8f, data.Ior);
        Assert.Equal(0.75f, data.AnisotropyStrength);
        Assert.Equal(1.2f, data.AnisotropyRotation);
    }

    [Fact]
    public void DefaultsMetallicAndRoughnessBasedOnMetallicRoughnessTexturePresence()
    {
        ResolvedMaterial resolved = MaterialAsset.Parse("<Material shader=\"res://shaders/lit.slang\"/>", "res://m.wmat")
            .Resolve(new AssetDatabase(new VirtualFileSystem()), "res://m.wmat");

        (MaterialData untextured, _) = MaterialMapper.ToMaterialData(resolved, "m", new Dictionary<string, TextureData>());
        Assert.Equal(0f, untextured.MetallicFactor);
        Assert.Equal(0.5f, untextured.RoughnessFactor);

        var textures = new Dictionary<string, TextureData> { ["metallicRoughness"] = SolidTexture() };
        (MaterialData textured, List<TextureData> uploaded) = MaterialMapper.ToMaterialData(resolved, "m", textures);
        Assert.Single(uploaded);
        Assert.Equal(1f, textured.MetallicFactor);
        Assert.Equal(1f, textured.RoughnessFactor);
        Assert.NotNull(textured.MetallicRoughnessTexture);
    }

    [Fact]
    public void TextureSlotsDeclareExpectedColorSpaces()
    {
        var byName = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (MaterialTextureSlot slot in MaterialMapper.TextureSlots)
        {
            byName[slot.Name] = slot.Srgb;
        }

        Assert.True(byName["baseColor"]);
        Assert.True(byName["emissive"]);
        Assert.True(byName["sheenColor"]);
        Assert.True(byName["specularColor"]);
        Assert.False(byName["metallicRoughness"]);
        Assert.False(byName["normal"]);
        Assert.False(byName["occlusion"]);
        Assert.False(byName["clearcoat"]);
        Assert.False(byName["anisotropy"]);
    }
}
