using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>How a draw is sorted into passes.</summary>
internal enum DrawClass
{
    Opaque,
    Mask,
    Blend,
}

/// <summary>
/// One mesh instance of a model (a glTF node that has a mesh), ready to draw. Everything is in the model's own space: the world matrix keeps its rotation and scale but not its
/// translation, which is <see cref="Offset"/>, because the renderer adds the offset from the camera to it every frame in double precision.
/// </summary>
internal readonly record struct ModelNode(
    Matrix4x4 World,
    Matrix4x4 Normal,
    Vector3 Offset,
    uint VertexOffset,
    uint VertexCount,
    int SkinIndex,
    uint Material,
    Vector3 BoxCenter,
    Vector3 BoxExtents,
    uint FirstIndex,
    uint IndexCount,
    DrawClass Class,
    bool DoubleSided,
    LodClusters Lod = default);

/// <summary>
/// A mesh's clusters on the GPU (Docs/engine/graphics/cluster-lod.md): the address of its first <see cref="GpuLodCluster"/> in the model's cluster buffer, how many it has, how many of them are level 0's (the most a
/// cut draws), and what the CPU knows of each level (<see cref="LodLevel"/>), measured from <see cref="Center"/>. The default is a mesh without levels of detail, which is drawn whole.
/// </summary>
internal readonly record struct LodClusters(ulong Address, uint Count, uint Level0, Vector3 Center, LodLevel[] Levels)
{
    public bool IsEmpty => Count == 0;

    public static LodClusters Of(ClusterHierarchy hierarchy, ulong address, Vector3 center)
    {
        ClusterData[] clusters = hierarchy.Clusters;
        var levels = new List<LodLevel>();
        for (int first = 0, next; first < clusters.Length; first = next)
        {
            next = first;
            uint roots = 0;
            float minError = float.PositiveInfinity;
            float maxParentError = 0f;
            float reach = 0f;
            float parentReach = 0f;
            for (; next < clusters.Length && clusters[next].Level == clusters[first].Level; next++)
            {
                ClusterData c = clusters[next];
                minError = MathF.Min(minError, c.Error);
                reach = MathF.Max(reach, Vector3.Distance(new Vector3(c.Bounds.X, c.Bounds.Y, c.Bounds.Z), center));
                if (float.IsPositiveInfinity(c.ParentError))
                {
                    roots++;
                    continue;
                }

                maxParentError = MathF.Max(maxParentError, c.ParentError);
                parentReach = MathF.Max(parentReach, Vector3.Distance(new Vector3(c.ParentBounds.X, c.ParentBounds.Y, c.ParentBounds.Z), center) + c.ParentBounds.W);
            }

            levels.Add(new LodLevel((uint)first, (uint)(next - first), roots, minError, maxParentError, reach, parentReach));
        }

        return new LodClusters(address, (uint)clusters.Length, levels.Count > 0 ? levels[0].Count : 0, center, [.. levels]);
    }
}

/// <summary>
/// One level of a mesh's clusters: where they are and how many, how many have nothing above them (they are drawn from any distance their own error allows), and what bounds the choice of all of them at once: the
/// smallest error, the largest of a parent, and how far the centres of their spheres and the far sides of their parents' are from the mesh's.
/// </summary>
internal readonly record struct LodLevel(uint First, uint Count, uint Roots, float MinError, float MaxParentError, float Reach, float ParentReach);

/// <summary>
/// A <see cref="ModelData"/> on the GPU: its vertices and materials in buffers, its indices in the device's <see cref="GeometryPool"/>, its textures in the bindless heap. It is placed in the world any number of times (by a
/// <see cref="RenderScene"/>, or by entities with a <see cref="ModelRenderer"/>); each placement costs one instance record per mesh instance, never another copy of the data.
/// </summary>
public sealed unsafe class GpuModel : IDisposable
{
    private static long s_nextId;

    /// <summary>A number that is this object's alone for the life of the process: the path tracer tells a model or a material that took the place of another (at the same addresses) from the one it was.</summary>
    internal long Id { get; } = Interlocked.Increment(ref s_nextId);

    private readonly GraphicsDevice _device;
    private readonly GeometryPool _pool;
    private readonly GpuTextureSet _textures;
    private AccelerationStructure?[]? _nodeBlas;
    private Dictionary<(uint FirstIndex, uint VertexOffset, uint IndexCount, bool Opaque), AccelerationStructure>? _blas;
    private bool _freed;

    internal GpuModel(GraphicsDevice device, GeometryPool pool, ModelData model, TextureQuality quality = TextureQuality.High, TextureStreamer? streamer = null)
    {
        _device = device;
        _pool = pool;
        Name = model.Name;
        MaterialNames = [.. model.Materials.Select(m => m.Name)];
        Parts = ModelPart.Of(model);
        BoundsMin = model.BoundsMin;
        BoundsMax = model.BoundsMax;
        Skins = model.Skins;
        Animations = model.Animations;
        Lights = [.. model.Lights.Where(l => l.Kind != LightKind.Directional)];
        LightData? sun = model.Lights.FirstOrDefault(l => l.Kind == LightKind.Directional);
        if (sun is not null)
        {
            SunDirection = -sun.Direction;
            SunColor = sun.Color * sun.Intensity;
        }

        _textures = new GpuTextureSet(device, model.Textures, quality, streamer, instrumented: true);
        try
        {
            Materials = CreateMaterials(model, _textures);
            MaterialUses = StreamedUse.Register(model.Materials, _textures.Streamed, Materials);
            UploadGeometry(model);
            NodeUvDensity = streamer is not null ? UvDensity.OfNodes(model) : [];
        }
        catch
        {
            DisposeAfterWaitIdle(); // no frame has seen what was made so far
            throw;
        }

        GpuBytes = Vertices.Size + (SkinVertices?.Size ?? 0) + ((ulong)IndexRange.Count * sizeof(uint)) + (Clusters?.Size ?? 0) + Materials.Size;
    }

    /// <summary>
    /// What the model takes on the GPU besides its textures: its vertex, skin vertex, cluster and material buffers and its range of the geometry pool. (The textures are the <see cref="TextureStreamer"/>'s: their levels come and go.)
    /// What <see cref="ModelLibrary"/> counts against its budget.
    /// </summary>
    public ulong GpuBytes { get; }

    public string Name { get; }

    /// <summary>The names of the model's materials, in slot order: slot <c>i</c> is the material every mesh instance with that index uses, and what <see cref="MaterialSlots"/> can replace.</summary>
    public IReadOnlyList<string> MaterialNames { get; }

    /// <summary>The mesh instances' boxes and material slots, for picking (see <see cref="ModelPart"/>).</summary>
    public IReadOnlyList<ModelPart> Parts { get; }

    /// <summary>The box around the model, in its own space.</summary>
    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    /// <summary>Point and spot lights the model came with, in its own space.</summary>
    public IReadOnlyList<LightData> Lights { get; }

    /// <summary>The direction toward the model's sun (when it has a directional light), and its color times illuminance (zero when it has none).</summary>
    public Vector3? SunDirection { get; }

    public Vector3 SunColor { get; }

    /// <summary>The number of mesh instances: the draws one placement of the model makes.</summary>
    public int MeshCount => Nodes.Length;

    /// <summary>Skeletal skins imported with this model.</summary>
    public IReadOnlyList<SkinData> Skins { get; }

    /// <summary>Animation clips imported with this model.</summary>
    public IReadOnlyList<AnimationClipData> Animations { get; }

    /// <summary>True when this model has at least one skin and uploaded skinning vertex weights.</summary>
    public bool IsSkinned => SkinVertices is not null;

    internal GpuBuffer Vertices { get; private set; }

    internal GpuBuffer? SkinVertices { get; private set; }

    /// <summary>
    /// Where the model's indices are in the geometry pool: every mesh's draw starts at its <see cref="ModelNode.FirstIndex"/>, counted from the start of the range's buffer; a mesh with levels of detail has their indices
    /// right after its own.
    /// </summary>
    internal IndexRange IndexRange { get; private set; }

    /// <summary>The clusters of the meshes that have levels of detail (<see cref="GpuLodCluster"/>, mesh after mesh), null when none has.</summary>
    internal GpuBuffer? Clusters { get; private set; }

    internal GpuBuffer Materials { get; }

    internal ModelNode[] Nodes { get; private set; }

    /// <summary>For each material, the streamed textures it samples (empty when none is streamed), for the demand the renderer asks of the texture streamer.</summary>
    internal StreamedUse[][] MaterialUses { get; }

    /// <summary>For each mesh instance (parallel to <see cref="Nodes"/>), how many units of each texture coordinate set cover a unit of the model's space; empty when the model was made without a texture streamer.</summary>
    internal Vector2[] NodeUvDensity { get; }

    /// <summary>Whether some texture of the model is streamed (its levels come and go).</summary>
    internal bool HasStreamedTextures => _textures.HasStreamed;

    /// <summary>The bottom-level acceleration structure of mesh instance <paramref name="node"/> (an index of <see cref="Nodes"/>), or null when ray tracing has not built one (it has none until a frame draws the model with ray tracing on).</summary>
    internal AccelerationStructure? BlasOf(int node) => _nodeBlas?[node];

    /// <summary>The bottom-level structures the model has made (mesh instances of one mesh share one), and the memory they take.</summary>
    internal int BlasCount => _blas?.Count ?? 0;

    /// <summary>
    /// Makes the bottom-level acceleration structure of mesh instance <paramref name="node"/>, or finds the one an instance of the same mesh made: its memory only, the caller records the build of a new one
    /// (<paramref name="isNew"/>) with <paramref name="geometry"/>. The triangles are read where they are, in the model's vertex buffer and the geometry pool's index buffer. The structure is opaque (every hit
    /// final) for a mesh of the opaque class, and offers its triangles to the shader as candidates otherwise (masked and blended meshes: the shader's alpha test decides). It is freed with the model.
    /// </summary>
    internal AccelerationStructure CreateBlas(int node, out TriangleGeometry geometry, out bool isNew)
    {
        ModelNode n = Nodes[node];
        bool opaque = n.Class == DrawClass.Opaque;
        geometry = new TriangleGeometry(
            Vertices.Address + ((ulong)n.VertexOffset * (ulong)sizeof(Vertex)),
            (uint)sizeof(Vertex),
            n.VertexCount,
            IndexRange.Buffer.Address + ((ulong)n.FirstIndex * sizeof(uint)),
            n.IndexCount,
            opaque);
        _nodeBlas ??= new AccelerationStructure?[Nodes.Length];
        _blas ??= [];
        var key = (n.FirstIndex, n.VertexOffset, n.IndexCount, opaque);
        if (_blas.TryGetValue(key, out AccelerationStructure? existing))
        {
            _nodeBlas[node] = existing;
            isNew = false;
            return existing;
        }

        AccelerationStructure blas = _device.CreateBlas(geometry, $"BLAS {Name}");
        _blas[key] = blas;
        _nodeBlas[node] = blas;
        isNew = true;
        return blas;
    }

    internal static GpuSampler CreateSampler(GraphicsDevice device, SamplerData sampler)
    {
        static AddressMode Wrap(TextureWrap w) => w switch
        {
            TextureWrap.ClampToEdge => AddressMode.ClampToEdge,
            TextureWrap.MirroredRepeat => AddressMode.MirroredRepeat,
            _ => AddressMode.Repeat,
        };

        return device.CreateSampler(
            new SamplerDescription(
                sampler.Filter == TextureFilter.Nearest ? Filter.Nearest : Filter.Linear,
                sampler.Mipmaps && sampler.Filter == TextureFilter.Linear ? MipmapMode.Linear : MipmapMode.Nearest,
                Wrap(sampler.WrapU),
                sampler.Filter == TextureFilter.Linear ? TextureStreamPolicy.MaxAnisotropy : 1f),
            "Material sampler");
    }

    private GpuBuffer CreateMaterials(ModelData model, GpuTextureSet textures)
    {
        var materials = new GpuMaterial[Math.Max(1, model.Materials.Count)];
        for (int m = 0; m < model.Materials.Count; m++)
        {
            materials[m] = MakeMaterial(model.Materials[m], textures.Images, textures.Samplers, textures.Streamed);
        }

        return _device.CreateBuffer(MemoryMarshal.AsBytes<GpuMaterial>(materials), BufferUsage.Storage, "Materials");
    }

    /// <summary>
    /// The material as the shader reads it: <paramref name="imageIndex"/> and <paramref name="samplerIndex"/> are the bindless indices of the model's textures. A layer's flag is set only when the
    /// layer does something (a clearcoat with a weight, a sheen with a colour, an anisotropy with a strength, a specular colour, weight or index of refraction that is not the default), so that the
    /// shader skips the others: a material of the plain metallic-roughness model is shaded as it always was. A texture of <paramref name="streamed"/> (indexed like the images) that the GPU's feedback watches gives its
    /// stream id and the size of its level 0 to the slots that read it.
    /// </summary>
    internal static GpuMaterial MakeMaterial(MaterialData source, uint[] imageIndex, uint[] samplerIndex, IReadOnlyList<StreamedTexture?>? streamed = null)
    {
        uint flags = 0;
        flags |= source.AlphaMode == AlphaMode.Mask ? 1u : 0;
        flags |= source.AlphaMode == AlphaMode.Blend ? 2u : 0;
        flags |= source.DoubleSided ? 4u : 0;
        flags |= source.Unlit ? 8u : 0;
        flags |= source.NormalTexture is not null ? 16u : 0;
        flags |= source.HasClearcoat ? 32u : 0;
        flags |= source.HasSheen ? 64u : 0;
        flags |= source.HasAnisotropy ? 128u : 0;
        flags |= source.HasSpecularOverride ? 256u : 0;
        flags |= source.HasClearcoat && source.ClearcoatNormalTexture is not null ? 512u : 0;

        // Slot 0 of the bindless arrays is a white texel and a default sampler, which leaves a factor unchanged.
        TextureRef?[] slots = SlotRefs(source);
        uint Image(TextureRef? r) => r is { } t ? imageIndex[t.Texture] : 0;
        uint Sampler(TextureRef? r) => r is { } t ? samplerIndex[t.Texture] : 0;
        TextureRef? coat = slots[5];
        TextureRef? coatRoughness = slots[6];
        TextureRef? coatNormal = slots[7];
        TextureRef? sheenColor = slots[8];
        TextureRef? sheenRoughness = slots[9];
        TextureRef? anisotropy = slots[12];

        var gpu = new GpuMaterial
        {
            BaseColor = source.BaseColorFactor,
            EmissiveMetallic = new Vector4(source.EmissiveFactor, source.MetallicFactor),
            Shading = new Vector4(source.RoughnessFactor, source.NormalScale, source.OcclusionStrength, source.AlphaCutoff),
            Clearcoat = new Vector4(source.ClearcoatFactor, source.ClearcoatRoughnessFactor, source.ClearcoatNormalScale, 0f),
            Sheen = new Vector4(source.SheenColorFactor, source.SheenRoughnessFactor),
            Specular = new Vector4(source.SpecularColorFactor, source.SpecularFactor),
            Layers = new Vector4(source.Ior, source.AnisotropyStrength, MathF.Cos(source.AnisotropyRotation), MathF.Sin(source.AnisotropyRotation)),
        };

        gpu.Textures0 = new UInt4(Image(source.BaseColorTexture), Image(source.MetallicRoughnessTexture), Image(source.NormalTexture), Image(source.OcclusionTexture));
        gpu.Textures1 = new UInt4(Image(source.EmissiveTexture), flags, 0, 0); // the third is the texture coordinate sets, below
        gpu.Samplers0 = new UInt4(Sampler(source.BaseColorTexture), Sampler(source.MetallicRoughnessTexture), Sampler(source.NormalTexture), Sampler(source.OcclusionTexture));
        gpu.Samplers1 = new UInt4(Sampler(source.EmissiveTexture), 0, 0, 0);
        gpu.Textures2 = new UInt4(Image(coat), Image(coatRoughness), Image(coatNormal), Image(sheenColor));
        gpu.Textures3 = new UInt4(Image(sheenRoughness), Image(source.SpecularTexture), Image(source.SpecularColorTexture), Image(anisotropy));
        gpu.Samplers2 = new UInt4(Sampler(coat), Sampler(coatRoughness), Sampler(coatNormal), Sampler(sheenColor));
        gpu.Samplers3 = new UInt4(Sampler(sheenRoughness), Sampler(source.SpecularTexture), Sampler(source.SpecularColorTexture), Sampler(anisotropy));

        uint uvSets = 0;
        for (int s = 0; s < slots.Length; s++)
        {
            uvSets |= slots[s] is { TexCoord: 1 } ? 1u << s : 0;
            (Vector4 row0, Vector4 row1) = RenderScene.TransformRows(slots[s]);
            gpu.Transforms[s * 2] = row0;
            gpu.Transforms[(s * 2) + 1] = row1;
        }

        gpu.Textures1.Z = uvSets;

        if (streamed is not null)
        {
            Span<uint> ids = stackalloc uint[16];
            Span<uint> sizes = stackalloc uint[16];
            for (int s = 0; s < slots.Length; s++)
            {
                if (slots[s] is { } reference && reference.Texture >= 0 && reference.Texture < streamed.Count && streamed[reference.Texture] is { StreamId: not 0 } texture)
                {
                    ids[s] = texture.StreamId;
                    sizes[s] = (uint)Math.Min(texture.Width, 0xFFFF) | ((uint)Math.Min(texture.Height, 0xFFFF) << 16);
                }
            }

            gpu.StreamIds0 = new UInt4(ids[0], ids[1], ids[2], ids[3]);
            gpu.StreamIds1 = new UInt4(ids[4], ids[5], ids[6], ids[7]);
            gpu.StreamIds2 = new UInt4(ids[8], ids[9], ids[10], ids[11]);
            gpu.StreamIds3 = new UInt4(ids[12], ids[13], ids[14], ids[15]);
            gpu.StreamSizes0 = new UInt4(sizes[0], sizes[1], sizes[2], sizes[3]);
            gpu.StreamSizes1 = new UInt4(sizes[4], sizes[5], sizes[6], sizes[7]);
            gpu.StreamSizes2 = new UInt4(sizes[8], sizes[9], sizes[10], sizes[11]);
            gpu.StreamSizes3 = new UInt4(sizes[12], sizes[13], sizes[14], sizes[15]);
        }

        return gpu;
    }

    /// <summary>The number of texture slots of a material (<c>SLOT_*</c> in <c>common.slang</c>).</summary>
    internal const int TextureSlotCount = 13;

    /// <summary>
    /// The texture of each slot of a material, in the order of <c>SLOT_*</c> in <c>common.slang</c>, as the shader reads it: a layer's textures are left out (null, the white texel) when the layer is off: the shader does not
    /// read them, and the material does not keep them alive.
    /// </summary>
    internal static TextureRef?[] SlotRefs(MaterialData source) =>
    [
        source.BaseColorTexture, source.MetallicRoughnessTexture, source.NormalTexture, source.OcclusionTexture, source.EmissiveTexture,
        source.HasClearcoat ? source.ClearcoatTexture : null,
        source.HasClearcoat ? source.ClearcoatRoughnessTexture : null,
        source.HasClearcoat ? source.ClearcoatNormalTexture : null,
        source.HasSheen ? source.SheenColorTexture : null,
        source.HasSheen ? source.SheenRoughnessTexture : null,
        source.SpecularTexture, source.SpecularColorTexture,
        source.HasAnisotropy ? source.AnisotropyTexture : null,
    ];

    /// <summary>The byte offset in a <see cref="GpuMaterial"/> of the bindless index of each texture slot (<see cref="SlotRefs"/>).</summary>
    internal static readonly int[] SlotOffsets = ComputeSlotOffsets();

    private static int[] ComputeSlotOffsets()
    {
        GpuMaterial material = default;
        byte* start = (byte*)&material;
        int T0 = (int)((byte*)&material.Textures0 - start);
        int T1 = (int)((byte*)&material.Textures1 - start);
        int T2 = (int)((byte*)&material.Textures2 - start);
        int T3 = (int)((byte*)&material.Textures3 - start);
        const int word = sizeof(uint);
        return
        [
            T0, T0 + word, T0 + (2 * word), T0 + (3 * word), T1,
            T2, T2 + word, T2 + (2 * word), T2 + (3 * word),
            T3, T3 + word, T3 + (2 * word), T3 + (3 * word),
        ];
    }

    /// <summary>Puts the vertices, indices and clusters on the GPU. Each is kept as soon as it is made, so that a model that fails halfway frees it.</summary>
    [MemberNotNull(nameof(Vertices), nameof(Nodes))]
    private void UploadGeometry(ModelData model)
    {
        int vertexCount = model.Meshes.Sum(m => m.Vertices.Length);
        int indexCount = model.Meshes.Sum(m => m.Indices.Length + (m.Clusters?.LodIndices.Length ?? 0));
        bool hasAnySkin = model.Skins.Count > 0 && model.Meshes.Any(m => m.SkinVertices is { Length: > 0 });
        var vertices = new Vertex[Math.Max(1, vertexCount)];
        SkinVertex[]? skinVertices = hasAnySkin ? new SkinVertex[Math.Max(1, vertexCount)] : null;
        var indices = new uint[Math.Max(1, indexCount)];
        IndexRange range = IndexRange = _pool.Allocate((uint)indices.Length);
        var vertexOffsets = new uint[model.Meshes.Count];
        var firstIndices = new uint[model.Meshes.Count];
        int vertexCursor = 0;
        int indexCursor = 0;
        for (int i = 0; i < model.Meshes.Count; i++)
        {
            MeshData mesh = model.Meshes[i];
            vertexOffsets[i] = (uint)vertexCursor;
            firstIndices[i] = (uint)indexCursor;
            mesh.Vertices.CopyTo(vertices, vertexCursor);
            if (skinVertices is not null)
            {
                if (mesh.SkinVertices is { Length: > 0 } sv)
                {
                    sv.AsSpan(0, Math.Min(sv.Length, mesh.Vertices.Length)).CopyTo(skinVertices.AsSpan(vertexCursor));
                }
                else
                {
                    skinVertices.AsSpan(vertexCursor, mesh.Vertices.Length).Fill(new SkinVertex(0, 0, 0, 0, Vector4.UnitX));
                }
            }

            mesh.Indices.CopyTo(indices, indexCursor);
            mesh.Clusters?.LodIndices.CopyTo(indices, indexCursor + mesh.Indices.Length);
            vertexCursor += mesh.Vertices.Length;
            indexCursor += mesh.Indices.Length + (mesh.Clusters?.LodIndices.Length ?? 0);
        }

        LodClusters[] lods = UploadClusters(model);

        int defaultMaterial = 0;
        var nodes = new ModelNode[model.Instances.Count];
        for (int i = 0; i < model.Instances.Count; i++)
        {
            MeshInstance instance = model.Instances[i];
            MeshData mesh = model.Meshes[instance.Mesh];
            int materialIndex = mesh.MaterialIndex >= 0 ? mesh.MaterialIndex : defaultMaterial;
            MaterialData material = model.Materials[materialIndex];
            Vector3 center = Vector3.Transform((mesh.BoundsMin + mesh.BoundsMax) * 0.5f, instance.World);
            nodes[i] = new ModelNode(
                instance.World with { Translation = Vector3.Zero }, // the translation is added every frame, relative to the camera
                NormalMatrix(instance.World),
                instance.World.Translation,
                vertexOffsets[instance.Mesh],
                (uint)mesh.Vertices.Length,
                instance.SkinIndex,
                (uint)materialIndex,
                center,
                RenderScene.WorldExtents((mesh.BoundsMax - mesh.BoundsMin) * 0.5f, instance.World),
                range.First + firstIndices[instance.Mesh],
                (uint)mesh.Indices.Length,
                material.AlphaMode switch { AlphaMode.Mask => DrawClass.Mask, AlphaMode.Blend => DrawClass.Blend, _ => DrawClass.Opaque },
                material.DoubleSided,
                lods[instance.Mesh]);
        }

        // The vertices are what a bottom-level acceleration structure is built from, when the device has them.
        Vertices = _device.CreateBuffer(MemoryMarshal.AsBytes<Vertex>(vertices), BufferUsage.Storage | BufferUsage.AccelerationStructureInput, "Model vertices");
        SkinVertices = skinVertices is not null ? _device.CreateBuffer(MemoryMarshal.AsBytes<SkinVertex>(skinVertices), BufferUsage.Storage, "Model skin vertices") : null;
        _pool.Upload(range, indices);
        Nodes = nodes;
    }

    /// <summary>
    /// What turns the normals of a mesh placed by <paramref name="world"/>: the transpose of its inverse. A node flattened on an axis has no inverse, and its surface faces the way the cofactors say; a little of the matrix
    /// itself keeps a normal that lies in the plane it was flattened to from becoming zero.
    /// </summary>
    internal static Matrix4x4 NormalMatrix(in Matrix4x4 world)
    {
        if (Matrix4x4.Invert(world, out Matrix4x4 inverse))
        {
            return Matrix4x4.Transpose(inverse);
        }

        var x = new Vector3(world.M11, world.M12, world.M13);
        var y = new Vector3(world.M21, world.M22, world.M23);
        var z = new Vector3(world.M31, world.M32, world.M33);
        float some = 1e-3f * MathF.Sqrt(x.LengthSquared() + y.LengthSquared() + z.LengthSquared());
        Vector3 nx = Vector3.Cross(y, z) + (x * some);
        Vector3 ny = Vector3.Cross(z, x) + (y * some);
        Vector3 nz = Vector3.Cross(x, y) + (z * some);
        return new Matrix4x4(nx.X, nx.Y, nx.Z, 0, ny.X, ny.Y, ny.Z, 0, nz.X, nz.Y, nz.Z, 0, 0, 0, 0, 1);
    }

    /// <summary>The clusters of every mesh that has levels of detail in one buffer, and where each mesh's are (the default for a mesh without).</summary>
    private LodClusters[] UploadClusters(ModelData model)
    {
        var lods = new LodClusters[model.Meshes.Count];
        int total = model.Meshes.Sum(m => m.Clusters?.Clusters.Length ?? 0);
        if (total == 0)
        {
            return lods;
        }

        var clusters = new GpuLodCluster[total];
        var firsts = new int[model.Meshes.Count];
        int cursor = 0;
        for (int i = 0; i < model.Meshes.Count; i++)
        {
            firsts[i] = cursor;
            foreach (ClusterData c in model.Meshes[i].Clusters?.Clusters ?? [])
            {
                clusters[cursor++] = new GpuLodCluster { Bounds = c.Bounds, ParentBounds = c.ParentBounds, FirstIndex = c.FirstIndex, IndexCount = c.IndexCount, Error = c.Error, ParentError = c.ParentError };
            }
        }

        GpuBuffer buffer = Clusters = _device.CreateBuffer(MemoryMarshal.AsBytes<GpuLodCluster>(clusters), BufferUsage.Storage, "Model clusters");
        for (int i = 0; i < model.Meshes.Count; i++)
        {
            if (model.Meshes[i].Clusters is { } hierarchy)
            {
                lods[i] = LodClusters.Of(hierarchy, buffer.Address + ((ulong)firsts[i] * (ulong)sizeof(GpuLodCluster)), (model.Meshes[i].BoundsMin + model.Meshes[i].BoundsMax) * 0.5f);
            }
        }

        return lods;
    }

    /// <summary>Waits for the GPU to finish with the model, then frees it. Draw frames that use a model before disposing it.</summary>
    public void Dispose()
    {
        _device.WaitIdle();
        DisposeAfterWaitIdle();
    }

    /// <summary>
    /// Frees the model without waiting for the GPU: the caller has waited for the device itself, after the last frame that used this model was submitted and with none since. It is for freeing several models
    /// with one wait (<see cref="Dispose"/> waits each time). Freeing a model a frame in flight still uses is a fault.
    /// </summary>
    public void DisposeAfterWaitIdle()
    {
        if (_freed)
        {
            return;
        }

        _textures.ReleaseStreamed(null);
        FreeResources();
    }

    /// <summary>
    /// Gives the model up without stopping the frame loop: it is not placed in any frame from now on, and what a frame in flight may still read (its buffers, its range of the pool, its image slots and images)
    /// is passed to <paramref name="retire"/>, which frees it once those frames have finished (<see cref="Frame.Defer"/>). The streamer stops managing the textures at once.
    /// </summary>
    internal void Retire(Action<IDisposable> retire)
    {
        if (_freed)
        {
            return;
        }

        _textures.ReleaseStreamed(retire);
        retire(new Deferred(FreeResources));
    }

    private void FreeResources()
    {
        _freed = true;
        _textures.Free();
        if (_blas is not null)
        {
            foreach (AccelerationStructure blas in _blas.Values)
            {
                blas.Dispose();
            }

            _blas.Clear();
            _nodeBlas = null;
        }

        // One that failed while it was made has only some of these.
        Vertices?.Dispose();
        SkinVertices?.Dispose();
        Clusters?.Dispose();
        _pool.Free(IndexRange);
        Materials?.Dispose();
    }

    private sealed class Deferred(Action free) : IDisposable
    {
        public void Dispose() => free();
    }
}
