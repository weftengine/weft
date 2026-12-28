using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Core.Assets;

namespace Weft.Content;

/// <summary>The vertex the renderer pulls from a buffer: 56 bytes, the same layout in Slang.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct Vertex
{
    public Vector3 Position;
    public Vector3 Normal;

    /// <summary>xyz is the tangent, w is the handedness (±1) of the bitangent.</summary>
    public Vector4 Tangent;

    /// <summary>The first set of texture coordinates (<c>TEXCOORD_0</c>).</summary>
    public Vector2 Uv0;

    /// <summary>The second set (<c>TEXCOORD_1</c>), which a material's texture reads when its <c>texCoord</c> is 1 (an ambient occlusion map, a light map); the first set's when the file has none.</summary>
    public Vector2 Uv1;
}

public enum AlphaMode
{
    Opaque,
    Mask,
    Blend,
}

/// <summary>A reference from a material to a texture of the model, with glTF's <c>KHR_texture_transform</c>.</summary>
public readonly record struct TextureRef(int Texture, int TexCoord, Vector2 Offset, Vector2 Scale, float Rotation)
{
    public bool HasTransform => Offset != Vector2.Zero || Scale != Vector2.One || Rotation != 0f;
}

/// <summary>glTF's metallic-roughness material.</summary>
public sealed class MaterialData
{
    public string Name { get; init; } = "";

    public Vector4 BaseColorFactor { get; init; } = Vector4.One;

    public TextureRef? BaseColorTexture { get; init; }

    public float MetallicFactor { get; init; } = 1f;

    public float RoughnessFactor { get; init; } = 1f;

    /// <summary>Roughness in green, metalness in blue.</summary>
    public TextureRef? MetallicRoughnessTexture { get; init; }

    public TextureRef? NormalTexture { get; init; }

    public float NormalScale { get; init; } = 1f;

    /// <summary>Ambient occlusion in red.</summary>
    public TextureRef? OcclusionTexture { get; init; }

    public float OcclusionStrength { get; init; } = 1f;

    /// <summary>Emitted color, already multiplied by <c>KHR_materials_emissive_strength</c>.</summary>
    public Vector3 EmissiveFactor { get; init; }

    public TextureRef? EmissiveTexture { get; init; }

    public AlphaMode AlphaMode { get; init; }

    public float AlphaCutoff { get; init; } = 0.5f;

    public bool DoubleSided { get; init; }

    /// <summary><c>KHR_materials_unlit</c>: shown as the base color, without lighting.</summary>
    public bool Unlit { get; init; }

    // ---- KHR_materials_clearcoat --------------------------------------------------------------------------------------------------

    /// <summary>The weight of the clear layer over the material, 0 (none: the default) to 1.</summary>
    public float ClearcoatFactor { get; init; }

    /// <summary>The clearcoat's weight in red, multiplied by <see cref="ClearcoatFactor"/>.</summary>
    public TextureRef? ClearcoatTexture { get; init; }

    /// <summary>The clearcoat's perceptual roughness, 0 to 1.</summary>
    public float ClearcoatRoughnessFactor { get; init; }

    /// <summary>The clearcoat's roughness in green, multiplied by <see cref="ClearcoatRoughnessFactor"/>.</summary>
    public TextureRef? ClearcoatRoughnessTexture { get; init; }

    /// <summary>A tangent-space normal map for the clearcoat alone; without it the clearcoat is as smooth as the mesh (its geometric normal), whatever the base layer's normal map says.</summary>
    public TextureRef? ClearcoatNormalTexture { get; init; }

    /// <summary>The scale of the xy of <see cref="ClearcoatNormalTexture"/>.</summary>
    public float ClearcoatNormalScale { get; init; } = 1f;

    // ---- KHR_materials_sheen ------------------------------------------------------------------------------------------------------

    /// <summary>The colour of the sheen layer, linear, 0 or more (black: no sheen, the default).</summary>
    public Vector3 SheenColorFactor { get; init; }

    /// <summary>The sheen colour in red, green and blue (sRGB), multiplied by <see cref="SheenColorFactor"/>.</summary>
    public TextureRef? SheenColorTexture { get; init; }

    /// <summary>The sheen's perceptual roughness, 0 to 1 (the renderer keeps it above a small minimum).</summary>
    public float SheenRoughnessFactor { get; init; }

    /// <summary>The sheen's roughness in alpha, multiplied by <see cref="SheenRoughnessFactor"/>.</summary>
    public TextureRef? SheenRoughnessTexture { get; init; }

    // ---- KHR_materials_specular and KHR_materials_ior -------------------------------------------------------------------------------

    /// <summary>The strength of the dielectric's reflection, 0 to 1 (the default 1 is the plain material).</summary>
    public float SpecularFactor { get; init; } = 1f;

    /// <summary>The strength in alpha, multiplied by <see cref="SpecularFactor"/>.</summary>
    public TextureRef? SpecularTexture { get; init; }

    /// <summary>The colour the dielectric's reflection at normal incidence is multiplied by, linear, 0 or more (white by default).</summary>
    public Vector3 SpecularColorFactor { get; init; } = Vector3.One;

    /// <summary>The colour in red, green and blue (sRGB), multiplied by <see cref="SpecularColorFactor"/>.</summary>
    public TextureRef? SpecularColorTexture { get; init; }

    /// <summary>The index of refraction (<c>KHR_materials_ior</c>), 1 or more: 1.5 by default, which is a reflectance of 4 % at normal incidence.</summary>
    public float Ior { get; init; } = DefaultIor;

    /// <summary>The index of refraction of a material without <c>KHR_materials_ior</c>.</summary>
    public const float DefaultIor = 1.5f;

    // ---- KHR_materials_anisotropy -------------------------------------------------------------------------------------------------

    /// <summary>The strength of the anisotropy of the specular lobe, 0 (isotropic: the default) to 1.</summary>
    public float AnisotropyStrength { get; init; }

    /// <summary>The angle in radians of the lobe's long direction, counter-clockwise from the tangent.</summary>
    public float AnisotropyRotation { get; init; }

    /// <summary>A map of the direction (red and green, as a tangent-space vector) and a multiplier of the strength (blue); linear.</summary>
    public TextureRef? AnisotropyTexture { get; init; }

    /// <summary>Whether the material has a clearcoat layer.</summary>
    public bool HasClearcoat => ClearcoatFactor > 0f;

    /// <summary>Whether the material has a sheen layer.</summary>
    public bool HasSheen => SheenColorFactor.X > 0f || SheenColorFactor.Y > 0f || SheenColorFactor.Z > 0f;

    /// <summary>Whether the material has an anisotropic specular lobe.</summary>
    public bool HasAnisotropy => AnisotropyStrength > 0f;

    /// <summary>Whether the specular colour, weight or index of refraction is not the default (a reflectance of 4 %, white, at full weight).</summary>
    public bool HasSpecularOverride => SpecularFactor != 1f || SpecularColorFactor != Vector3.One || SpecularTexture is not null || SpecularColorTexture is not null || Ior != DefaultIor;

    /// <summary>Whether a mesh drawn with the material needs tangents: a normal map (of the base or of the clearcoat), or an anisotropic lobe.</summary>
    public bool NeedsTangents => NormalTexture is not null || (HasClearcoat && ClearcoatNormalTexture is not null) || HasAnisotropy;

    /// <summary>Every texture the material uses, with whether it holds a normal map or another map of directions (the anisotropy's, which is stored like a normal map: the encoding keeps directions accurate): for the importer and the file writer.</summary>
    public IEnumerable<(TextureRef Reference, bool IsNormalMap)> TextureReferences()
    {
        (TextureRef? Reference, bool Normal)[] all =
        [
            (BaseColorTexture, false), (MetallicRoughnessTexture, false), (NormalTexture, true), (OcclusionTexture, false), (EmissiveTexture, false),
            (ClearcoatTexture, false), (ClearcoatRoughnessTexture, false), (ClearcoatNormalTexture, true), (SheenColorTexture, false), (SheenRoughnessTexture, false),
            (SpecularTexture, false), (SpecularColorTexture, false), (AnisotropyTexture, true),
        ];
        foreach ((TextureRef? reference, bool normal) in all)
        {
            if (reference is { } r)
            {
                yield return (r, normal);
            }
        }
    }
}

/// <summary>One glTF primitive: triangles with one material.</summary>
public sealed class MeshData(string name, Vertex[] vertices, uint[] indices, int materialIndex, Vector3 boundsMin, Vector3 boundsMax)
{
    public string Name { get; } = name;

    public Vertex[] Vertices { get; } = vertices;

    public uint[] Indices { get; } = indices;

    public int MaterialIndex { get; } = materialIndex;

    public Vector3 BoundsMin { get; } = boundsMin;

    public Vector3 BoundsMax { get; } = boundsMax;

    /// <summary>Optional per-vertex skinning weights (same length as <see cref="Vertices"/>).</summary>
    public SkinVertex[]? SkinVertices { get; init; }

    /// <summary>Optional morph targets (blend shapes) for this primitive.</summary>
    public IReadOnlyList<MorphTargetData>? MorphTargets { get; init; }

    /// <summary>Optional default morph target weights.</summary>
    public float[]? DefaultMorphWeights { get; init; }

    /// <summary>
    /// The mesh's levels of detail as clusters of triangles (<see cref="ClusterLod"/>): a static mesh of more than <see cref="ClusterLod.MinMeshTriangles"/> triangles read with <see cref="ContentOptions.BuildClusters"/> has
    /// them (its <see cref="Indices"/> are then in the order of its level-0 clusters); null otherwise.
    /// </summary>
    public ClusterHierarchy? Clusters { get; init; }
}

/// <summary>A mesh placed in the world by the scene's node hierarchy.</summary>
public readonly record struct MeshInstance(int Mesh, Matrix4x4 World, int SkinIndex = -1);

/// <summary>A node of the source file, whether it draws something or not: what a socket can be put on by name.</summary>
/// <param name="Name">Its name.</param>
/// <param name="World">Where it is in the model, at rest.</param>
/// <param name="Joint">The joint of the model's skeleton that it is or hangs from, or -1.</param>
public readonly record struct ModelNode(string Name, Matrix4x4 World, int Joint);

/// <summary>The kind of a light. A byte, which is what <c>Light.Kind</c> (a one-byte component field) holds.</summary>
public enum LightKind : byte
{
    Directional,
    Point,
    Spot,
}

/// <summary>A <c>KHR_lights_punctual</c> light in world space. Intensity is in lux (directional) or candela (point and spot), as glTF defines it.</summary>
public sealed record LightData(string Name, LightKind Kind, Vector3 Color, float Intensity, float Range, float InnerConeAngle, float OuterConeAngle, Vector3 Position, Vector3 Direction);

/// <summary>A glTF file, flattened: the meshes the default scene uses, where they are, their materials and textures, and its lights.</summary>
public sealed class ModelData
{
    /// <summary>How deep the nodes of a model, and so the joints of a skeleton, may be inside each other. What goes through them does it by recursion.</summary>
    public const int MaxDepth = 1024;

    public required string Name { get; init; }

    public required IReadOnlyList<MeshData> Meshes { get; init; }

    public required IReadOnlyList<MeshInstance> Instances { get; init; }

    public required IReadOnlyList<MaterialData> Materials { get; init; }

    public required IReadOnlyList<TextureData> Textures { get; init; }

    public required IReadOnlyList<LightData> Lights { get; init; }

    /// <summary>The box around every instance, in world space.</summary>
    public required Vector3 BoundsMin { get; init; }

    public required Vector3 BoundsMax { get; init; }

    /// <summary>The box around <paramref name="instances"/> of <paramref name="meshes"/>, around their vertices: the box of a mesh that is turned would be much larger than what is in it. Zeros for none.</summary>
    public static (Vector3 Min, Vector3 Max) Measure(IReadOnlyList<MeshData> meshes, IReadOnlyList<MeshInstance> instances)
    {
        ArgumentNullException.ThrowIfNull(meshes);
        ArgumentNullException.ThrowIfNull(instances);
        if (instances.Count == 0)
        {
            return default;
        }

        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        foreach (MeshInstance instance in instances)
        {
            MeshData mesh = meshes[instance.Mesh];
            if (KeepsAxes(instance.World))
            {
                // A box stays a box: its corners say it.
                Add(Vector3.Transform(mesh.BoundsMin, instance.World));
                Add(Vector3.Transform(mesh.BoundsMax, instance.World));
                continue;
            }

            foreach (ref readonly Vertex vertex in mesh.Vertices.AsSpan())
            {
                Add(Vector3.Transform(vertex.Position, instance.World));
            }
        }

        return (min, max);

        void Add(Vector3 point)
        {
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
    }

    // Whether a transform only moves and scales, with no turn at all.
    private static bool KeepsAxes(in Matrix4x4 m) => m.M12 == 0f && m.M13 == 0f && m.M21 == 0f && m.M23 == 0f && m.M31 == 0f && m.M32 == 0f;

    /// <summary>The model's skeleton: empty, or one skin with the joints of all the skins of the file (<see cref="GltfLoader"/>), which is the one that is posed and drawn.</summary>
    public IReadOnlyList<SkinData> Skins { get; init; } = [];

    /// <summary>Animation clips in the model.</summary>
    public IReadOnlyList<AnimationClipData> Animations { get; init; } = [];

    /// <summary>
    /// The attachment points of an imported model (<c>&lt;Socket/&gt;</c> in its <c>.wimp</c>): a name, the joint it follows (or none, for a place in the model) and where it is from it, in metres and along the axes of the joint. Empty for
    /// a glTF file that is read as it is.
    /// </summary>
    public IReadOnlyList<ImportSocket> Sockets { get; init; } = [];

    /// <summary>The skeleton (<c>.wskl</c>) that an imported model shares with others (<c>skeleton</c> in its <c>.wimp</c>), or the empty reference.</summary>
    public AssetRef Skeleton { get; init; }

    /// <summary>The nodes of a glTF file that have a name; empty for an imported model, which has no use for them.</summary>
    public IReadOnlyList<ModelNode> Nodes { get; init; } = [];

    /// <summary>
    /// The images of the textures when the model was read with <see cref="ContentOptions.DeferTextures"/>, one for each entry of <see cref="Textures"/> (which are then only names, colour spaces and samplers, with no pixels):
    /// the importer decodes and encodes them a few at a time, so that a model with dozens of 4K images is never in memory all at once. Empty otherwise.
    /// </summary>
    public IReadOnlyList<DeferredTexture> DeferredTextures { get; init; } = [];
}

/// <summary>An image of a glTF that has not been decoded: what <see cref="ContentOptions.DeferTextures"/> leaves for the importer.</summary>
/// <param name="Name">The name of the image (what the texture is called).</param>
/// <param name="Srgb">Whether the colours are sRGB.</param>
/// <param name="Sampler">How the texture is sampled.</param>
/// <param name="Read">Reads the file of the image (a PNG, a JPEG or a KTX 2 file). It may be called from any thread, once or more.</param>
public sealed record DeferredTexture(string Name, bool Srgb, SamplerData Sampler, Func<byte[]> Read);

public sealed class ContentOptions
{
    /// <summary>The compressed texture formats the GPU samples; Basis textures are transcoded to one of them.</summary>
    public TextureCaps TextureCaps { get; set; }

    /// <summary>Builds a mip chain for PNG and JPEG textures.</summary>
    public bool GenerateMips { get; set; } = true;

    /// <summary>The longest side a PNG or JPEG texture of the model may keep, in pixels: a bigger one is made smaller (<see cref="ImageDecoder.Downscale"/>) as it is decoded, before its mips are built. 0, the default, keeps every texture at the size it has.</summary>
    public int MaxTextureSize { get; set; }

    /// <summary>
    /// Leaves the images of the textures undecoded (<see cref="ModelData.DeferredTextures"/>): <see cref="ModelData.Textures"/> then has an empty texture for each, with its name, colour space and sampler. What a model import uses, which
    /// decodes them itself. <see cref="MaxImagePixels"/> is not checked then, and <see cref="TextureCaps"/>, <see cref="GenerateMips"/> and <see cref="MaxTextureSize"/> are the decoder's to apply.
    /// </summary>
    public bool DeferTextures { get; set; }

    /// <summary>
    /// Decodes no image: <see cref="ModelData.Textures"/> has an empty texture for each. An imported model's texture files are not even read (the empty texture has its name only: linear, the default sampler); a glTF file's images are
    /// left as <see cref="DeferTextures"/> leaves them (named, with their colour space and sampler, and listed in <see cref="ModelData.DeferredTextures"/>). For a caller that wants a
    /// model's meshes, bounds, parts or material names and not its pictures (<c>ModelLibrary.BoundsOf</c>), which decoding the textures would make many times slower.
    /// </summary>
    public bool SkipTextures { get; set; }

    /// <summary>Removes duplicate vertices and reorders for the GPU's vertex cache (meshoptimizer).</summary>
    public bool OptimizeMeshes { get; set; } = true;

    /// <summary>
    /// Builds the levels of detail of the static meshes of more than <see cref="ClusterLod.MinMeshTriangles"/> triangles (<see cref="MeshData.Clusters"/>): what a model import does (with its <c>Optimize</c> setting),
    /// which the renderer draws by cluster. Off by default: it takes a while for a big mesh.
    /// </summary>
    public bool BuildClusters { get; set; }

    /// <summary>Reads a file the model refers to (a texture or a .bin next to a .gltf), by the path of the model plus the reference: <c>vfs.ReadAllBytes</c> for a model in the virtual file system. Defaults to the real file system.</summary>
    public System.Func<string, byte[]>? ReadFile { get; set; }

    /// <summary>
    /// The most vertices the model's meshes may have in all, counted from the accessors of the file before the vertices are allocated, so that a file that declares a huge mesh is refused instead of read; a mesh may have
    /// at most six times as many indices. 16,777,216 by default, which is more than the geometry of an imported model may hold (<see cref="Models.WmdlFile.MaxGeometryBytes"/>).
    /// </summary>
    public long MaxVertices { get; set; } = 1 << 24;

    /// <summary>The most pixels an image of the model may have in its first level, read from its header before it is decoded; a bigger one is refused. <see cref="ImageDecoder.MaxPixels"/> by default.</summary>
    public long MaxImagePixels { get; set; } = ImageDecoder.MaxPixels;
}
