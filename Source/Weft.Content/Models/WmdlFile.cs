using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Formats;
using Weft.Content.Import;
using Weft.Core.Assets;

namespace Weft.Content.Models;

/// <summary>A texture of a model as its <c>META</c> lists it: the name it had in the source, and the UID of the sub-asset file (<c>imported/&lt;model&gt;/&lt;n&gt;.wtex</c>) that holds its pixels.</summary>
/// <param name="Name">The texture's name in the source (a glTF image's name or file name).</param>
/// <param name="Uid">The UID of its <c>.wtex</c>, or <see cref="AssetUid.None"/> for a model written without one.</param>
public readonly record struct WmdlTexture(string Name, AssetUid Uid);

/// <summary>
/// A material slot of a model beside its parameters: the UID the model's sidecar gave the material as a sub-asset (<c>material/&lt;name&gt;</c>), and the <c>.wmat</c> that replaces the slot when the sidecar says so
/// (<c>&lt;MaterialRemap/&gt;</c>).
/// </summary>
/// <param name="Uid">The UID of the material sub-asset, or <see cref="AssetUid.None"/>.</param>
/// <param name="Remap">The material asset that replaces the slot, or the empty reference when the model's own parameters are used.</param>
public readonly record struct WmdlMaterialSlot(AssetUid Uid, AssetRef Remap);

/// <summary>What a <c>.wmdl</c> is written with besides the model: what the sidecar says and what the importer knows. Every list is by index (one entry for each texture or material of the model) or empty.</summary>
public sealed record WmdlWriteOptions
{
    /// <summary>The UID of the model (the sidecar's); none by default.</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The import key's hash (16 bytes or the 32 of the SHA-256, of which the first 16 are kept); empty for none.</summary>
    public ReadOnlyMemory<byte> ImportHash { get; init; }

    /// <summary>The UID of each texture's <c>.wtex</c>, by texture index; empty for none.</summary>
    public IReadOnlyList<AssetUid> TextureUids { get; init; } = [];

    /// <summary>The slot of each material (its UID and the <c>.wmat</c> that replaces it), by material index; empty for none.</summary>
    public IReadOnlyList<WmdlMaterialSlot> MaterialSlots { get; init; } = [];

    /// <summary>The model's attachment points (the sidecar's <c>&lt;Socket/&gt;</c> elements).</summary>
    public IReadOnlyList<ImportSocket> Sockets { get; init; } = [];

    /// <summary>The skeleton (<c>.wskl</c>) that the model shares with others; the empty reference for none.</summary>
    public AssetRef Skeleton { get; init; }

    /// <summary>The model's collision shape (<see cref="ModelCollision.Bake"/>); null for none.</summary>
    public ModelCollision? Collision { get; init; }

    /// <summary>The model's ragdoll (<see cref="ModelRagdoll.Generate"/>); null for none.</summary>
    public ModelRagdoll? Ragdoll { get; init; }
}

/// <summary>
/// A model file on the common container (<c>.wmdl</c>, <see cref="BinaryAsset"/> with the magic <c>WMDL</c>), format version 8: a <c>META</c> block with everything small (the name, the bounds, the textures
/// by sub-asset UID, the materials with their parameters and their <c>.wmat</c> remaps, the meshes, the nodes, the lights, the sockets, the kind of the collision shape with its numbers and the size of each mesh's
/// cluster hierarchy) and, for each mesh, a block of vertices (<c>V</c> and the mesh's number as three hexadecimal digits) and one of indices (<c>I…</c>: the mesh's, then those of its levels of detail),
/// compressed with meshoptimizer's lossless codecs; then, when a mesh has a cluster hierarchy, one block <c>CLUS</c> (zstd) with the clusters of every mesh; then, when the model has a collision shape made of
/// points (hulls or triangles), one block <c>COLL</c> (zstd) with them; then, when the model has a skeleton, one block <c>SKIN</c> (zstd: the skins, the weights of the vertices, which skin each node uses and the animation clips),
/// and when it has a ragdoll one block <c>RAGD</c> (zstd: its parts). The pixels of the textures are not in the file: each is a <c>.wtex</c> sub-asset beside it
/// (<c>imported/&lt;model path&gt;/&lt;n&gt;.wtex</c>), which <see cref="ContentLoader.LoadModel"/> loads. The layout and its limits are in <c>Docs/engine/content/binary-formats.md</c>.
/// </summary>
/// <remarks>
/// The file is untrusted. <see cref="Read(ReadOnlyMemory{byte}, string)"/> checks the container, then every number of <c>META</c> against the limits below and against the bytes that are left (nothing is
/// allocated for a count before it has passed), then that the blocks are exactly the ones <c>META</c> asks for with exactly the sizes it implies; the geometry is decoded, and its checksums checked, by
/// <see cref="ToModelData"/>, which also checks that no index points past the vertices and that every cluster hierarchy fits its mesh (<see cref="ClusterHierarchy"/>). Everything wrong is a <see cref="ContentException"/>.
/// </remarks>
public sealed partial class WmdlFile
{
    /// <summary>The magic of the format, <c>WMDL</c>.</summary>
    public static readonly uint Magic = BinaryAsset.Fourcc("WMDL");

    /// <summary>The version of the format that is written. Version 8 added the reference to a shared skeleton (at the end of <c>META</c>). Version 7 added the matrices that place a skeleton and its mesh in the model (<c>SKIN</c>). Version 6 added the skin and the ragdoll. Version 5 added the meshes' cluster hierarchies (two counts a mesh at the end of <c>META</c>, their indices after the mesh's in its index block, and the <c>CLUS</c> block). Version 4 added the collision shape (a kind in <c>META</c> and the <c>COLL</c> block). Version 3 added the materials' glTF layers (clearcoat, sheen, specular, index of refraction, anisotropy) and the second set of texture coordinates of the vertex.</summary>
    public const int FormatVersion = 8;

    /// <summary>The oldest version that is read: version 4 is read as a model with no cluster hierarchy, version 3 also with no collision shape. There is no reader for version 2: it is imported again.</summary>
    public const int OldestReadVersion = 3;

    /// <summary>The kind of the block that holds the points of the collision shape: <c>COLL</c>.</summary>
    public static readonly uint CollisionKindId = BinaryAsset.Fourcc("COLL");

    /// <summary>The most meshes a model has: each takes two blocks, and a file has at most <see cref="BinaryAsset.MaxBlocks"/> (with <c>META</c>).</summary>
    public const int MaxMeshes = (BinaryAsset.MaxBlocks - 1) / 2;

    /// <summary>The most textures a model has (the most sub-assets a sidecar lists).</summary>
    public const int MaxTextures = 4096;

    /// <summary>The most materials a model has (the same).</summary>
    public const int MaxMaterials = 4096;

    /// <summary>The most sockets a model has (the most a sidecar lists).</summary>
    public const int MaxSockets = 1024;

    /// <summary>The most bytes of geometry (vertices and indices, as they are after decoding) a model may have together: 512 MiB. Reading a model allocates about this much, and twice for the block that is being copied.</summary>
    public const long MaxGeometryBytes = 512L * 1024 * 1024;

    /// <summary>How many times its stored size a geometry block may decode to once it is over <see cref="ExpansionFloorBytes"/> (a real mesh is under 2 times; the codec can make 600 times of a block of repeated vertices).</summary>
    public const int MaxExpansion = 32;

    /// <summary>The size of a decoded geometry block under which <see cref="MaxExpansion"/> is not asked: a small mesh is allowed to be repetitive.</summary>
    public const long ExpansionFloorBytes = 1024 * 1024;

    /// <summary>The size of one vertex in the vertex blocks: the 56 bytes of <see cref="Vertex"/>.</summary>
    public const int VertexSize = 56;

    /// <summary>The alignment of the geometry blocks, as a power of two: 16 bytes. They are compressed and decoded whole, so a streamer cannot map them, and a model has two for each of its meshes: 4096 bytes of padding for each would be the size of the model.</summary>
    public const int GeometryAlignmentLog2 = 4;

    private readonly BinaryAsset _asset;
    private readonly Mesh[] _meshes;
    private readonly MaterialData[] _materialData;
    private readonly MeshInstance[] _instances;
    private readonly LightData[] _lights;

    /// <summary>A mesh as <c>META</c> lists it; <paramref name="LodIndexCount"/> and <paramref name="ClusterCount"/> are its cluster hierarchy's (0 for none, and in every file before version 5).</summary>
    private readonly record struct Mesh(string Name, int Material, Vector3 BoundsMin, Vector3 BoundsMax, int VertexCount, int IndexCount, int LodIndexCount = 0, int ClusterCount = 0)
    {
        /// <summary>The indices of its index block: its own and its levels of detail's.</summary>
        public long BlockIndexCount => (long)IndexCount + LodIndexCount;
    }

    /// <summary>What <c>META</c> says of the collision shape: its kind and, for a box, its numbers; for hulls and a mesh, how many points and indices the <c>COLL</c> block holds.</summary>
    private readonly record struct CollisionInfo(CollisionKind Kind, Vector3 Center, Vector3 HalfExtents, int[] HullPoints, int MeshVertices, int MeshIndices)
    {
        public static readonly CollisionInfo None = new(CollisionKind.None, default, default, [], 0, 0);

        /// <summary>The bytes of the <c>COLL</c> block when decoded; 0 when the shape has none.</summary>
        public long BlockBytes => Kind switch
        {
            CollisionKind.ConvexHull or CollisionKind.Decomposed => HullPoints.Sum(p => (long)p) * 12,
            CollisionKind.Mesh => ((long)MeshVertices * 12) + ((long)MeshIndices * sizeof(uint)),
            _ => 0,
        };
    }

    private readonly CollisionInfo _collision;

    private WmdlFile(BinaryAsset asset, string name, Vector3 boundsMin, Vector3 boundsMax, WmdlTexture[] textures, WmdlMaterialSlot[] slots, MaterialData[] materials, Mesh[] meshes, MeshInstance[] instances, LightData[] lights, ImportSocket[] sockets, CollisionInfo collision, Extras extras, AssetRef skeleton)
    {
        Skeleton = skeleton;
        _extras = extras;
        _collision = collision;
        _asset = asset;
        ModelName = name;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        Textures = textures;
        MaterialSlots = slots;
        _materialData = materials;
        _meshes = meshes;
        _instances = instances;
        _lights = lights;
        Sockets = sockets;
    }

    static WmdlFile()
    {
        if (Unsafe.SizeOf<Vertex>() != VertexSize)
        {
            throw new InvalidOperationException("The vertex is not 56 bytes: the model format has to change with it.");
        }
    }

    /// <summary>The model's name.</summary>
    public string ModelName { get; }

    /// <summary>The box around every instance, in the model's space.</summary>
    public Vector3 BoundsMin { get; }

    /// <summary>The far corner of the box.</summary>
    public Vector3 BoundsMax { get; }

    /// <summary>The model's textures, by index (what a material's texture reference counts): each with the UID of its sub-asset file.</summary>
    public IReadOnlyList<WmdlTexture> Textures { get; }

    /// <summary>The model's materials' slots, by material index.</summary>
    public IReadOnlyList<WmdlMaterialSlot> MaterialSlots { get; }

    /// <summary>The number of materials.</summary>
    public int MaterialCount => _materialData.Length;

    /// <summary>The number of meshes (each has one submesh: a glTF primitive, with one material).</summary>
    public int MeshCount => _meshes.Length;

    /// <summary>The number of nodes: the meshes as the scene places them (the glTF hierarchy is flattened when the model is imported).</summary>
    public int NodeCount => _instances.Length;

    /// <summary>The model's attachment points.</summary>
    public IReadOnlyList<ImportSocket> Sockets { get; }

    /// <summary>The skeleton (<c>.wskl</c>) that the model shares with others, or the empty reference (as in every file before version 8).</summary>
    public AssetRef Skeleton { get; }

    /// <summary>Which collision shape the file holds (<see cref="CollisionKind.None"/> for a model imported without one, and for every version 3 file).</summary>
    public CollisionKind CollisionKind => _collision.Kind;

    /// <summary>What the file is called in messages.</summary>
    public string Name => _asset.Name;

    /// <summary>The UID in the header.</summary>
    public AssetUid Uid => _asset.Uid;

    /// <summary>The import hash in the header (16 bytes).</summary>
    public ReadOnlyMemory<byte> ImportHash => _asset.ImportHash;

    /// <summary>The container the file is on (for the block table).</summary>
    public BinaryAsset Container => _asset;

    /// <summary>The kind of the block of the vertices of mesh <paramref name="mesh"/>: <c>V</c> and the number as three hexadecimal digits (<c>V000</c>).</summary>
    public static uint VertexKind(int mesh) => BlockKind('V', mesh);

    /// <summary>The kind of the block of the indices of mesh <paramref name="mesh"/> (<c>I000</c>).</summary>
    public static uint IndexKind(int mesh) => BlockKind('I', mesh);

    private static uint BlockKind(char prefix, int mesh)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(mesh);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(mesh, MaxMeshes);
        return BinaryAsset.Fourcc(prefix + mesh.ToString("X3", CultureInfo.InvariantCulture));
    }

    /// <summary>Whether the first bytes of a file are the header of a model (the magic and the sizes of a container; nothing else is looked at).</summary>
    public static bool IsWmdl(ReadOnlySpan<byte> head) => head.Length >= BinaryAsset.HeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(head) == Magic && BinaryAsset.IsContainer(head);

    // ---- Reading --------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the header, the table and <c>META</c> of a model file and checks that its blocks are the ones its <c>META</c> asks for. The memory is kept, not copied; the geometry is not decoded yet.</summary>
    /// <param name="file">The whole file; it must not change while the result is used.</param>
    /// <param name="name">What the file is called in messages.</param>
    /// <exception cref="ContentException">The file is not a model this engine reads, or is damaged in any way.</exception>
    public static WmdlFile Read(ReadOnlyMemory<byte> file, string name = "file") => FromContainer(BinaryAsset.Read(file, name, Magic));

    /// <summary>The model in a container that was read already (the magic must be <c>WMDL</c>).</summary>
    /// <exception cref="ContentException">It is not a model this engine reads.</exception>
    public static WmdlFile FromContainer(BinaryAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        string name = asset.Name;
        if (asset.Magic != Magic)
        {
            throw Wrong(name, $"is a '{asset.MagicName}' file, not a 'WMDL' one");
        }

        if (asset.FormatVersion is < OldestReadVersion or > FormatVersion)
        {
            throw Wrong(name, asset.FormatVersion > FormatVersion
                ? $"is model version {asset.FormatVersion}; this engine reads versions {OldestReadVersion} to {FormatVersion}. Update the engine, or import it again with this one"
                : $"is model version {asset.FormatVersion}, which is not one this engine reads. Import it again");
        }

        if (asset.Flags != 0)
        {
            throw Wrong(name, "has flags in its header that this engine does not know");
        }

        var meta = new MetaReader(asset.Meta, name);
        if (meta.U32() != 0)
        {
            throw Wrong(name, "has flags in its META that this engine does not know");
        }

        string modelName = meta.String();
        Vector3 boundsMin = meta.V3();
        Vector3 boundsMax = meta.V3();

        int textureCount = meta.Count(MaxTextures, 12, "textures");
        var textures = new WmdlTexture[textureCount];
        for (int i = 0; i < textures.Length; i++)
        {
            textures[i] = new WmdlTexture(meta.String(), new AssetUid(meta.U64()));
        }

        int materialCount = meta.Count(MaxMaterials, 12, "materials");
        var slots = new WmdlMaterialSlot[materialCount];
        var materials = new MaterialData[materialCount];
        for (int i = 0; i < materials.Length; i++)
        {
            var uid = new AssetUid(meta.U64());
            string remapText = meta.String();
            if (!AssetRef.TryParse(remapText, out AssetRef remap))
            {
                throw Wrong(name, $"has a material remap ('{Clean(remapText)}') that is not an asset reference");
            }

            slots[i] = new WmdlMaterialSlot(uid, remap);
            materials[i] = ReadMaterial(meta, textureCount);
            if (RangeProblem(materials[i]) is { } problem)
            {
                throw Wrong(name, $"has the material {i} ('{Clean(materials[i].Name)}') whose {problem}");
            }
        }

        int meshCount = meta.Count(MaxMeshes, 4 + 4 + 24 + 8, "meshes");
        var meshes = new Mesh[meshCount];
        for (int i = 0; i < meshes.Length; i++)
        {
            string meshName = meta.String();
            int material = meta.I32();
            if (material < -1 || material >= materialCount)
            {
                throw Wrong(name, $"has mesh '{Clean(meshName)}' with the material {material}; the model has {materialCount}");
            }

            Vector3 min = meta.V3();
            Vector3 max = meta.V3();
            meshes[i] = new Mesh(meshName, material, min, max, meta.ToInt(meta.U32()), meta.ToInt(meta.U32()));
        }

        int instanceCount = meta.Count(int.MaxValue, 4 + 64, "nodes");
        var instances = new MeshInstance[instanceCount];
        for (int i = 0; i < instances.Length; i++)
        {
            int mesh = meta.I32();
            if (mesh < 0 || mesh >= meshCount)
            {
                throw Wrong(name, $"has a node with the mesh {mesh}; the model has {meshCount}");
            }

            instances[i] = new MeshInstance(mesh, meta.Mat());
        }

        int lightCount = meta.Count(int.MaxValue, 4 + 1 + 12 + 16 + 24, "lights");
        var lights = new LightData[lightCount];
        for (int i = 0; i < lights.Length; i++)
        {
            string lightName = meta.String();
            byte kind = meta.U8();
            if (!Enum.IsDefined((LightKind)kind))
            {
                throw Wrong(name, $"has a light of the kind {kind}, which this engine does not know");
            }

            lights[i] = new LightData(lightName, (LightKind)kind, meta.V3(), meta.F32(), meta.F32(), meta.F32(), meta.F32(), meta.V3(), meta.V3());
        }

        int socketCount = meta.Count(MaxSockets, 4 + 4 + 12 + 16, "sockets");
        var sockets = new ImportSocket[socketCount];
        for (int i = 0; i < sockets.Length; i++)
        {
            sockets[i] = new ImportSocket(meta.String(), meta.String(), meta.V3(), new Quaternion(meta.F32(), meta.F32(), meta.F32(), meta.F32()));
        }

        CollisionInfo collision = asset.FormatVersion >= 4 ? ReadCollisionInfo(meta, name) : CollisionInfo.None;
        if (asset.FormatVersion >= 5)
        {
            ReadClusterCounts(meta, meshes);
        }

        Extras extras = asset.FormatVersion >= 6 ? ReadExtras(meta) : Extras.None;
        AssetRef skeleton = default;
        if (asset.FormatVersion >= 8 && ImportSettings.SkeletonProblem(meta.String(), out skeleton) is not null)
        {
            throw Wrong(name, "names a skeleton that is not one");
        }

        meta.End();

        // Every number of the file is finite: a NaN or an infinity in a position, a matrix or a colour spreads through culling, shading and the tone mapper.
        if (!IsFinite(boundsMin) || !IsFinite(boundsMax))
        {
            throw Wrong(name, "has bounds that are not numbers");
        }

        for (int i = 0; i < meshes.Length; i++)
        {
            if (!IsFinite(meshes[i].BoundsMin) || !IsFinite(meshes[i].BoundsMax))
            {
                throw Wrong(name, $"has mesh '{Clean(meshes[i].Name)}' with bounds that are not numbers");
            }
        }

        for (int i = 0; i < instances.Length; i++)
        {
            if (!IsFinite(instances[i].World))
            {
                throw Wrong(name, $"has node {i} with a matrix that is not made of numbers");
            }
        }

        foreach (LightData light in lights)
        {
            if (!IsFinite(light.Color) || !IsFinite(light.Position) || !IsFinite(light.Direction) || !float.IsFinite(light.Intensity + light.Range + light.InnerConeAngle + light.OuterConeAngle))
            {
                throw Wrong(name, $"has light '{Clean(light.Name)}' with a value that is not a number");
            }
        }

        foreach (ImportSocket socket in sockets)
        {
            if (!IsFinite(socket.Position) || !float.IsFinite(socket.Rotation.X + socket.Rotation.Y + socket.Rotation.Z + socket.Rotation.W))
            {
                throw Wrong(name, $"has socket '{Clean(socket.Name)}' with a value that is not a number");
            }
        }

        CheckBlocks(asset, meshes, collision, extras);
        return new WmdlFile(asset, modelName, boundsMin, boundsMax, textures, slots, materials, meshes, instances, lights, sockets, collision, extras, skeleton);
    }

    private static CollisionInfo ReadCollisionInfo(MetaReader meta, string name)
    {
        byte kindByte = meta.U8();
        if (!Enum.IsDefined((CollisionKind)kindByte))
        {
            throw Wrong(name, $"has a collision shape of the kind {kindByte}, which this engine does not know");
        }

        var kind = (CollisionKind)kindByte;
        switch (kind)
        {
            case CollisionKind.None:
                return CollisionInfo.None;

            case CollisionKind.Box:
            {
                Vector3 center = meta.V3();
                Vector3 half = meta.V3();
                if (!IsFinite(center) || !IsFinite(half) || half.X < 0 || half.Y < 0 || half.Z < 0)
                {
                    throw Wrong(name, "has a collision box that is not made of numbers, or has a negative size");
                }

                return new CollisionInfo(kind, center, half, [], 0, 0);
            }

            case CollisionKind.ConvexHull:
            case CollisionKind.Decomposed:
            {
                int hulls = meta.Count(kind == CollisionKind.ConvexHull ? 1 : ModelCollision.MaxHulls, 4, "collision hulls");
                if (hulls == 0 || (kind == CollisionKind.ConvexHull && hulls != 1))
                {
                    throw Wrong(name, kind == CollisionKind.ConvexHull ? $"has a convex hull of {hulls} hulls; it has one" : "has a decomposed collision shape with no hulls");
                }

                var points = new int[hulls];
                for (int i = 0; i < points.Length; i++)
                {
                    uint count = meta.U32();
                    if (count is < 4 or > ModelCollision.MaxHullPoints)
                    {
                        throw Wrong(name, $"has a collision hull of {count} points; a hull has 4 to {ModelCollision.MaxHullPoints}");
                    }

                    points[i] = (int)count;
                }

                return new CollisionInfo(kind, default, default, points, 0, 0);
            }

            default: // Mesh
            {
                uint vertices = meta.U32();
                uint indices = meta.U32();
                if (vertices is 0 or > ModelCollision.MaxMeshVertices || indices is 0 or > ModelCollision.MaxMeshIndices || indices % 3 != 0)
                {
                    throw Wrong(name, $"has a collision mesh of {vertices} vertices and {indices} indices; it has 1 to {ModelCollision.MaxMeshVertices} vertices and a multiple of 3 indices (3 to {ModelCollision.MaxMeshIndices})");
                }

                return new CollisionInfo(kind, default, default, [], (int)vertices, (int)indices);
            }
        }
    }

    private static MaterialData ReadMaterial(MetaReader meta, int textureCount) => new()
    {
        Name = meta.String(),
        BaseColorFactor = meta.V4(),
        BaseColorTexture = ReadTexture(meta, textureCount),
        MetallicFactor = meta.F32(),
        RoughnessFactor = meta.F32(),
        MetallicRoughnessTexture = ReadTexture(meta, textureCount),
        NormalTexture = ReadTexture(meta, textureCount),
        NormalScale = meta.F32(),
        OcclusionTexture = ReadTexture(meta, textureCount),
        OcclusionStrength = meta.F32(),
        EmissiveFactor = meta.V3(),
        EmissiveTexture = ReadTexture(meta, textureCount),
        AlphaMode = meta.Alpha(),
        AlphaCutoff = meta.F32(),
        DoubleSided = meta.Bool(),
        Unlit = meta.Bool(),
        ClearcoatFactor = meta.F32(),
        ClearcoatTexture = ReadTexture(meta, textureCount),
        ClearcoatRoughnessFactor = meta.F32(),
        ClearcoatRoughnessTexture = ReadTexture(meta, textureCount),
        ClearcoatNormalTexture = ReadTexture(meta, textureCount),
        ClearcoatNormalScale = meta.F32(),
        SheenColorFactor = meta.V3(),
        SheenColorTexture = ReadTexture(meta, textureCount),
        SheenRoughnessFactor = meta.F32(),
        SheenRoughnessTexture = ReadTexture(meta, textureCount),
        SpecularFactor = meta.F32(),
        SpecularTexture = ReadTexture(meta, textureCount),
        SpecularColorFactor = meta.V3(),
        SpecularColorTexture = ReadTexture(meta, textureCount),
        Ior = meta.F32(),
        AnisotropyStrength = meta.F32(),
        AnisotropyRotation = meta.F32(),
        AnisotropyTexture = ReadTexture(meta, textureCount),
    };

    /// <summary>
    /// What is wrong with the values of the material's layers, or null: each must be a number within the range its glTF extension gives (the loader keeps them in it), so that a damaged file cannot put
    /// a NaN or an absurd value in front of the shader. The layers of one material are checked together with its other numbers' shapes only where they can do harm.
    /// </summary>
    private static string? RangeProblem(MaterialData material)
    {
        static bool In(float value, float low, float high) => float.IsFinite(value) && value >= low && value <= high;
        static bool InColor(Vector3 value, float high) => In(value.X, 0f, high) && In(value.Y, 0f, high) && In(value.Z, 0f, high);

        if (!IsFinite(material.BaseColorFactor) || !float.IsFinite(material.MetallicFactor + material.RoughnessFactor + material.NormalScale + material.OcclusionStrength + material.AlphaCutoff) || !IsFinite(material.EmissiveFactor))
        {
            return "base color, metallic, roughness, normal scale, occlusion strength, emissive or alpha cutoff that is not a number";
        }

        foreach ((TextureRef reference, _) in material.TextureReferences())
        {
            if (!IsFinite(reference.Offset) || !IsFinite(reference.Scale) || !float.IsFinite(reference.Rotation))
            {
                return "texture transform that is not made of numbers";
            }
        }

        if (!In(material.ClearcoatFactor, 0f, 1f))
        {
            return "clearcoat factor is not a number from 0 to 1";
        }

        if (!In(material.ClearcoatRoughnessFactor, 0f, 1f))
        {
            return "clearcoat roughness is not a number from 0 to 1";
        }

        if (!In(material.ClearcoatNormalScale, -MaxNormalScale, MaxNormalScale))
        {
            return $"clearcoat normal scale is not a number from -{MaxNormalScale} to {MaxNormalScale}";
        }

        if (!InColor(material.SheenColorFactor, 1f))
        {
            return "sheen color is not three numbers from 0 to 1";
        }

        if (!In(material.SheenRoughnessFactor, 0f, 1f))
        {
            return "sheen roughness is not a number from 0 to 1";
        }

        if (!In(material.SpecularFactor, 0f, 1f))
        {
            return "specular factor is not a number from 0 to 1";
        }

        if (!InColor(material.SpecularColorFactor, MaxSpecularColor))
        {
            return $"specular color is not three numbers from 0 to {MaxSpecularColor}";
        }

        if (!In(material.Ior, 1f, MaxIor) && material.Ior != 0f)
        {
            return $"index of refraction is not 0 (KHR_materials_ior's special value) or a number from 1 to {MaxIor}";
        }

        if (!In(material.AnisotropyStrength, 0f, 1f))
        {
            return "anisotropy strength is not a number from 0 to 1";
        }

        if (!In(material.AnisotropyRotation, -MaxRotation, MaxRotation))
        {
            return "anisotropy rotation is not a number of radians within a turn";
        }

        return null;
    }

    private static bool IsFinite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFinite(Vector4 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);

    private static bool IsFinite(Matrix4x4 m) => !FirstNonFinite(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<Matrix4x4, float>(ref m), 16)).HasValue;

    /// <summary>The index of the first vertex that has a number in it that is NaN or infinite, or null. A tight loop over the floats of the decoded vertices: the exponent bits of a finite number are not all ones.</summary>
    private static int? FirstNonFinite(ReadOnlySpan<Vertex> vertices)
    {
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<Vertex, uint>(vertices);
        int perVertex = VertexSize / sizeof(uint);
        for (int i = 0; i < words.Length; i++)
        {
            if ((words[i] & 0x7F800000u) == 0x7F800000u)
            {
                return i / perVertex;
            }
        }

        return null;
    }

    private static int? FirstNonFinite(ReadOnlySpan<float> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (!float.IsFinite(values[i]))
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>The largest scale of a clearcoat normal map a file may have.</summary>
    public const float MaxNormalScale = 16f;

    /// <summary>The largest component of a specular colour factor a file may have.</summary>
    public const float MaxSpecularColor = 1000f;

    /// <summary>The largest index of refraction a file may have.</summary>
    public const float MaxIor = 1000f;

    /// <summary>The largest magnitude of an anisotropy rotation a file may have: a little over a turn, in radians.</summary>
    public const float MaxRotation = 6.5f;

    private static TextureRef? ReadTexture(MetaReader meta, int textureCount)
    {
        if (!meta.Bool())
        {
            return null;
        }

        int texture = meta.I32();
        if (texture < 0 || texture >= textureCount)
        {
            throw Wrong(meta.Origin, $"has a material that uses the texture {texture}; the model has {textureCount}");
        }

        int texCoord = meta.I32();
        if (texCoord is < 0 or > 1)
        {
            throw Wrong(meta.Origin, $"has a material that reads the texture coordinates {texCoord}; the vertex has two sets (0 and 1)");
        }

        return new TextureRef(texture, texCoord, meta.V2(), meta.V2(), meta.F32());
    }

    /// <summary>
    /// The blocks are <c>META</c>, then a vertex block and an index block for each mesh in the order of the meshes, then <c>CLUS</c> when a mesh has a cluster hierarchy, then <c>COLL</c> when the collision shape
    /// is hulls or triangles: no more and no fewer, with the codecs and the sizes the counts imply.
    /// </summary>
    private static void CheckBlocks(BinaryAsset asset, Mesh[] meshes, CollisionInfo collision, Extras extras)
    {
        string name = asset.Name;
        long clusterBytes = ClusterBlockBytes(meshes);
        int expected = 1 + (2 * meshes.Length) + (clusterBytes > 0 ? 1 : 0) + (collision.BlockBytes > 0 ? 1 : 0) + (extras.SkinBytes > 0 ? 1 : 0) + (extras.RagdollBytes > 0 ? 1 : 0);
        if (asset.Blocks.Count != expected)
        {
            throw Wrong(name, $"has {asset.Blocks.Count} blocks; a model of {meshes.Length} meshes{(clusterBytes > 0 ? " with clusters" : "")}{(collision.BlockBytes > 0 ? " and a collision shape" : "")}{(extras.SkinBytes > 0 ? " and a skin" : "")}{(extras.RagdollBytes > 0 ? " and a ragdoll" : "")} has {expected}");
        }

        long geometry = 0;
        for (int i = 0; i < meshes.Length; i++)
        {
            BinaryBlock vertices = asset.Blocks[1 + (2 * i)];
            BinaryBlock indices = asset.Blocks[2 + (2 * i)];
            if (vertices.Kind != VertexKind(i) || indices.Kind != IndexKind(i))
            {
                throw Wrong(name, $"has blocks '{vertices.KindName}' and '{indices.KindName}' where '{BinaryAsset.FourccText(VertexKind(i))}' and '{BinaryAsset.FourccText(IndexKind(i))}' belong");
            }

            long vertexBytes = (long)meshes[i].VertexCount * VertexSize;
            long indexBytes = meshes[i].BlockIndexCount * sizeof(uint);
            if (vertices.RawSize != vertexBytes || (meshes[i].VertexCount > 0 ? vertices.Codec != BlockCodec.MeshoptVertex || vertices.Stride != VertexSize : vertices.Codec != BlockCodec.None))
            {
                throw Wrong(name, $"has block '{vertices.KindName}' that is not {meshes[i].VertexCount} vertices of {VertexSize} bytes in the vertex codec");
            }

            bool indexCodec = indices.Codec == BlockCodec.MeshoptIndex && indices.Stride == sizeof(uint) && meshes[i].BlockIndexCount % 3 == 0 && meshes[i].BlockIndexCount > 0;
            if (indices.RawSize != indexBytes || (!indexCodec && (indices.Codec != BlockCodec.None || indices.Stride != 0)))
            {
                throw Wrong(name, $"has block '{indices.KindName}' that is not {meshes[i].BlockIndexCount} indices of 4 bytes, stored as they are or in the index codec");
            }

            if (vertices.Flags != 0 || indices.Flags != 0)
            {
                throw Wrong(name, $"has block '{vertices.KindName}' or '{indices.KindName}' with flags");
            }

            foreach (BinaryBlock block in new[] { vertices, indices })
            {
                if (block.RawSize > ExpansionFloorBytes && block.RawSize / MaxExpansion > block.StoredSize)
                {
                    throw Wrong(name, $"has block '{block.KindName}' of {block.StoredSize} bytes that decodes to {block.RawSize}: more than {MaxExpansion} times its size, which no mesh does");
                }

                geometry += block.RawSize;
            }

            if (geometry > MaxGeometryBytes)
            {
                throw Wrong(name, $"has more than {MaxGeometryBytes} bytes of geometry (at mesh {i})");
            }
        }

        int next = 1 + (2 * meshes.Length);
        if (clusterBytes > 0)
        {
            geometry += CheckClusterBlock(asset.Blocks[next++], clusterBytes, name);
            if (geometry > MaxGeometryBytes)
            {
                throw Wrong(name, $"has more than {MaxGeometryBytes} bytes of geometry with its clusters");
            }
        }

        if (collision.BlockBytes > 0)
        {
            BinaryBlock block = asset.Blocks[next++];
            if (block.Kind != CollisionKindId)
            {
                throw Wrong(name, $"has the block '{block.KindName}' where 'COLL' belongs");
            }

            if (block.RawSize != collision.BlockBytes || block.Codec is not (BlockCodec.None or BlockCodec.Zstd) || block.Stride != 0 || block.Flags != 0)
            {
                throw Wrong(name, $"has a block 'COLL' that is not the {collision.BlockBytes} bytes of its collision shape, stored as they are or in zstd");
            }

            if (block.RawSize > ExpansionFloorBytes && block.RawSize / MaxExpansion > block.StoredSize)
            {
                throw Wrong(name, $"has block 'COLL' of {block.StoredSize} bytes that decodes to {block.RawSize}: more than {MaxExpansion} times its size, which no collision shape does");
            }

            geometry += block.RawSize;
            if (geometry > MaxGeometryBytes)
            {
                throw Wrong(name, $"has more than {MaxGeometryBytes} bytes of geometry with its collision shape");
            }
        }

        if (extras.SkinBytes > 0)
        {
            geometry += CheckExtraBlock(asset.Blocks[next++], SkinKindId, extras.SkinBytes, name, "skin");
        }

        if (extras.RagdollBytes > 0)
        {
            geometry += CheckExtraBlock(asset.Blocks[next], RagdollKindId, extras.RagdollBytes, name, "ragdoll");
        }

        if (geometry > MaxGeometryBytes)
        {
            throw Wrong(name, $"has more than {MaxGeometryBytes} bytes of geometry with its skin and ragdoll");
        }
    }

    /// <summary>
    /// The collision shape of the model, in its space: the box, the hulls or the triangles <see cref="ModelCollision"/> describes, <see cref="ModelCollision.None"/> for a model without one. The points are decoded here, their checksum is verified,
    /// and every number must be finite and every index point to a vertex.
    /// </summary>
    /// <exception cref="ContentException">The block does not decode, its checksum fails, or a number or an index is not valid.</exception>
    public ModelCollision ReadCollision()
    {
        switch (_collision.Kind)
        {
            case CollisionKind.None:
                return ModelCollision.None;

            case CollisionKind.Box:
                return ModelCollision.FromBox(_collision.Center, _collision.HalfExtents);
        }

        ReadOnlyMemory<byte> raw = _asset.ReadBlock(CollisionKindId);
        ReadOnlySpan<byte> bytes = raw.Span;
        try
        {
            if (_collision.Kind == CollisionKind.Mesh)
            {
                var vertices = new Vector3[_collision.MeshVertices];
                MemoryMarshal.Cast<byte, Vector3>(bytes[..(vertices.Length * 12)]).CopyTo(vertices);
                var indices = new uint[_collision.MeshIndices];
                MemoryMarshal.Cast<byte, uint>(bytes[(vertices.Length * 12)..]).CopyTo(indices);
                return ModelCollision.FromMesh(vertices, indices);
            }

            var hulls = new Vector3[_collision.HullPoints.Length][];
            int offset = 0;
            for (int i = 0; i < hulls.Length; i++)
            {
                hulls[i] = new Vector3[_collision.HullPoints[i]];
                MemoryMarshal.Cast<byte, Vector3>(bytes.Slice(offset, hulls[i].Length * 12)).CopyTo(hulls[i]);
                offset += hulls[i].Length * 12;
            }

            return ModelCollision.FromHulls(_collision.Kind, hulls);
        }
        catch (ArgumentException e)
        {
            throw Wrong(Name, "has a collision shape that is not valid: " + e.Message);
        }
    }

    /// <summary>
    /// The model with the pixels of its textures, as <see cref="ContentLoader"/> loads them: the geometry is decoded here (the checksums of its blocks are verified, and every index must point to a vertex of
    /// its mesh), the materials come from <c>META</c>. A material that a <c>.wmat</c> replaces still has its own parameters here: applying the remap is the material asset's step.
    /// </summary>
    /// <param name="textures">One texture for each of <see cref="Textures"/>, in the same order.</param>
    /// <exception cref="ArgumentException">There are not as many textures as the model lists.</exception>
    /// <exception cref="ContentException">A block does not decode, its checksum fails, or an index is out of range.</exception>
    public ModelData ToModelData(IReadOnlyList<TextureData> textures)
    {
        ArgumentNullException.ThrowIfNull(textures);
        if (textures.Count != Textures.Count)
        {
            throw new ArgumentException($"The model has {Textures.Count} textures and {textures.Count} were given.", nameof(textures));
        }

        ClusterReader clusters = ClusterReader.Open(this);
        SkinContent? skin = ReadSkin();
        var meshes = new MeshData[_meshes.Length];
        for (int i = 0; i < meshes.Length; i++)
        {
            Mesh mesh = _meshes[i];
            Vertex[] vertices = new Vertex[mesh.VertexCount];
            _asset.ReadBlock(VertexKind(i)).Span.CopyTo(MemoryMarshal.AsBytes(vertices.AsSpan()));
            uint[] indices = new uint[mesh.BlockIndexCount];
            _asset.ReadBlock(IndexKind(i)).Span.CopyTo(MemoryMarshal.AsBytes(indices.AsSpan()));
            uint highest = 0;
            foreach (uint index in indices)
            {
                highest = Math.Max(highest, index);
            }

            if (indices.Length > 0 && highest >= (uint)vertices.Length)
            {
                throw Wrong(Name, $"has mesh '{Clean(mesh.Name)}' with an index ({highest}) past its {vertices.Length} vertices");
            }

            if (FirstNonFinite(vertices) is { } bad)
            {
                throw Wrong(Name, $"has mesh '{Clean(mesh.Name)}' with a vertex ({bad}) that has a position, normal, tangent or texture coordinate that is not a number");
            }

            ClusterHierarchy? hierarchy = clusters.Next(mesh, indices.AsSpan(mesh.IndexCount));
            meshes[i] = new MeshData(mesh.Name, vertices, hierarchy is null ? indices : indices[..mesh.IndexCount], mesh.Material, mesh.BoundsMin, mesh.BoundsMax) { Clusters = hierarchy, SkinVertices = skin?.Weights[i] };
        }

        return new ModelData
        {
            Name = ModelName,
            Meshes = meshes,
            Instances = skin is null ? _instances : [.. _instances.Select((n, i) => n with { SkinIndex = skin.InstanceSkins[i] })],
            Skins = skin?.Skins ?? [],
            Animations = skin?.Clips ?? [],
            Sockets = Sockets,
            Skeleton = Skeleton,
            Materials = _materialData,
            Textures = textures,
            Lights = _lights,
            BoundsMin = BoundsMin,
            BoundsMax = BoundsMax,
        };
    }

    private static ContentException Wrong(string name, string what) => new($"'{name}' {what}.");

    // ---- Writing --------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The bytes of a model file. The textures of <paramref name="model"/> are only listed (their names and, from <paramref name="options"/>, their UIDs): their pixels are the sub-assets' to hold. The same
    /// model and options make the same bytes.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="options">The UID, the import hash, the sub-asset UIDs, the remaps and the sockets; null for none.</param>
    /// <exception cref="ArgumentException">The model cannot be a file: too many meshes, textures, materials or sockets, an index past the vertices of its mesh, a reference to something the model does not have, or options that do not fit the model.</exception>
    public static byte[] Write(ModelData model, WmdlWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        options ??= new WmdlWriteOptions();
        CheckModel(model, options);

        var writer = new BinaryAssetWriter(Magic, FormatVersion) { Uid = options.Uid };
        if (!options.ImportHash.IsEmpty)
        {
            writer.SetImportHash(options.ImportHash.Span);
        }

        byte[] skinBlock = SkinBlock(model);
        byte[] ragdollBlock = RagdollBlock(options.Ragdoll);
        writer.AddMeta(MetaBytes(model, options, skinBlock.Length, ragdollBlock.Length));
        for (int i = 0; i < model.Meshes.Count; i++)
        {
            MeshData mesh = model.Meshes[i];
            byte[] vertices = MemoryMarshal.AsBytes(mesh.Vertices.AsSpan()).ToArray();
            writer.AddBlock(VertexKind(i), vertices, vertices.Length > 0 ? BlockCodec.MeshoptVertex : BlockCodec.None, GeometryAlignmentLog2, vertices.Length > 0 ? VertexSize : 0);
            byte[] indices = [.. MemoryMarshal.AsBytes(mesh.Indices.AsSpan()), .. MemoryMarshal.AsBytes((mesh.Clusters?.LodIndices ?? []).AsSpan())];
            bool triangles = indices.Length > 0 && indices.Length / sizeof(uint) % 3 == 0;
            writer.AddBlock(IndexKind(i), indices, triangles ? BlockCodec.MeshoptIndex : BlockCodec.None, GeometryAlignmentLog2, triangles ? sizeof(uint) : 0);
        }

        if (model.Meshes.Any(m => m.Clusters is not null))
        {
            writer.AddBlock(ClusterKindId, ClusterBlock(model.Meshes), BlockCodec.Zstd, GeometryAlignmentLog2);
        }

        CollisionInfo collision = InfoOf(options.Collision);
        if (collision.BlockBytes > 0)
        {
            AddCollisionBlock(writer, options.Collision!, BlockCodec.Zstd);
        }

        if (skinBlock.Length > 0)
        {
            AddZstdBlock(writer, SkinKindId, skinBlock);
        }

        if (ragdollBlock.Length > 0)
        {
            AddZstdBlock(writer, RagdollKindId, ragdollBlock);
        }

        byte[] file = writer.ToArray();
        try
        {
            if (skinBlock.Length > 0)
            {
                FromContainer(BinaryAsset.Read(file, model.Name)).ReadSkin(); // what the reader will say of the skins, the weights and the clips
            }

            CheckBlocks(BinaryAsset.Read(file, model.Name), [.. model.Meshes.Select(m => new Mesh(m.Name, m.MaterialIndex, m.BoundsMin, m.BoundsMax, m.Vertices.Length, m.Indices.Length, m.Clusters?.LodIndices.Length ?? 0, m.Clusters?.Clusters.Length ?? 0))], collision, new Extras(skinBlock.Length, options.Ragdoll?.Parts.Count ?? 0, ragdollBlock.Length));
        }
        catch (ContentException e)
        {
            throw new ArgumentException($"The model '{model.Name}' cannot be a file a reader would take: {e.Message}", nameof(model), e); // the geometry is too big, or repeats itself more than any mesh does
        }

        return file;
    }

    private static CollisionInfo InfoOf(ModelCollision? collision) => collision is null ? CollisionInfo.None : collision.Kind switch
    {
        CollisionKind.None => CollisionInfo.None,
        CollisionKind.Box => new CollisionInfo(CollisionKind.Box, collision.BoxCenter, collision.BoxHalfExtents, [], 0, 0),
        CollisionKind.Mesh => new CollisionInfo(CollisionKind.Mesh, default, default, [], collision.MeshVertices.Length, collision.MeshIndices.Length),
        _ => new CollisionInfo(collision.Kind, default, default, [.. collision.Hulls.Select(h => h.Length)], 0, 0),
    };

    /// <summary>The <c>COLL</c> block: the points of the hulls one after another, or the vertices and then the indices of the mesh, as little-endian 32-bit numbers.</summary>
    private static void AddCollisionBlock(BinaryAssetWriter writer, ModelCollision collision, BlockCodec codec)
    {
        byte[] bytes;
        if (collision.Kind == CollisionKind.Mesh)
        {
            bytes = new byte[(collision.MeshVertices.Length * 12) + (collision.MeshIndices.Length * sizeof(uint))];
            MemoryMarshal.AsBytes(collision.MeshVertices.AsSpan()).CopyTo(bytes);
            MemoryMarshal.AsBytes(collision.MeshIndices.AsSpan()).CopyTo(bytes.AsSpan(collision.MeshVertices.Length * 12));
        }
        else
        {
            bytes = new byte[collision.Hulls.Sum(h => h.Length) * 12];
            int offset = 0;
            foreach (Vector3[] hull in collision.Hulls)
            {
                MemoryMarshal.AsBytes(hull.AsSpan()).CopyTo(bytes.AsSpan(offset));
                offset += hull.Length * 12;
            }
        }

        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("The model format is little-endian and this engine runs on little-endian machines.");
        }

        try
        {
            writer.AddBlock(CollisionKindId, bytes, codec, GeometryAlignmentLog2);
        }
        catch (ArgumentException) when (codec == BlockCodec.Zstd)
        {
            writer.AddBlock(CollisionKindId, bytes, BlockCodec.None, GeometryAlignmentLog2); // zstd made it larger than it was (random points): keep them as they are
        }
    }

    private static void CheckModel(ModelData model, WmdlWriteOptions options)
    {
        if (model.Meshes.Count > MaxMeshes)
        {
            throw new ArgumentException($"A model has at most {MaxMeshes} meshes (two blocks each in a file of at most {BinaryAsset.MaxBlocks}); '{model.Name}' has {model.Meshes.Count}. Merge its primitives in the source.", nameof(model));
        }

        if (model.Textures.Count > MaxTextures || model.Materials.Count > MaxMaterials || options.Sockets.Count > MaxSockets)
        {
            throw new ArgumentException($"A model has at most {MaxTextures} textures, {MaxMaterials} materials and {MaxSockets} sockets; '{model.Name}' has {model.Textures.Count}, {model.Materials.Count} and {options.Sockets.Count}.", nameof(model));
        }

        if (ImportSettings.SkeletonProblem(options.Skeleton.ToString(), out _) is { } skeletonProblem)
        {
            throw new ArgumentException(skeletonProblem, nameof(options));
        }

        if ((options.TextureUids.Count != 0 && options.TextureUids.Count != model.Textures.Count) || (options.MaterialSlots.Count != 0 && options.MaterialSlots.Count != model.Materials.Count))
        {
            throw new ArgumentException("The options list a different number of textures or materials than the model has.", nameof(options));
        }

        foreach (MeshData mesh in model.Meshes)
        {
            if (mesh.MaterialIndex < -1 || mesh.MaterialIndex >= model.Materials.Count)
            {
                throw new ArgumentException($"Mesh '{mesh.Name}' has the material {mesh.MaterialIndex}; the model has {model.Materials.Count}.", nameof(model));
            }

            foreach (uint index in mesh.Indices.Concat(mesh.Clusters?.LodIndices ?? []))
            {
                if (index >= (uint)mesh.Vertices.Length)
                {
                    throw new ArgumentException($"Mesh '{mesh.Name}' has an index ({index}) past its {mesh.Vertices.Length} vertices.", nameof(model));
                }
            }

            if (mesh.Clusters?.Problem(mesh.Indices.Length) is { } clusterProblem)
            {
                throw new ArgumentException($"Mesh '{mesh.Name}' has a cluster hierarchy whose {clusterProblem}.", nameof(model));
            }

            if (!IsFinite(mesh.BoundsMin) || !IsFinite(mesh.BoundsMax))
            {
                throw new ArgumentException($"Mesh '{mesh.Name}' has bounds that are not numbers.", nameof(model));
            }

            if (FirstNonFinite(mesh.Vertices) is { } bad)
            {
                throw new ArgumentException($"Mesh '{mesh.Name}' has a vertex ({bad}) with a position, normal, tangent or texture coordinate that is not a number.", nameof(model));
            }
        }

        foreach (MeshInstance instance in model.Instances)
        {
            if (instance.Mesh < 0 || instance.Mesh >= model.Meshes.Count)
            {
                throw new ArgumentException($"A node of '{model.Name}' has the mesh {instance.Mesh}; the model has {model.Meshes.Count}.", nameof(model));
            }

            if (!IsFinite(instance.World))
            {
                throw new ArgumentException($"A node of '{model.Name}' has a matrix that is not made of numbers.", nameof(model));
            }
        }

        if (!IsFinite(model.BoundsMin) || !IsFinite(model.BoundsMax))
        {
            throw new ArgumentException($"'{model.Name}' has bounds that are not numbers.", nameof(model));
        }

        foreach (LightData light in model.Lights)
        {
            if (!IsFinite(light.Color) || !IsFinite(light.Position) || !IsFinite(light.Direction) || !float.IsFinite(light.Intensity + light.Range + light.InnerConeAngle + light.OuterConeAngle))
            {
                throw new ArgumentException($"Light '{light.Name}' of '{model.Name}' has a value that is not a number.", nameof(model));
            }
        }

        foreach (ImportSocket socket in options.Sockets)
        {
            if (!IsFinite(socket.Position) || !float.IsFinite(socket.Rotation.X + socket.Rotation.Y + socket.Rotation.Z + socket.Rotation.W))
            {
                throw new ArgumentException($"Socket '{socket.Name}' of '{model.Name}' has a value that is not a number.", nameof(options));
            }
        }

        foreach (MaterialData material in model.Materials)
        {
            foreach ((TextureRef reference, _) in material.TextureReferences())
            {
                if (reference.Texture < 0 || reference.Texture >= model.Textures.Count)
                {
                    throw new ArgumentException($"Material '{material.Name}' uses the texture {reference.Texture}; the model has {model.Textures.Count}.", nameof(model));
                }

                if (reference.TexCoord is < 0 or > 1)
                {
                    throw new ArgumentException($"Material '{material.Name}' reads the texture coordinates {reference.TexCoord}; the vertex has two sets (0 and 1).", nameof(model));
                }
            }

            if (RangeProblem(material) is { } problem)
            {
                throw new ArgumentException($"Material '{material.Name}' has a {problem}.", nameof(model));
            }
        }
    }

    private static byte[] MetaBytes(ModelData model, WmdlWriteOptions options, int skinBytes, int ragdollBytes)
    {
        var meta = new MetaWriter();
        meta.U32(0); // flags: none
        meta.String(model.Name);
        meta.V3(model.BoundsMin);
        meta.V3(model.BoundsMax);

        meta.U32((uint)model.Textures.Count);
        for (int i = 0; i < model.Textures.Count; i++)
        {
            meta.String(model.Textures[i].Name);
            meta.U64(options.TextureUids.Count == 0 ? 0 : options.TextureUids[i].Value);
        }

        meta.U32((uint)model.Materials.Count);
        for (int i = 0; i < model.Materials.Count; i++)
        {
            WmdlMaterialSlot slot = options.MaterialSlots.Count == 0 ? default : options.MaterialSlots[i];
            meta.U64(slot.Uid.Value);
            meta.String(slot.Remap.ToString());
            WriteMaterial(meta, model.Materials[i]);
        }

        meta.U32((uint)model.Meshes.Count);
        foreach (MeshData mesh in model.Meshes)
        {
            meta.String(mesh.Name);
            meta.I32(mesh.MaterialIndex);
            meta.V3(mesh.BoundsMin);
            meta.V3(mesh.BoundsMax);
            meta.U32((uint)mesh.Vertices.Length);
            meta.U32((uint)mesh.Indices.Length);
        }

        meta.U32((uint)model.Instances.Count);
        foreach (MeshInstance instance in model.Instances)
        {
            meta.I32(instance.Mesh);
            meta.Mat(instance.World);
        }

        meta.U32((uint)model.Lights.Count);
        foreach (LightData light in model.Lights)
        {
            meta.String(light.Name);
            meta.U8((byte)light.Kind);
            meta.V3(light.Color);
            meta.F32(light.Intensity);
            meta.F32(light.Range);
            meta.F32(light.InnerConeAngle);
            meta.F32(light.OuterConeAngle);
            meta.V3(light.Position);
            meta.V3(light.Direction);
        }

        meta.U32((uint)options.Sockets.Count);
        foreach (ImportSocket socket in options.Sockets)
        {
            meta.String(socket.Name);
            meta.String(socket.Node);
            meta.V3(socket.Position);
            meta.F32(socket.Rotation.X);
            meta.F32(socket.Rotation.Y);
            meta.F32(socket.Rotation.Z);
            meta.F32(socket.Rotation.W);
        }

        ModelCollision? collision = options.Collision;
        meta.U8((byte)(collision?.Kind ?? CollisionKind.None));
        switch (collision?.Kind)
        {
            case CollisionKind.Box:
                meta.V3(collision.BoxCenter);
                meta.V3(collision.BoxHalfExtents);
                break;
            case CollisionKind.ConvexHull or CollisionKind.Decomposed:
                meta.U32((uint)collision.Hulls.Count);
                foreach (Vector3[] hull in collision.Hulls)
                {
                    meta.U32((uint)hull.Length);
                }

                break;
            case CollisionKind.Mesh:
                meta.U32((uint)collision.MeshVertices.Length);
                meta.U32((uint)collision.MeshIndices.Length);
                break;
        }

        foreach (MeshData mesh in model.Meshes)
        {
            meta.U32((uint)(mesh.Clusters?.LodIndices.Length ?? 0));
            meta.U32((uint)(mesh.Clusters?.Clusters.Length ?? 0));
        }

        meta.U32((uint)skinBytes);
        meta.U32((uint)(options.Ragdoll?.Parts.Count ?? 0));
        meta.U32((uint)ragdollBytes);
        meta.String(options.Skeleton.ToString());
        return meta.ToArray();
    }

    private static void WriteMaterial(MetaWriter meta, MaterialData material)
    {
        meta.String(material.Name);
        meta.V4(material.BaseColorFactor);
        WriteTexture(meta, material.BaseColorTexture);
        meta.F32(material.MetallicFactor);
        meta.F32(material.RoughnessFactor);
        WriteTexture(meta, material.MetallicRoughnessTexture);
        WriteTexture(meta, material.NormalTexture);
        meta.F32(material.NormalScale);
        WriteTexture(meta, material.OcclusionTexture);
        meta.F32(material.OcclusionStrength);
        meta.V3(material.EmissiveFactor);
        WriteTexture(meta, material.EmissiveTexture);
        meta.U8((byte)material.AlphaMode);
        meta.F32(material.AlphaCutoff);
        meta.Bool(material.DoubleSided);
        meta.Bool(material.Unlit);
        meta.F32(material.ClearcoatFactor);
        WriteTexture(meta, material.ClearcoatTexture);
        meta.F32(material.ClearcoatRoughnessFactor);
        WriteTexture(meta, material.ClearcoatRoughnessTexture);
        WriteTexture(meta, material.ClearcoatNormalTexture);
        meta.F32(material.ClearcoatNormalScale);
        meta.V3(material.SheenColorFactor);
        WriteTexture(meta, material.SheenColorTexture);
        meta.F32(material.SheenRoughnessFactor);
        WriteTexture(meta, material.SheenRoughnessTexture);
        meta.F32(material.SpecularFactor);
        WriteTexture(meta, material.SpecularTexture);
        meta.V3(material.SpecularColorFactor);
        WriteTexture(meta, material.SpecularColorTexture);
        meta.F32(material.Ior);
        meta.F32(material.AnisotropyStrength);
        meta.F32(material.AnisotropyRotation);
        WriteTexture(meta, material.AnisotropyTexture);
    }

    private static void WriteTexture(MetaWriter meta, TextureRef? texture)
    {
        meta.Bool(texture is not null);
        if (texture is { } value)
        {
            meta.I32(value.Texture);
            meta.I32(value.TexCoord);
            meta.V2(value.Offset);
            meta.V2(value.Scale);
            meta.F32(value.Rotation);
        }
    }

    // ---- Dump -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Writes the <c>META</c> of a model as <c>name = value</c> lines, and which blocks hold each mesh (the dumper that <c>--dump</c> uses for the magic <c>WMDL</c>).</summary>
    public static void Dump(BinaryAsset asset, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(output);
        WmdlFile file;
        try
        {
            file = FromContainer(asset);
        }
        catch (ContentException e)
        {
            output.WriteLine("invalid = " + Clean(e.Message));
            return;
        }

        string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);
        string V(Vector3 v) => $"{F(v.X)} {F(v.Y)} {F(v.Z)}";
        string I(long value) => value.ToString(CultureInfo.InvariantCulture);

        output.WriteLine($"name = {Clean(file.ModelName)}");
        output.WriteLine($"bounds = {V(file.BoundsMin)} .. {V(file.BoundsMax)}");
        output.WriteLine($"textures = {I(file.Textures.Count)}");
        for (int i = 0; i < file.Textures.Count; i++)
        {
            output.WriteLine($"texture {I(i)} = {Clean(file.Textures[i].Name)}, {(file.Textures[i].Uid.IsNone ? "no uid" : file.Textures[i].Uid.ToString())}");
        }

        output.WriteLine($"materials = {I(file.MaterialCount)}");
        for (int i = 0; i < file.MaterialCount; i++)
        {
            MaterialData material = file._materialData[i];
            WmdlMaterialSlot slot = file.MaterialSlots[i];
            string textures = string.Join(' ', new (string, TextureRef?)[]
                {
                    ("base", material.BaseColorTexture), ("metallic_roughness", material.MetallicRoughnessTexture), ("normal", material.NormalTexture), ("occlusion", material.OcclusionTexture), ("emissive", material.EmissiveTexture),
                    ("clearcoat", material.ClearcoatTexture), ("clearcoat_roughness", material.ClearcoatRoughnessTexture), ("clearcoat_normal", material.ClearcoatNormalTexture), ("sheen_color", material.SheenColorTexture), ("sheen_roughness", material.SheenRoughnessTexture),
                    ("specular", material.SpecularTexture), ("specular_color", material.SpecularColorTexture), ("anisotropy", material.AnisotropyTexture),
                }
                .Where(t => t.Item2 is not null).Select(t => $"{t.Item1}={t.Item2!.Value.Texture}"));
            output.WriteLine($"material {I(i)} = {Clean(material.Name)}, {(slot.Uid.IsNone ? "no uid" : slot.Uid.ToString())}, alpha {material.AlphaMode}, double sided {(material.DoubleSided ? "yes" : "no")}, unlit {(material.Unlit ? "yes" : "no")}, base colour {F(material.BaseColorFactor.X)} {F(material.BaseColorFactor.Y)} {F(material.BaseColorFactor.Z)} {F(material.BaseColorFactor.W)}, metallic {F(material.MetallicFactor)}, roughness {F(material.RoughnessFactor)}, textures [{textures}]");
            if (material.HasClearcoat)
            {
                output.WriteLine($"material {I(i)} clearcoat = {F(material.ClearcoatFactor)}, roughness {F(material.ClearcoatRoughnessFactor)}");
            }

            if (material.HasSheen)
            {
                output.WriteLine($"material {I(i)} sheen = {V(material.SheenColorFactor)}, roughness {F(material.SheenRoughnessFactor)}");
            }

            if (material.HasSpecularOverride)
            {
                output.WriteLine($"material {I(i)} specular = {F(material.SpecularFactor)}, colour {V(material.SpecularColorFactor)}, ior {F(material.Ior)}");
            }

            if (material.HasAnisotropy)
            {
                output.WriteLine($"material {I(i)} anisotropy = {F(material.AnisotropyStrength)}, rotation {F(material.AnisotropyRotation)}");
            }

            if (!slot.Remap.IsEmpty)
            {
                output.WriteLine($"material {I(i)} remap = {Clean(slot.Remap.ToString())}");
            }
        }

        output.WriteLine($"meshes = {I(file.MeshCount)}");
        for (int i = 0; i < file.MeshCount; i++)
        {
            Mesh mesh = file._meshes[i];
            output.WriteLine($"mesh {I(i)} = {Clean(mesh.Name)}, material {I(mesh.Material)}, {I(mesh.VertexCount)} vertices in {BinaryAsset.FourccText(VertexKind(i))}, {I(mesh.IndexCount)} indices in {BinaryAsset.FourccText(IndexKind(i))}, bounds {V(mesh.BoundsMin)} .. {V(mesh.BoundsMax)}");
            if (mesh.ClusterCount > 0)
            {
                output.WriteLine($"mesh {I(i)} clusters = {I(mesh.ClusterCount)} in {BinaryAsset.FourccText(ClusterKindId)}, {I(mesh.LodIndexCount)} indices of levels of detail after its own in {BinaryAsset.FourccText(IndexKind(i))}");
            }
        }

        output.WriteLine($"nodes = {I(file.NodeCount)}");
        for (int i = 0; i < file.NodeCount; i++)
        {
            MeshInstance node = file._instances[i];
            output.WriteLine($"node {I(i)} = mesh {I(node.Mesh)}, at {F(node.World.M41)} {F(node.World.M42)} {F(node.World.M43)}");
        }

        output.WriteLine($"lights = {I(file._lights.Length)}");
        foreach (LightData light in file._lights)
        {
            output.WriteLine($"light = {Clean(light.Name)}, {light.Kind}, intensity {F(light.Intensity)}");
        }

        if (!file.Skeleton.IsEmpty)
        {
            output.WriteLine($"skeleton = {Clean(file.Skeleton.ToString())}");
        }

        output.WriteLine($"sockets = {I(file.Sockets.Count)}");
        foreach (ImportSocket socket in file.Sockets)
        {
            output.WriteLine($"socket = {Clean(socket.Name)}, node '{Clean(socket.Node)}', position {V(socket.Position)}, rotation {F(socket.Rotation.X)} {F(socket.Rotation.Y)} {F(socket.Rotation.Z)} {F(socket.Rotation.W)}");
        }

        CollisionInfo collision = file._collision;
        output.WriteLine($"collision = {collision.Kind switch { CollisionKind.None => "none", CollisionKind.Box => "box", CollisionKind.ConvexHull => "convex_hull", CollisionKind.Decomposed => "decomposed", _ => "mesh" }}");
        switch (collision.Kind)
        {
            case CollisionKind.Box:
                output.WriteLine($"collision box = center {V(collision.Center)}, half extents {V(collision.HalfExtents)}");
                break;
            case CollisionKind.ConvexHull or CollisionKind.Decomposed:
                output.WriteLine($"collision hulls = {I(collision.HullPoints.Length)}, points {string.Join(' ', collision.HullPoints.Select(p => I(p)))} in {BinaryAsset.FourccText(CollisionKindId)}");
                break;
            case CollisionKind.Mesh:
                output.WriteLine($"collision mesh = {I(collision.MeshVertices)} vertices, {I(collision.MeshIndices / 3)} triangles in {BinaryAsset.FourccText(CollisionKindId)}");
                break;
        }

        output.WriteLine($"skin = {(file.HasSkin ? I(file._extras.SkinBytes) + " bytes in " + BinaryAsset.FourccText(SkinKindId) : "none")}");
        output.WriteLine($"ragdoll = {(file._extras.RagdollParts == 0 ? "none" : I(file._extras.RagdollParts) + " parts, " + I(file._extras.RagdollBytes) + " bytes in " + BinaryAsset.FourccText(RagdollKindId))}");
    }

    private static string Clean(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            text.Append(char.IsControl(c) ? '?' : c);
        }

        return text.ToString();
    }

    // ---- META primitives ------------------------------------------------------------------------------------------------------------

    private sealed class MetaWriter
    {
        private readonly List<byte> _bytes = [];

        public byte[] ToArray() => _bytes.ToArray();

        public void U8(byte value) => _bytes.Add(value);

        public void Bool(bool value) => U8(value ? (byte)1 : (byte)0);

        public void U16(ushort value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
            _bytes.AddRange(bytes);
        }

        public void U32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            _bytes.AddRange(bytes);
        }

        public void I32(int value) => U32((uint)value);

        public void U64(ulong value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            _bytes.AddRange(bytes);
        }

        public void F32(float value) => U32((uint)BitConverter.SingleToInt32Bits(value));

        public void String(string value)
        {
            byte[] bytes = Strict.GetBytes(value);
            U32((uint)bytes.Length);
            _bytes.AddRange(bytes);
        }

        public void V2(Vector2 v)
        {
            F32(v.X);
            F32(v.Y);
        }

        public void V3(Vector3 v)
        {
            F32(v.X);
            F32(v.Y);
            F32(v.Z);
        }

        public void V4(Vector4 v)
        {
            F32(v.X);
            F32(v.Y);
            F32(v.Z);
            F32(v.W);
        }

        public void Mat(Matrix4x4 m)
        {
            F32(m.M11);
            F32(m.M12);
            F32(m.M13);
            F32(m.M14);
            F32(m.M21);
            F32(m.M22);
            F32(m.M23);
            F32(m.M24);
            F32(m.M31);
            F32(m.M32);
            F32(m.M33);
            F32(m.M34);
            F32(m.M41);
            F32(m.M42);
            F32(m.M43);
            F32(m.M44);
        }
    }

    /// <summary>UTF-8 that refuses a string that is not text (a lone surrogate) and a byte sequence that is not UTF-8.</summary>
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed class MetaReader(ReadOnlyMemory<byte> meta, string origin, string section = "META")
    {
        private int _position;

        public string Origin => origin;

        private int Left => meta.Length - _position;

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > Left)
            {
                throw Wrong(origin, $"has a {section} that ends in the middle of a field");
            }

            ReadOnlySpan<byte> span = meta.Span.Slice(_position, count);
            _position += count;
            return span;
        }

        public void End()
        {
            if (Left != 0)
            {
                throw Wrong(origin, $"has {Left} bytes in its {section} after the last field");
            }
        }

        public byte U8() => Take(1)[0];

        public bool Bool() => U8() switch
        {
            0 => false,
            1 => true,
            _ => throw Wrong(origin, $"has a flag in its {section} that is neither 0 nor 1"),
        };

        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        /// <summary>Checks that at least <paramref name="bytes"/> are left, before anything is allocated for them.</summary>
        public void Need(long bytes, string what)
        {
            if (bytes < 0 || bytes > Left)
            {
                throw Wrong(origin, $"has {what} that need {bytes} bytes of its {section} and {Left} are left");
            }
        }

        public int I32() => (int)U32();

        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        public float F32() => BitConverter.Int32BitsToSingle(I32());

        public int ToInt(uint value) => value > int.MaxValue ? throw Wrong(origin, $"has a count ({value}) that is too large") : (int)value;

        /// <summary>A count of entries that take at least <paramref name="minimum"/> bytes each: at most <paramref name="limit"/>, and no more than the bytes that are left could hold.</summary>
        public int Count(int limit, int minimum, string what)
        {
            uint count = U32();
            if (count > (uint)limit || (long)count * minimum > Left)
            {
                throw Wrong(origin, $"claims {count} {what}; at most {Math.Min(limit, Left / minimum)} fit in it");
            }

            return (int)count;
        }

        public string String()
        {
            uint length = U32();
            if (length > Left)
            {
                throw Wrong(origin, $"has a string in its {section} that is longer than the rest of it");
            }

            try
            {
                return Strict.GetString(Take((int)length));
            }
            catch (ArgumentException)
            {
                throw Wrong(origin, $"has a string in its {section} that is not UTF-8");
            }
        }

        public AlphaMode Alpha()
        {
            byte value = U8();
            return System.Enum.IsDefined((AlphaMode)value) ? (AlphaMode)value : throw Wrong(origin, $"has an alpha mode ({value}) in its {section} that this engine does not know");
        }

        public Vector2 V2() => new(F32(), F32());

        public Vector3 V3() => new(F32(), F32(), F32());

        public Vector4 V4() => new(F32(), F32(), F32(), F32());

        public Matrix4x4 Mat() => new(
            F32(), F32(), F32(), F32(),
            F32(), F32(), F32(), F32(),
            F32(), F32(), F32(), F32(),
            F32(), F32(), F32(), F32());
    }
}
