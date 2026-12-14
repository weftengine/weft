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

        (MaterialData surface, List<TextureData> data) = MaterialMapper.ToMaterialData(material, name, textures);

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
}
