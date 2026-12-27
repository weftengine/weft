using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Assets;

namespace Weft.Content.Materials;

/// <summary>One well-known texture slot of a <c>.wmat</c> material and whether its image is authored in sRGB.</summary>
/// <param name="Name">The texture name in the <c>.wmat</c> document.</param>
/// <param name="Srgb">True for color textures (baseColor, emissive, sheenColor, specularColor); false for linear data maps.</param>
public readonly record struct MaterialTextureSlot(string Name, bool Srgb);

/// <summary>
/// Converts a <see cref="ResolvedMaterial"/> (parameters and loaded textures) into a <see cref="MaterialData"/> for the renderer's unified BSDF.
/// Shared by the runtime <c>MaterialLibrary</c> and the editor's material preview.
/// </summary>
public static class MaterialMapper
{
    /// <summary>All well-known BSDF texture slots in a <c>.wmat</c> material, with their color-space convention.</summary>
    public static IReadOnlyList<MaterialTextureSlot> TextureSlots { get; } =
    [
        new("baseColor", true),
        new("metallicRoughness", false),
        new("normal", false),
        new("occlusion", false),
        new("emissive", true),
        new("clearcoat", false),
        new("clearcoatRoughness", false),
        new("clearcoatNormal", false),
        new("sheenColor", true),
        new("sheenRoughness", false),
        new("specular", false),
        new("specularColor", true),
        new("anisotropy", false),
    ];

    /// <summary>Whether the image of the texture slot called <paramref name="slot"/> is authored in sRGB (<see cref="TextureSlots"/>): the one rule for every place that loads a material's textures.</summary>
    public static bool IsSrgb(string slot)
    {
        foreach (MaterialTextureSlot known in TextureSlots)
        {
            if (known.Name == slot)
            {
                return known.Srgb;
            }
        }

        return false;
    }

    /// <summary>
    /// Maps <paramref name="resolved"/> and its loaded <paramref name="textures"/> (keyed by slot name from <see cref="TextureSlots"/>) into a <see cref="MaterialData"/> and its ordered texture list.
    /// </summary>
    /// <typeparam name="T">What stands for a loaded texture: a <see cref="TextureData"/>, or what the caller keeps it as.</typeparam>
    public static (MaterialData Material, List<T> Textures) ToMaterialData<T>(
        ResolvedMaterial resolved,
        string name,
        IReadOnlyDictionary<string, T> textures)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(textures);

        var data = new List<T>();
        TextureRef? Texture(string slot)
        {
            if (!textures.TryGetValue(slot, out T? texture))
            {
                return null;
            }

            data.Add(texture);
            return new TextureRef(data.Count - 1, 0, Vector2.Zero, Vector2.One, 0f);
        }

        TextureRef? metallicRoughness = Texture("metallicRoughness");
        Vector4 baseColor = Color4(resolved, "baseColor", Vector4.One);
        float defaultMetallic = metallicRoughness is null ? 0f : 1f;
        float defaultRoughness = metallicRoughness is null ? 0.5f : 1f;

        var material = new MaterialData
        {
            Name = name,
            BaseColorFactor = baseColor,
            BaseColorTexture = Texture("baseColor"),
            MetallicFactor = Math.Clamp(Float(resolved, "metallic", defaultMetallic), 0f, 1f),
            RoughnessFactor = Math.Clamp(Float(resolved, "roughness", defaultRoughness), 0f, 1f),
            MetallicRoughnessTexture = metallicRoughness,
            NormalTexture = Texture("normal"),
            NormalScale = MathF.Max(Float(resolved, "normalScale", 1f), 0f),
            OcclusionTexture = Texture("occlusion"),
            OcclusionStrength = Math.Clamp(Float(resolved, "occlusionStrength", 1f), 0f, 1f),
            EmissiveFactor = Vector3.Max(Color3(resolved, "emissive", Vector3.Zero), Vector3.Zero),
            EmissiveTexture = Texture("emissive"),
            AlphaMode = resolved.AlphaMode,
            AlphaCutoff = Math.Clamp(float.IsFinite(resolved.AlphaCutoff) ? resolved.AlphaCutoff : MaterialAsset.DefaultAlphaCutoff, 0f, 1f),
            DoubleSided = resolved.DoubleSided,
            Unlit = Bool(resolved, "unlit", false),
            ClearcoatFactor = Math.Clamp(Float(resolved, "clearcoat", 0f), 0f, 1f),
            ClearcoatTexture = Texture("clearcoat"),
            ClearcoatRoughnessFactor = Math.Clamp(Float(resolved, "clearcoatRoughness", 0f), 0f, 1f),
            ClearcoatRoughnessTexture = Texture("clearcoatRoughness"),
            ClearcoatNormalTexture = Texture("clearcoatNormal"),
            ClearcoatNormalScale = MathF.Max(Float(resolved, "clearcoatNormalScale", 1f), 0f),
            SheenColorFactor = Vector3.Max(Color3(resolved, "sheenColor", Vector3.Zero), Vector3.Zero),
            SheenColorTexture = Texture("sheenColor"),
            SheenRoughnessFactor = Math.Clamp(Float(resolved, "sheenRoughness", 0f), 0f, 1f),
            SheenRoughnessTexture = Texture("sheenRoughness"),
            SpecularFactor = Math.Clamp(Float(resolved, "specular", 1f), 0f, 1f),
            SpecularTexture = Texture("specular"),
            SpecularColorFactor = Vector3.Max(Color3(resolved, "specularColor", Vector3.One), Vector3.Zero),
            SpecularColorTexture = Texture("specularColor"),
            Ior = Math.Clamp(Float(resolved, "ior", 1.5f), 1f, 3f),
            AnisotropyStrength = Math.Clamp(Float(resolved, "anisotropyStrength", 0f), 0f, 1f),
            AnisotropyRotation = Float(resolved, "anisotropyRotation", 0f),
            AnisotropyTexture = Texture("anisotropy"),
        };

        return (material, data);
    }

    /// <summary>
    /// Converts a <see cref="MaterialData"/> (from an imported model) into a <see cref="MaterialAsset"/> document using the built-in PBR BSDF, resolving each referenced texture index via
    /// <paramref name="resolveTexture"/>.
    /// </summary>
    public static MaterialAsset FromMaterialData(MaterialData material, AssetUid uid, Func<int, AssetRef> resolveTexture)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(resolveTexture);

        var parameters = new List<MaterialParameter>
        {
            MaterialParameter.Color("baseColor", material.BaseColorFactor),
            MaterialParameter.Float("metallic", material.MetallicFactor),
            MaterialParameter.Float("roughness", material.RoughnessFactor),
        };

        if (material.NormalScale != 1f) parameters.Add(MaterialParameter.Float("normalScale", material.NormalScale));
        if (material.OcclusionStrength != 1f) parameters.Add(MaterialParameter.Float("occlusionStrength", material.OcclusionStrength));
        if (material.EmissiveFactor != Vector3.Zero) parameters.Add(MaterialParameter.Vec3("emissive", material.EmissiveFactor));
        if (material.Unlit) parameters.Add(MaterialParameter.Bool("unlit", true));
        if (material.ClearcoatFactor != 0f) parameters.Add(MaterialParameter.Float("clearcoat", material.ClearcoatFactor));
        if (material.ClearcoatRoughnessFactor != 0f) parameters.Add(MaterialParameter.Float("clearcoatRoughness", material.ClearcoatRoughnessFactor));
        if (material.ClearcoatNormalScale != 1f) parameters.Add(MaterialParameter.Float("clearcoatNormalScale", material.ClearcoatNormalScale));
        if (material.SheenColorFactor != Vector3.Zero) parameters.Add(MaterialParameter.Vec3("sheenColor", material.SheenColorFactor));
        if (material.SheenRoughnessFactor != 0f) parameters.Add(MaterialParameter.Float("sheenRoughness", material.SheenRoughnessFactor));
        if (material.SpecularFactor != 1f) parameters.Add(MaterialParameter.Float("specular", material.SpecularFactor));
        if (material.SpecularColorFactor != Vector3.One) parameters.Add(MaterialParameter.Vec3("specularColor", material.SpecularColorFactor));
        if (material.Ior != MaterialData.DefaultIor) parameters.Add(MaterialParameter.Float("ior", material.Ior));
        if (material.AnisotropyStrength != 0f) parameters.Add(MaterialParameter.Float("anisotropyStrength", material.AnisotropyStrength));
        if (material.AnisotropyRotation != 0f) parameters.Add(MaterialParameter.Float("anisotropyRotation", material.AnisotropyRotation));

        var textures = new List<MaterialTexture>();
        void AddTex(string slot, TextureRef? texRef)
        {
            if (texRef is { } r)
            {
                textures.Add(new MaterialTexture(slot, resolveTexture(r.Texture)));
            }
        }

        AddTex("baseColor", material.BaseColorTexture);
        AddTex("metallicRoughness", material.MetallicRoughnessTexture);
        AddTex("normal", material.NormalTexture);
        AddTex("occlusion", material.OcclusionTexture);
        AddTex("emissive", material.EmissiveTexture);
        AddTex("clearcoat", material.ClearcoatTexture);
        AddTex("clearcoatRoughness", material.ClearcoatRoughnessTexture);
        AddTex("clearcoatNormal", material.ClearcoatNormalTexture);
        AddTex("sheenColor", material.SheenColorTexture);
        AddTex("sheenRoughness", material.SheenRoughnessTexture);
        AddTex("specular", material.SpecularTexture);
        AddTex("specularColor", material.SpecularColorTexture);
        AddTex("anisotropy", material.AnisotropyTexture);

        return new MaterialAsset
        {
            Uid = uid,
            AlphaMode = material.AlphaMode == AlphaMode.Opaque ? null : material.AlphaMode,
            AlphaCutoff = material.AlphaMode == AlphaMode.Mask && material.AlphaCutoff != MaterialAsset.DefaultAlphaCutoff ? material.AlphaCutoff : null,
            DoubleSided = material.DoubleSided ? true : null,
            Parameters = parameters,
            Textures = textures,
        };
    }

    private static float Float(ResolvedMaterial material, string name, float fallback) =>
        material.Parameter(name) is { Type: MaterialParameterType.Float } parameter && float.IsFinite(parameter.AsFloat) ? parameter.AsFloat : fallback;

    private static bool Bool(ResolvedMaterial material, string name, bool fallback) =>
        material.Parameter(name) is { Type: MaterialParameterType.Bool } parameter ? parameter.AsBool : fallback;

    private static Vector4 Color4(ResolvedMaterial material, string name, Vector4 fallback)
    {
        if (material.Parameter(name) is not { } parameter)
        {
            return fallback;
        }

        Vector4 value = parameter.Type switch
        {
            MaterialParameterType.Color or MaterialParameterType.Vec4 => parameter.Value,
            MaterialParameterType.Vec3 => new Vector4(parameter.Value.X, parameter.Value.Y, parameter.Value.Z, 1f),
            _ => fallback,
        };
        return Finite(value, fallback);
    }

    private static Vector3 Color3(ResolvedMaterial material, string name, Vector3 fallback)
    {
        if (material.Parameter(name) is not { } parameter)
        {
            return fallback;
        }

        if (parameter.Type is not (MaterialParameterType.Vec3 or MaterialParameterType.Color or MaterialParameterType.Vec4))
        {
            return fallback;
        }

        var value = new Vector3(parameter.Value.X, parameter.Value.Y, parameter.Value.Z);
        return float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) ? value : fallback;
    }

    private static Vector4 Finite(Vector4 value, Vector4 fallback) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W) ? value : fallback;
}
