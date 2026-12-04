using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content;
using Weft.Content.Materials;

namespace Weft.Editor.Thumbnails;

/// <summary>
/// The model that stands for a material in its thumbnail: a sphere with the material's values. The renderer does not draw <c>.wmat</c> documents yet (it draws the materials of a model as they are in its <c>.wmdl</c>), so the
/// sphere is given the model material that the document's well-known names describe: the parameters <c>baseColor</c>, <c>metallic</c>, <c>roughness</c>, <c>normalScale</c>, <c>occlusionStrength</c>,
/// <c>emissive</c> and <c>unlit</c>, the textures of the same names (<c>baseColor</c>, <c>metallicRoughness</c>, <c>normal</c>, <c>occlusion</c>, <c>emissive</c>), and the alpha mode and the sidedness. Other
/// parameters belong to the shader template and cannot be shown. Pure: no files, no GPU.
/// </summary>
public static class MaterialPreviewModel
{
    /// <summary>The names of the textures a preview uses, in the order they are looked for.</summary>
    public static readonly IReadOnlyList<string> TextureNames = ["baseColor", "metallicRoughness", "normal", "occlusion", "emissive"];

    /// <summary>The radius of the sphere.</summary>
    public const float Radius = 0.5f;

    /// <summary>
    /// The sphere for <paramref name="material"/>. <paramref name="textures"/> are the decoded textures by their name in the document (<see cref="TextureNames"/>); a texture that is not in it (it did not load) is left out.
    /// What the document does not say is neutral: not metallic, rather smooth, white.
    /// </summary>
    public static ModelData Build(ResolvedMaterial material, string name, IReadOnlyDictionary<string, TextureData> textures)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(textures);

        var data = new List<TextureData>();
        TextureRef? Texture(string slot)
        {
            if (!textures.TryGetValue(slot, out TextureData? texture))
            {
                return null;
            }

            data.Add(texture);
            return new TextureRef(data.Count - 1, 0, Vector2.Zero, Vector2.One, 0f);
        }

        Vector4 baseColor = Vector4.One;
        if (material.Parameter("baseColor") is { } color)
        {
            baseColor = color.Type switch
            {
                MaterialParameterType.Color or MaterialParameterType.Vec4 => color.Value,
                MaterialParameterType.Vec3 => new Vector4(color.Value.X, color.Value.Y, color.Value.Z, 1f),
                _ => baseColor,
            };
        }

        var surface = new MaterialData
        {
            Name = name,
            BaseColorFactor = baseColor,
            BaseColorTexture = Texture("baseColor"),
            MetallicFactor = Float(material, "metallic", 0f),
            RoughnessFactor = Float(material, "roughness", 0.5f),
            MetallicRoughnessTexture = Texture("metallicRoughness"),
            NormalTexture = Texture("normal"),
            NormalScale = Float(material, "normalScale", 1f),
            OcclusionTexture = Texture("occlusion"),
            OcclusionStrength = Float(material, "occlusionStrength", 1f),
            EmissiveFactor = material.Parameter("emissive") is { Type: MaterialParameterType.Vec3 or MaterialParameterType.Color or MaterialParameterType.Vec4 } emissive
                ? new Vector3(emissive.Value.X, emissive.Value.Y, emissive.Value.Z)
                : Vector3.Zero,
            EmissiveTexture = Texture("emissive"),
            AlphaMode = material.AlphaMode,
            AlphaCutoff = material.AlphaCutoff,
            DoubleSided = material.DoubleSided,
            Unlit = material.Parameter("unlit") is { Type: MaterialParameterType.Bool } unlit && unlit.AsBool,
        };

        MeshData sphere = ProceduralMeshes.Sphere("Material preview", Radius, 48, 24, 0);
        return new ModelData
        {
            Name = name,
            Meshes = [sphere],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [surface],
            Textures = data,
            Lights = [],
            BoundsMin = sphere.BoundsMin,
            BoundsMax = sphere.BoundsMax,
        };
    }

    private static float Float(ResolvedMaterial material, string name, float fallback) =>
        material.Parameter(name) is { Type: MaterialParameterType.Float } parameter && float.IsFinite(parameter.AsFloat) ? parameter.AsFloat : fallback;
}
