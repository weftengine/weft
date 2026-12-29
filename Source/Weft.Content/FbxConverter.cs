using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Interop;
using Ufbx = Weft.Native.Ufbx;
using UfbxApi = Weft.Native.Ufbx.Ufbx;

namespace Weft.Content;

/// <summary>
/// Converts an FBX or OBJ file in memory into the bytes of a glTF 2.0 binary (<c>.glb</c>), so <see cref="GltfLoader"/> reads every model format through one path.
/// External files (<c>.mtl</c> material libraries and textures) are read only through <see cref="ContentOptions.ReadFile"/> and never leave the model's folder.
/// </summary>
internal static unsafe class FbxConverter
{
    private const string LogCategory = "Content";

    // glTF binary container header uses uint32 length and C# byte[] caps at Array.MaxLength (~2 GiB).
    private const long MaxGlbBytes = 2_000_000_000;

    private const ulong MinMemoryLimit = 256UL * 1024 * 1024;
    private const ulong MaxMemoryLimit = 4UL * 1024 * 1024 * 1024;

    private const int ComponentUnsignedShort = 5123;
    private const int ComponentUnsignedInt = 5125;
    private const int ComponentFloat = 5126;

    private const int WrapRepeat = 10497;
    private const int WrapClampToEdge = 33071;

    private static readonly string[] s_supportedTextureExtensions = [.. AssetFormats.ExtensionsOfType("texture")];

    /// <summary>Converts <paramref name="file"/> (an FBX or OBJ file) into a <c>.glb</c> buffer ready for <see cref="GltfLoader.Load(ReadOnlySpan{byte}, string, ContentOptions?, string)"/>.</summary>
    public static byte[] ToGlb(ReadOnlySpan<byte> file, string baseDirectory, string fileName, ContentOptions options)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(options);

        if (file.IsEmpty)
        {
            throw new ContentException($"'{fileName}' is empty.");
        }

        bool isObj = AssetFormats.Obj.Matches(fileName);
        if (isObj && file.Contains((byte)0))
        {
            throw new ContentException($"'{fileName}' is not a readable OBJ file.");
        }

        nuint memoryLimit = MemoryLimitFor(options.MaxVertices);
        bool canReadExternal = options.ReadFile is not null || baseDirectory.Length > 0;
        Func<string, byte[]> readFile = options.ReadFile ?? File.ReadAllBytes;

        var loadContext = new LoadContext(baseDirectory, canReadExternal, readFile);
        GCHandle contextHandle = GCHandle.Alloc(loadContext);
        Ufbx.Scene* scene = null;
        try
        {
            Ufbx.LoadOpts opts = default;
            opts.TempAllocator.MemoryLimit = memoryLimit;
            opts.ResultAllocator.MemoryLimit = memoryLimit;
            opts.TargetAxes = UfbxApi.AxesRightHandedYUp;
            opts.TargetUnitMeters = 1.0;
            opts.SpaceConversion = Ufbx.SpaceConversion.ModifyGeometry;
            opts.GeometryTransformHandling = Ufbx.GeometryTransformHandling.ModifyGeometry;
            opts.InheritModeHandling = Ufbx.InheritModeHandling.Compensate;
            opts.PivotHandling = Ufbx.PivotHandling.AdjustToPivot;
            opts.GenerateMissingNormals = true;
            opts.NormalizeNormals = true;
            opts.CleanSkinWeights = true;
            opts.UseBlenderPbrMaterial = true;
            opts.NodeDepthLimit = (uint)ModelData.MaxDepth;
            opts.LoadExternalFiles = isObj;
            opts.IgnoreMissingExternalFiles = true;
            opts.OpenFileCb.Fn = &UfbxCallbacks.OpenFile;
            opts.OpenFileCb.User = (void*)GCHandle.ToIntPtr(contextHandle);
            opts.PathSeparator = (byte)'/';
            opts.FileFormat = isObj ? Ufbx.FileFormat.Obj : Ufbx.FileFormat.Fbx;
            opts.ObjUnitMeters = 1.0;
            opts.ObjAxes = UfbxApi.AxesRightHandedYUp;

            byte[] fileNameUtf8 = Utf8.ToZeroTerminated(fileName);
            Ufbx.Error error = default;
            fixed (byte* dataPtr = file)
            fixed (byte* namePtr = fileNameUtf8)
            {
                opts.Filename.Data = namePtr;
                opts.Filename.Length = (nuint)(fileNameUtf8.Length - 1);
                scene = UfbxApi.LoadMemory(dataPtr, (nuint)file.Length, &opts, &error);
            }

            if (scene == null)
            {
                throw new ContentException($"'{fileName}' is not a readable {(isObj ? "OBJ" : "FBX")} file: {FormatError(&error)}");
            }

            WarnMissingMtls(scene, fileName, loadContext.MissingMtls);
            if (scene->Metadata.HasWarning[(int)Ufbx.WarningType.IndexClamped])
            {
                Log.Warn(LogCategory, $"'{fileName}' has faces that name vertices it does not have; they are drawn wrong. Export the model again.");
            }

            CheckSceneLimits(scene, fileName, isObj, options.MaxVertices);

            if (scene->Lights.Count > 0)
            {
                Log.Info(LogCategory, $"'{fileName}' has {scene->Lights.Count} light(s), which are not imported (light units have no fixed meaning).");
            }

            return new Converter(scene, baseDirectory, fileName, options, memoryLimit, canReadExternal, readFile).Build();
        }
        finally
        {
            if (scene != null)
            {
                UfbxApi.FreeScene(scene);
            }

            contextHandle.Free();
        }
    }

    /// <summary>
    /// Reads only the scene metadata of an FBX file (no geometry, animations or embedded data) and returns the raw texture paths it names for external files.
    /// Used by the editor's drop planner to bring along textures beside a dropped <c>.fbx</c>.
    /// </summary>
    internal static IReadOnlyList<string> ReferencedTextures(ReadOnlySpan<byte> fbxBytes, string fileName)
    {
        if (fbxBytes.IsEmpty)
        {
            return [];
        }

        Ufbx.Scene* scene = null;
        try
        {
            const nuint MetadataMemoryLimit = 64 * 1024 * 1024;
            Ufbx.LoadOpts opts = default;
            opts.TempAllocator.MemoryLimit = MetadataMemoryLimit;
            opts.ResultAllocator.MemoryLimit = MetadataMemoryLimit;
            opts.IgnoreGeometry = true;
            opts.IgnoreAnimation = true;
            opts.IgnoreEmbedded = true;
            opts.LoadExternalFiles = false;
            opts.IgnoreMissingExternalFiles = true;
            opts.OpenFileCb.Fn = &UfbxCallbacks.RefuseOpenFile;
            opts.NodeDepthLimit = (uint)ModelData.MaxDepth;
            opts.PathSeparator = (byte)'/';
            opts.FileFormat = Ufbx.FileFormat.Fbx;

            byte[] fileNameUtf8 = Utf8.ToZeroTerminated(fileName);
            Ufbx.Error error = default;
            fixed (byte* dataPtr = fbxBytes)
            fixed (byte* namePtr = fileNameUtf8)
            {
                opts.Filename.Data = namePtr;
                opts.Filename.Length = (nuint)(fileNameUtf8.Length - 1);
                scene = UfbxApi.LoadMemory(dataPtr, (nuint)fbxBytes.Length, &opts, &error);
            }

            if (scene == null)
            {
                return [];
            }

            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (nuint i = 0; i < scene->Textures.Count; i++)
            {
                Ufbx.Texture* texture = scene->Textures.Data[i];
                if (texture == null || texture->Type != Ufbx.TextureType.File || texture->Content.Size > 0)
                {
                    continue;
                }

                string raw = TextureRawPath(texture);
                if (raw.Length > 0 && seen.Add(raw))
                {
                    paths.Add(raw);
                }
            }

            return paths;
        }
        finally
        {
            if (scene != null)
            {
                UfbxApi.FreeScene(scene);
            }
        }
    }

    private static nuint MemoryLimitFor(long maxVertices)
    {
        ulong fromVertices = maxVertices > 0 && (ulong)maxVertices <= MaxMemoryLimit / 256UL
            ? (ulong)maxVertices * 256UL
            : MaxMemoryLimit;
        return (nuint)Math.Clamp(fromVertices, MinMemoryLimit, MaxMemoryLimit);
    }

    private static void WarnMissingMtls(Ufbx.Scene* scene, string fileName, List<string> missingMtls)
    {
        var warned = new HashSet<string>(StringComparer.Ordinal);
        foreach (string mtl in missingMtls)
        {
            if (warned.Add(mtl))
            {
                Log.Warn(LogCategory, $"'{fileName}': material library '{Clean(mtl)}' could not be read; continuing without it.");
            }
        }

        if (warned.Count == 0 && scene->Metadata.HasWarning[(int)Ufbx.WarningType.MissingExternalFile])
        {
            for (nuint i = 0; i < scene->Metadata.Warnings.Count; i++)
            {
                Ufbx.Warning warning = scene->Metadata.Warnings.Data[i];
                if (warning.Type == Ufbx.WarningType.MissingExternalFile)
                {
                    Log.Warn(LogCategory, $"'{fileName}': {Clean(ReadString(warning.Description))}");
                }
            }
        }
    }

    private static void CheckSceneLimits(Ufbx.Scene* scene, string fileName, bool isObj, long maxVertices)
    {
        long limit = Math.Max(0, maxVertices);
        long totalVertices = 0;
        long totalIndices = 0;
        long totalTriIndices = 0;
        long totalFaces = 0;
        long indexLimit = limit <= long.MaxValue / 6 ? limit * 6 : long.MaxValue;

        for (nuint m = 0; m < scene->Meshes.Count; m++)
        {
            Ufbx.Mesh* mesh = scene->Meshes.Data[m];
            string meshName = ReadString(mesh->Name) is { Length: > 0 } n ? n : $"mesh_{m}";
            if (mesh->NumVertices > (ulong)limit || mesh->NumIndices > (ulong)indexLimit || mesh->NumTriangles > (ulong)(indexLimit / 3))
            {
                throw new ContentException($"'{fileName}': mesh '{Clean(meshName)}' takes the model over {limit} vertices ({mesh->NumVertices} vertices, {mesh->NumTriangles * 3} indices), more than is read here.");
            }

            totalVertices += (long)mesh->NumVertices;
            totalIndices += (long)mesh->NumIndices;
            totalTriIndices += (long)(mesh->NumTriangles * 3);
            totalFaces += (long)mesh->NumFaces;
            if (totalVertices > limit || totalIndices > indexLimit || totalTriIndices > indexLimit)
            {
                throw new ContentException($"'{fileName}': the model has {totalVertices} vertices and {Math.Max(totalIndices, totalTriIndices)} indices, over the limit of {limit} vertices.");
            }
        }

        if (isObj && totalVertices == 0 && totalFaces == 0)
        {
            throw new ContentException($"'{fileName}' is not a readable OBJ file (no geometry found).");
        }
    }

    private sealed class LoadContext(string baseDirectory, bool canReadExternal, Func<string, byte[]> readFile)
    {
        public string BaseDirectory { get; } = baseDirectory;

        public bool CanReadExternal { get; } = canReadExternal;

        public Func<string, byte[]> ReadFile { get; } = readFile;

        public List<string> MissingMtls { get; } = [];
    }

    private static class UfbxCallbacks
    {
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        public static CBool RefuseOpenFile(void* user, Ufbx.Stream* stream, byte* path, nuint pathLen, Ufbx.OpenFileInfo* info) => false;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        public static CBool OpenFile(void* user, Ufbx.Stream* stream, byte* path, nuint pathLen, Ufbx.OpenFileInfo* info)
        {
            try
            {
                if (user == null || stream == null || path == null || info == null || info->Type != Ufbx.OpenFileType.ObjMtl)
                {
                    return false;
                }

                var ctx = (LoadContext?)GCHandle.FromIntPtr((nint)user).Target;
                if (ctx is null || pathLen == 0 || pathLen > 4096)
                {
                    return false;
                }

                // As for the textures: a library named by an absolute path, or one that leaves the model's folder, is looked for beside the model by its name.
                string requested = Encoding.UTF8.GetString(path, (int)pathLen);
                if (info->OriginalFilename.Data != null && info->OriginalFilename.Size is > 0 and <= 4096)
                {
                    requested = Encoding.UTF8.GetString((byte*)info->OriginalFilename.Data, (int)info->OriginalFilename.Size);
                }

                if (!TryNormalizeRelative(requested, out string? normalized)
                    && !TryNormalizeRelative(LastSegment(requested.Replace('\\', '/')), out normalized))
                {
                    return false;
                }

                if (!ctx.CanReadExternal)
                {
                    ctx.MissingMtls.Add(normalized);
                    return false;
                }

                string resolved = Resolve(ctx.BaseDirectory, normalized);
                byte[] bytes;
                try
                {
                    bytes = ctx.ReadFile(resolved);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException)
                {
                    ctx.MissingMtls.Add(normalized);
                    return false;
                }

                Ufbx.OpenMemoryOpts memOpts = default;
                byte dummy = 0;
                fixed (byte* ptr = bytes)
                {
                    void* data = bytes.Length > 0 ? ptr : &dummy;
                    return UfbxApi.OpenMemoryCtx(stream, info->Context, data, (nuint)bytes.Length, &memOpts, null);
                }
            }
#pragma warning disable CA1031 // Native callback: no managed exception may cross back into C.
            catch (Exception)
#pragma warning restore CA1031
            {
                return false;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UShort4
    {
        public ushort X;
        public ushort Y;
        public ushort Z;
        public ushort W;
    }

    private sealed class ByteBuffer
    {
        private byte[] _data = new byte[4096];

        public int Length { get; private set; }

        public ReadOnlySpan<byte> WrittenSpan => _data.AsSpan(0, Length);

        public void Align4()
        {
            int pad = (4 - (Length & 3)) & 3;
            if (pad > 0)
            {
                EnsureCapacity(pad);
                _data.AsSpan(Length, pad).Clear();
                Length += pad;
            }
        }

        public int AppendBytes(ReadOnlySpan<byte> bytes, string fileName)
        {
            Align4();
            int offset = Length;
            if (bytes.Length > 0)
            {
                CheckLimit((long)Length + bytes.Length, fileName);
                EnsureCapacity(bytes.Length);
                bytes.CopyTo(_data.AsSpan(Length));
                Length += bytes.Length;
            }

            return offset;
        }

        public int Append<T>(ReadOnlySpan<T> items, string fileName)
            where T : unmanaged => AppendBytes(MemoryMarshal.AsBytes(items), fileName);

        private void EnsureCapacity(int additional)
        {
            int needed = Length + additional;
            if (needed <= _data.Length)
            {
                return;
            }

            long next = _data.Length;
            while (next < needed)
            {
                next *= 2;
            }

            if (next > MaxGlbBytes)
            {
                next = needed;
            }

            Array.Resize(ref _data, (int)next);
        }

        private static void CheckLimit(long totalBytes, string fileName)
        {
            if (totalBytes > MaxGlbBytes)
            {
                throw new ContentException($"'{fileName}' converts to more than 2 GB, which is over the limit.");
            }
        }
    }

    private sealed class Converter(
        Ufbx.Scene* scene,
        string baseDirectory,
        string fileName,
        ContentOptions options,
        nuint memoryLimit,
        bool canReadExternal,
        Func<string, byte[]> readFile)
    {
        private readonly string _modelStem = Path.GetFileNameWithoutExtension(fileName);
        private readonly ByteBuffer _bin = new();
        private readonly List<BufferViewDef> _bufferViews = [];
        private readonly List<AccessorDef> _accessors = [];
        private readonly List<SamplerDef> _samplers = [];
        private readonly Dictionary<(int WrapS, int WrapT), int> _samplerIndex = [];
        private readonly List<ImageDef> _images = [];
        private readonly Dictionary<string, int> _imageByKey = new(StringComparer.Ordinal);
        private readonly List<TextureDef> _textures = [];
        private readonly Dictionary<(int Image, int Sampler), int> _textureIndex = [];
        private readonly List<MaterialDef> _materials = [];
        private readonly Dictionary<nint, int> _materialIndex = [];
        private readonly List<MeshDef> _meshes = [];
        private readonly Dictionary<MeshCacheKey, int> _meshCache = [];
        private readonly List<SkinDef> _skins = [];
        private readonly Dictionary<nint, SkinMapping> _skinByDeformer = [];
        private readonly List<NodeDef> _nodes = [];
        private readonly Dictionary<nint, int> _nodeIndex = [];
        private readonly List<int> _rootNodes = [];
        private readonly List<AnimationDef> _animations = [];
        private readonly HashSet<string> _extensionsUsed = new(StringComparer.Ordinal);
        private readonly List<AnimatedMorphNode> _morphNodes = [];
        private long _emittedVertices;

        private readonly record struct BufferViewDef(int ByteOffset, int ByteLength);

        private readonly record struct AccessorDef(int BufferView, int ComponentType, int Count, string Type, float[]? Min, float[]? Max);

        private readonly record struct SamplerDef(int WrapS, int WrapT);

        private readonly record struct ImageDef(string? Name, string? Uri, int? BufferView, string? MimeType);

        private readonly record struct TextureDef(int Source, int Sampler);

        private readonly record struct TextureBinding(int TextureIndex, int TexCoord, Vector2? Offset, Vector2? Scale, float Rotation);

        private sealed class MaterialDef
        {
            public required string Name { get; init; }

            public required Vector4 BaseColorFactor { get; init; }

            public TextureBinding? BaseColorTexture { get; init; }

            public float MetallicFactor { get; init; }

            public float RoughnessFactor { get; init; } = 1f;

            public TextureBinding? MetallicRoughnessTexture { get; init; }

            public TextureBinding? NormalTexture { get; init; }

            public float NormalScale { get; init; } = 1f;

            public TextureBinding? OcclusionTexture { get; init; }

            public Vector3 EmissiveFactor { get; init; }

            public float EmissiveStrength { get; init; } = 1f;

            public TextureBinding? EmissiveTexture { get; init; }

            public string? AlphaMode { get; init; }

            public bool DoubleSided { get; init; }

            public bool Unlit { get; init; }
        }

        private readonly record struct MorphTargetDef(int PositionAccessor, int? NormalAccessor);

        private sealed class PrimitiveDef
        {
            public required int PositionAccessor { get; init; }

            public int? NormalAccessor { get; init; }

            public int? TexCoord0Accessor { get; init; }

            public int? TexCoord1Accessor { get; init; }

            public int? Joints0Accessor { get; init; }

            public int? Weights0Accessor { get; init; }

            public required int IndicesAccessor { get; init; }

            public int? Material { get; init; }

            public List<MorphTargetDef>? Targets { get; init; }
        }

        private sealed class MeshDef
        {
            public required string Name { get; init; }

            public required List<PrimitiveDef> Primitives { get; init; }

            public float[]? Weights { get; init; }

            public string[]? TargetNames { get; init; }
        }

        private sealed class SkinDef
        {
            public required string Name { get; init; }

            public required List<int> Joints { get; init; }

            public required int InverseBindMatricesAccessor { get; init; }
        }

        private sealed class SkinMapping(int skinIndex, int[] clusterToJoint)
        {
            public int SkinIndex { get; } = skinIndex;

            public int[] ClusterToJoint { get; } = clusterToJoint;
        }

        private sealed class NodeDef
        {
            public string? Name { get; init; }

            public List<int> Children { get; } = [];

            public Vector3 Translation { get; init; }

            public Quaternion Rotation { get; init; } = Quaternion.Identity;

            public Vector3 Scale { get; init; } = Vector3.One;

            public int? Mesh { get; set; }

            public int? Skin { get; set; }
        }

        private readonly record struct AnimSamplerDef(int InputAccessor, int OutputAccessor);

        private readonly record struct AnimChannelDef(int SamplerIndex, int NodeIndex, string Path);

        private sealed class AnimationDef(string name)
        {
            public string Name { get; } = name;

            public List<AnimSamplerDef> Samplers { get; } = [];

            public List<AnimChannelDef> Channels { get; } = [];
        }

        private sealed class AnimatedMorphNode(int gltfNodeIndex, uint[] channelElementIds, float[] restWeights)
        {
            public int GltfNodeIndex { get; } = gltfNodeIndex;

            public uint[] ChannelElementIds { get; } = channelElementIds;

            public float[] RestWeights { get; } = restWeights;
        }

        private readonly struct MeshCacheKey(nint meshPtr, string materialsKey) : IEquatable<MeshCacheKey>
        {
            public readonly nint MeshPtr = meshPtr;
            public readonly string MaterialsKey = materialsKey;

            public bool Equals(MeshCacheKey other) => MeshPtr == other.MeshPtr && string.Equals(MaterialsKey, other.MaterialsKey, StringComparison.Ordinal);

            public override bool Equals(object? obj) => obj is MeshCacheKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(MeshPtr, StringComparer.Ordinal.GetHashCode(MaterialsKey));
        }

        public byte[] Build()
        {
            CollectNodes();
            ConvertNodeAttachments();
            ConvertAnimations();
            return AssembleGlb();
        }

        // ---- Nodes -----------------------------------------------------------------------------------------------------------------

        private void CollectNodes()
        {
            Ufbx.Node* root = scene->RootNode;
            if (root == null)
            {
                return;
            }

            if (IsIdentityTransform(root->LocalTransform) && root->Mesh == null)
            {
                for (nuint i = 0; i < root->Children.Count; i++)
                {
                    int childIndex = AddNodeRecursive(root->Children.Data[i]);
                    _rootNodes.Add(childIndex);
                }
            }
            else
            {
                _rootNodes.Add(AddNodeRecursive(root));
            }
        }

        private int AddNodeRecursive(Ufbx.Node* node)
        {
            // The node that carries the scale of a joint whose children do not take it over has no name of its own, and a clip finds what it moves by the name.
            string name = node->IsScaleHelper && node->Parent != null ? ReadString(node->Parent->Name) + "_scale" : ReadString(node->Name);
            Vector3 translation = FiniteVec3(node->LocalTransform.Translation, $"node '{Clean(name)}' translation");
            Quaternion rotation = FiniteNormalizedQuat(node->LocalTransform.Rotation, $"node '{Clean(name)}' rotation");
            Vector3 scale = FiniteVec3(node->LocalTransform.Scale, $"node '{Clean(name)}' scale");

            int index = _nodes.Count;
            var def = new NodeDef
            {
                Name = name.Length > 0 ? name : null,
                Translation = translation,
                Rotation = rotation,
                Scale = scale,
            };
            _nodes.Add(def);
            _nodeIndex[(nint)node] = index;

            for (nuint i = 0; i < node->Children.Count; i++)
            {
                int child = AddNodeRecursive(node->Children.Data[i]);
                def.Children.Add(child);
            }

            return index;
        }

        private void ConvertNodeAttachments()
        {
            for (nuint i = 0; i < scene->Nodes.Count; i++)
            {
                Ufbx.Node* node = scene->Nodes.Data[i];
                if (node == null || node->Mesh == null || !_nodeIndex.TryGetValue((nint)node, out int gltfNodeIndex))
                {
                    continue;
                }

                Ufbx.Mesh* mesh = node->Mesh;
                SkinMapping? skin = GetOrCreateSkin(mesh);
                (int? gltfMeshIndex, uint[]? morphChannelIds, float[]? morphRestWeights) = GetOrCreateMesh(node, mesh, skin);
                if (gltfMeshIndex is { } mi)
                {
                    _nodes[gltfNodeIndex].Mesh = mi;
                    if (skin is not null)
                    {
                        _nodes[gltfNodeIndex].Skin = skin.SkinIndex;
                    }

                    if (morphChannelIds is { Length: > 0 } && morphRestWeights is not null)
                    {
                        _morphNodes.Add(new AnimatedMorphNode(gltfNodeIndex, morphChannelIds, morphRestWeights));
                    }
                }
            }
        }

        // ---- Skins -----------------------------------------------------------------------------------------------------------------

        private SkinMapping? GetOrCreateSkin(Ufbx.Mesh* mesh)
        {
            if (mesh->SkinDeformers.Count == 0)
            {
                return null;
            }

            Ufbx.SkinDeformer* deformer = mesh->SkinDeformers.Data[0];
            if (_skinByDeformer.TryGetValue((nint)deformer, out SkinMapping? cached))
            {
                return cached;
            }

            if (mesh->SkinDeformers.Count > 1)
            {
                Log.Warn(LogCategory, $"'{fileName}': mesh '{Clean(ReadString(mesh->Name))}' has {mesh->SkinDeformers.Count} skin deformers; only the first is used.");
            }

            int clusterCount = checked((int)deformer->Clusters.Count);
            int[] clusterToJoint = new int[clusterCount];
            Array.Fill(clusterToJoint, -1);

            var joints = new List<int>(clusterCount);
            var ibmFloats = new List<float>(clusterCount * 16);
            for (int c = 0; c < clusterCount; c++)
            {
                Ufbx.SkinCluster* cluster = deformer->Clusters.Data[c];
                if (cluster == null || cluster->BoneNode == null)
                {
                    continue;
                }

                if (!_nodeIndex.TryGetValue((nint)cluster->BoneNode, out int jointNode))
                {
                    continue;
                }

                clusterToJoint[c] = joints.Count;
                joints.Add(jointNode);
                AppendMatrix4x4(ibmFloats, cluster->GeometryToBone, $"skin cluster '{Clean(ReadString(cluster->Name))}' inverse bind matrix");
            }

            if (joints.Count == 0)
            {
                return null;
            }

            int ibmAccessor = AddAccessor(CollectionsMarshal.AsSpan(ibmFloats), ComponentFloat, joints.Count, "MAT4");
            string skinName = ReadString(deformer->Name) is { Length: > 0 } sn ? sn : $"skin_{_skins.Count}";
            int skinIndex = _skins.Count;
            _skins.Add(new SkinDef { Name = skinName, Joints = joints, InverseBindMatricesAccessor = ibmAccessor });

            var mapping = new SkinMapping(skinIndex, clusterToJoint);
            _skinByDeformer[(nint)deformer] = mapping;
            return mapping;
        }

        // ---- Meshes & Blend Shapes -------------------------------------------------------------------------------------------------

        private sealed class MorphChannelInfo(string name, uint elementId, float defaultWeight, Dictionary<uint, Vector3> posOffsets, Dictionary<uint, Vector3>? nrmOffsets)
        {
            public string Name { get; } = name;

            public uint ElementId { get; } = elementId;

            public float DefaultWeight { get; } = defaultWeight;

            public Dictionary<uint, Vector3> PosOffsets { get; } = posOffsets;

            public Dictionary<uint, Vector3>? NrmOffsets { get; } = nrmOffsets;
        }

        private readonly Dictionary<nint, List<MorphChannelInfo>> _morphsByMesh = [];

        private List<MorphChannelInfo> ExtractMorphChannels(Ufbx.Mesh* mesh)
        {
            if (_morphsByMesh.TryGetValue((nint)mesh, out List<MorphChannelInfo>? cached))
            {
                return cached;
            }

            var list = new List<MorphChannelInfo>();
            if (mesh->BlendDeformers.Count > 1)
            {
                Log.Warn(LogCategory, $"'{fileName}': mesh '{Clean(ReadString(mesh->Name))}' has {mesh->BlendDeformers.Count} blend deformers; only the first is used.");
            }

            if (mesh->BlendDeformers.Count > 0)
            {
                Ufbx.BlendDeformer* deformer = mesh->BlendDeformers.Data[0];
                for (nuint c = 0; c < deformer->Channels.Count; c++)
                {
                    Ufbx.BlendChannel* channel = deformer->Channels.Data[c];
                    if (channel == null)
                    {
                        continue;
                    }

                    string channelName = ReadString(channel->Name);
                    if (channel->Keyframes.Count > 1)
                    {
                        Log.Warn(LogCategory, $"'{fileName}': blend channel '{Clean(channelName)}' has {channel->Keyframes.Count} in-between shapes; only the last one is used.");
                    }

                    Ufbx.BlendShape* shape = channel->TargetShape;
                    if (shape == null && channel->Keyframes.Count > 0)
                    {
                        shape = channel->Keyframes.Data[channel->Keyframes.Count - 1].Shape;
                    }

                    if (shape == null)
                    {
                        continue;
                    }

                    string name = channelName.Length > 0 ? channelName : ReadString(shape->Name) is { Length: > 0 } sn ? sn : $"target_{list.Count}";
                    float weight = Finite(channel->Weight, $"blend channel '{Clean(name)}' weight");

                    var posOffsets = new Dictionary<uint, Vector3>((int)Math.Min(shape->NumOffsets, int.MaxValue));
                    bool hasNormals = shape->NormalOffsets.Count > 0;
                    Dictionary<uint, Vector3>? nrmOffsets = hasNormals ? new Dictionary<uint, Vector3>((int)Math.Min(shape->NumOffsets, int.MaxValue)) : null;

                    for (nuint k = 0; k < shape->NumOffsets; k++)
                    {
                        uint vIdx = shape->OffsetVertices.Data[k];
                        if (vIdx >= mesh->NumVertices)
                        {
                            continue;
                        }

                        double offsetWeight = k < shape->OffsetWeights.Count ? shape->OffsetWeights.Data[k] : 1.0;
                        Ufbx.Vec3 p = shape->PositionOffsets.Data[k];
                        posOffsets[vIdx] = new Vector3(
                            Finite(p.X * offsetWeight, $"blend shape '{Clean(name)}' position"),
                            Finite(p.Y * offsetWeight, $"blend shape '{Clean(name)}' position"),
                            Finite(p.Z * offsetWeight, $"blend shape '{Clean(name)}' position"));

                        if (nrmOffsets is not null && k < shape->NormalOffsets.Count)
                        {
                            Ufbx.Vec3 n = shape->NormalOffsets.Data[k];
                            nrmOffsets[vIdx] = new Vector3(
                                Finite(n.X * offsetWeight, $"blend shape '{Clean(name)}' normal"),
                                Finite(n.Y * offsetWeight, $"blend shape '{Clean(name)}' normal"),
                                Finite(n.Z * offsetWeight, $"blend shape '{Clean(name)}' normal"));
                        }
                    }

                    list.Add(new MorphChannelInfo(name, channel->ElementId, weight, posOffsets, nrmOffsets));
                }
            }

            _morphsByMesh[(nint)mesh] = list;
            return list;
        }

        private (int? MeshIndex, uint[]? MorphChannelIds, float[]? MorphRestWeights) GetOrCreateMesh(Ufbx.Node* node, Ufbx.Mesh* mesh, SkinMapping? skin)
        {
            if (mesh->NumFaces == 0 || !mesh->VertexPosition.Exists)
            {
                return (null, null, null);
            }

            List<MorphChannelInfo> morphs = ExtractMorphChannels(mesh);
            uint[]? morphIds = morphs.Count > 0 ? morphs.Select(static m => m.ElementId).ToArray() : null;
            float[]? morphWeights = morphs.Count > 0 ? morphs.Select(static m => m.DefaultWeight).ToArray() : null;

            // Resolve glTF material index for each material part so nodes sharing the same mesh and materials share one glTF mesh.
            int partCount = (int)mesh->MaterialParts.Count;
            bool fallbackSinglePart = partCount == 0;
            int resolvedCount = fallbackSinglePart ? 1 : partCount;
            int[] partMaterials = new int[resolvedCount];
            var keyBuilder = new StringBuilder();
            for (int p = 0; p < resolvedCount; p++)
            {
                Ufbx.Material* mat = null;
                if (!fallbackSinglePart)
                {
                    uint matIdx = mesh->MaterialParts.Data[p].Index;
                    if (matIdx < node->Materials.Count)
                    {
                        mat = node->Materials.Data[matIdx];
                    }
                    else if (matIdx < mesh->Materials.Count)
                    {
                        mat = mesh->Materials.Data[matIdx];
                    }
                }

                int gltfMat = mat != null ? GetOrCreateMaterial(mat) : -1;
                partMaterials[p] = gltfMat;
                if (p > 0)
                {
                    keyBuilder.Append(',');
                }

                keyBuilder.Append(gltfMat.ToString(CultureInfo.InvariantCulture));
            }

            var cacheKey = new MeshCacheKey((nint)mesh, keyBuilder.ToString());
            if (_meshCache.TryGetValue(cacheKey, out int cached))
            {
                return (cached, morphIds, morphWeights);
            }

            string meshName = ReadString(mesh->Name) is { Length: > 0 } mn ? mn : ReadString(node->Name) is { Length: > 0 } nn ? nn : $"mesh_{_meshes.Count}";
            Ufbx.SkinDeformer* skinDeformer = skin is not null && mesh->SkinDeformers.Count > 0 ? mesh->SkinDeformers.Data[0] : null;
            var primitives = new List<PrimitiveDef>(resolvedCount);
            int scratchSize = Math.Max(checked((int)mesh->MaxFaceTriangles) * 3, 3);
            uint[] triScratch = new uint[scratchSize];

            if (fallbackSinglePart)
            {
                if (BuildPrimitive(mesh, meshName, null, partMaterials[0], skinDeformer, skin, morphs, triScratch) is { } prim)
                {
                    primitives.Add(prim);
                }
            }
            else
            {
                for (int p = 0; p < partCount; p++)
                {
                    Ufbx.MeshPart part = mesh->MaterialParts.Data[p];
                    if (part.NumFaces == 0 || part.NumTriangles == 0)
                    {
                        continue;
                    }

                    if (BuildPrimitive(mesh, meshName, &part, partMaterials[p], skinDeformer, skin, morphs, triScratch) is { } prim)
                    {
                        primitives.Add(prim);
                    }
                }
            }

            if (primitives.Count == 0)
            {
                return (null, null, null);
            }

            int meshIndex = _meshes.Count;
            _meshes.Add(new MeshDef
            {
                Name = meshName,
                Primitives = primitives,
                Weights = morphWeights,
                TargetNames = morphs.Count > 0 ? morphs.Select(static m => m.Name).ToArray() : null,
            });
            _meshCache[cacheKey] = meshIndex;
            return (meshIndex, morphIds, morphWeights);
        }

        private PrimitiveDef? BuildPrimitive(
            Ufbx.Mesh* mesh,
            string meshName,
            Ufbx.MeshPart* part,
            int materialIndex,
            Ufbx.SkinDeformer* skinDeformer,
            SkinMapping? skinMapping,
            List<MorphChannelInfo> morphs,
            uint[] triScratch)
        {
            nuint faceCount = part != null ? part->NumFaces : mesh->NumFaces;
            nuint expectedTriangles = part != null ? part->NumTriangles : mesh->NumTriangles;
            if (faceCount == 0 || expectedTriangles == 0)
            {
                return null;
            }

            int maxCorners = checked((int)(expectedTriangles * 3));
            uint[] cornerIndices = new uint[maxCorners];
            int cornerCount = 0;
            fixed (uint* triPtr = triScratch)
            {
                for (nuint fi = 0; fi < faceCount; fi++)
                {
                    uint faceIdx = part != null ? part->FaceIndices.Data[fi] : (uint)fi;
                    Ufbx.Face face = mesh->Faces.Data[faceIdx];
                    if (face.NumIndices < 3)
                    {
                        continue;
                    }

                    uint numTris = UfbxApi.TriangulateFace(triPtr, (nuint)triScratch.Length, mesh, face);
                    int count = checked((int)(numTris * 3));
                    if (cornerCount + count > cornerIndices.Length)
                    {
                        Array.Resize(ref cornerIndices, Math.Max(cornerIndices.Length * 2, cornerCount + count));
                    }

                    for (int t = 0; t < count; t++)
                    {
                        cornerIndices[cornerCount++] = triPtr[t];
                    }
                }
            }

            if (cornerCount == 0)
            {
                return null;
            }

            bool hasNormals = mesh->VertexNormal.Exists;
            bool hasUv0 = mesh->UvSets.Count > 0 ? mesh->UvSets.Data[0].VertexUv.Exists : mesh->VertexUv.Exists;
            bool hasUv1 = mesh->UvSets.Count > 1 && mesh->UvSets.Data[1].VertexUv.Exists;
            bool hasSkin = skinDeformer != null && skinMapping is not null;
            bool hasMorphs = morphs.Count > 0;

            Ufbx.VertexVec2 uv0Attr = mesh->UvSets.Count > 0 ? mesh->UvSets.Data[0].VertexUv : mesh->VertexUv;
            Ufbx.VertexVec2 uv1Attr = hasUv1 ? mesh->UvSets.Data[1].VertexUv : default;

            var positions = new Vector3[cornerCount];
            Vector3[]? normals = hasNormals ? new Vector3[cornerCount] : null;
            Vector2[]? uv0 = hasUv0 ? new Vector2[cornerCount] : null;
            Vector2[]? uv1 = hasUv1 ? new Vector2[cornerCount] : null;
            UShort4[]? joints = hasSkin ? new UShort4[cornerCount] : null;
            Vector4[]? weights = hasSkin ? new Vector4[cornerCount] : null;
            uint[]? logicalVertices = hasMorphs ? new uint[cornerCount] : null;

            string where = $"mesh '{Clean(meshName)}'";
            for (int i = 0; i < cornerCount; i++)
            {
                uint c = cornerIndices[i];
                positions[i] = FiniteVec3(GetVec3(mesh->VertexPosition, c), where + " position");

                if (normals is not null)
                {
                    Vector3 n = FiniteVec3(GetVec3(mesh->VertexNormal, c), where + " normal");
                    float lenSq = n.LengthSquared();
                    normals[i] = lenSq > 1e-12f ? CleanZero(n / MathF.Sqrt(lenSq)) : Vector3.UnitY;
                }

                if (uv0 is not null)
                {
                    Ufbx.Vec2 t = GetVec2(uv0Attr, c);
                    uv0[i] = new Vector2(Finite(t.X, where + " UV0"), Finite(1.0 - t.Y, where + " UV0"));
                }

                if (uv1 is not null)
                {
                    Ufbx.Vec2 t = GetVec2(uv1Attr, c);
                    uv1[i] = new Vector2(Finite(t.X, where + " UV1"), Finite(1.0 - t.Y, where + " UV1"));
                }

                if (hasSkin || hasMorphs)
                {
                    uint logical = c < mesh->VertexIndices.Count ? mesh->VertexIndices.Data[c] : 0;
                    if (logicalVertices is not null)
                    {
                        logicalVertices[i] = logical;
                    }

                    if (joints is not null && weights is not null)
                    {
                        ReadTop4SkinWeights(skinDeformer!, skinMapping!, logical, where, out joints[i], out weights[i]);
                    }
                }
            }

            uint[] outIndices = new uint[cornerCount];
            int uniqueCount;
            fixed (Vector3* pPos = positions)
            fixed (Vector3* pNrm = normals)
            fixed (Vector2* pUv0 = uv0)
            fixed (Vector2* pUv1 = uv1)
            fixed (UShort4* pJnt = joints)
            fixed (Vector4* pWgt = weights)
            fixed (uint* pLog = logicalVertices)
            fixed (uint* pOut = outIndices)
            {
                Ufbx.VertexStream* streams = stackalloc Ufbx.VertexStream[7];
                int streamCount = 0;
                streams[streamCount++] = new Ufbx.VertexStream { Data = pPos, VertexCount = (nuint)cornerCount, VertexSize = (nuint)sizeof(Vector3) };
                if (pNrm != null)
                {
                    streams[streamCount++] = new Ufbx.VertexStream { Data = pNrm, VertexCount = (nuint)cornerCount, VertexSize = (nuint)sizeof(Vector3) };
                }

                if (pUv0 != null)
                {
                    streams[streamCount++] = new Ufbx.VertexStream { Data = pUv0, VertexCount = (nuint)cornerCount, VertexSize = (nuint)sizeof(Vector2) };
                }

                if (pUv1 != null)
                {
                    streams[streamCount++] = new Ufbx.VertexStream { Data = pUv1, VertexCount = (nuint)cornerCount, VertexSize = (nuint)sizeof(Vector2) };
                }

                if (pJnt != null)
                {
                    streams[streamCount++] = new Ufbx.VertexStream { Data = pJnt, VertexCount = (nuint)cornerCount, VertexSize = (nuint)sizeof(UShort4) };
                }

                if (pWgt != null)
                {
                    streams[streamCount++] = new Ufbx.VertexStream { Data = pWgt, VertexCount = (nuint)cornerCount, VertexSize = (nuint)sizeof(Vector4) };
                }

                if (pLog != null)
                {
                    streams[streamCount++] = new Ufbx.VertexStream { Data = pLog, VertexCount = (nuint)cornerCount, VertexSize = sizeof(uint) };
                }

                Ufbx.AllocatorOpts allocOpts = default;
                allocOpts.MemoryLimit = memoryLimit;
                Ufbx.Error error = default;
                nuint count = UfbxApi.GenerateIndices(streams, (nuint)streamCount, pOut, (nuint)cornerCount, &allocOpts, &error);
                if (count == 0)
                {
                    throw new ContentException($"'{fileName}': could not index mesh '{Clean(meshName)}': {FormatError(&error)}");
                }

                uniqueCount = checked((int)count);
            }

            _emittedVertices += uniqueCount;
            if (_emittedVertices > options.MaxVertices)
            {
                throw new ContentException($"'{fileName}': mesh '{Clean(meshName)}' takes the model over {options.MaxVertices} vertices ({_emittedVertices} so far), more than is read here.");
            }

            int posAcc = AddVec3Accessor(positions.AsSpan(0, uniqueCount), withBounds: true);
            int? nrmAcc = normals is not null ? AddVec3Accessor(normals.AsSpan(0, uniqueCount), withBounds: false) : null;
            int? uv0Acc = uv0 is not null ? AddAccessor(uv0.AsSpan(0, uniqueCount), ComponentFloat, uniqueCount, "VEC2") : null;
            int? uv1Acc = uv1 is not null ? AddAccessor(uv1.AsSpan(0, uniqueCount), ComponentFloat, uniqueCount, "VEC2") : null;
            int? jntAcc = joints is not null ? AddAccessor(joints.AsSpan(0, uniqueCount), ComponentUnsignedShort, uniqueCount, "VEC4") : null;
            int? wgtAcc = weights is not null ? AddAccessor(weights.AsSpan(0, uniqueCount), ComponentFloat, uniqueCount, "VEC4") : null;
            int idxAcc = AddAccessor(outIndices.AsSpan(), ComponentUnsignedInt, cornerCount, "SCALAR");

            List<MorphTargetDef>? targets = null;
            if (hasMorphs && logicalVertices is not null)
            {
                targets = new List<MorphTargetDef>(morphs.Count);
                var posDeltas = new Vector3[uniqueCount];
                Vector3[]? nrmDeltas = null;
                foreach (MorphChannelInfo channel in morphs)
                {
                    for (int v = 0; v < uniqueCount; v++)
                    {
                        posDeltas[v] = channel.PosOffsets.TryGetValue(logicalVertices[v], out Vector3 d) ? d : Vector3.Zero;
                    }

                    int morphPosAcc = AddVec3Accessor(posDeltas, withBounds: true);
                    int? morphNrmAcc = null;
                    if (hasNormals && channel.NrmOffsets is { Count: > 0 } nMap)
                    {
                        nrmDeltas ??= new Vector3[uniqueCount];
                        for (int v = 0; v < uniqueCount; v++)
                        {
                            nrmDeltas[v] = nMap.TryGetValue(logicalVertices[v], out Vector3 d) ? d : Vector3.Zero;
                        }

                        morphNrmAcc = AddVec3Accessor(nrmDeltas, withBounds: false);
                    }

                    targets.Add(new MorphTargetDef(morphPosAcc, morphNrmAcc));
                }
            }

            return new PrimitiveDef
            {
                PositionAccessor = posAcc,
                NormalAccessor = nrmAcc,
                TexCoord0Accessor = uv0Acc,
                TexCoord1Accessor = uv1Acc,
                Joints0Accessor = jntAcc,
                Weights0Accessor = wgtAcc,
                IndicesAccessor = idxAcc,
                Material = materialIndex >= 0 ? materialIndex : null,
                Targets = targets,
            };
        }

        private void ReadTop4SkinWeights(Ufbx.SkinDeformer* deformer, SkinMapping mapping, uint logicalVertex, string where, out UShort4 outJoints, out Vector4 outWeights)
        {
            outJoints = default;
            outWeights = new Vector4(1f, 0f, 0f, 0f);
            if (logicalVertex >= deformer->Vertices.Count)
            {
                return;
            }

            Ufbx.SkinVertex sv = deformer->Vertices.Data[logicalVertex];
            Span<ushort> j = stackalloc ushort[4];
            Span<float> w = stackalloc float[4];
            int count = 0;

            for (uint k = 0; k < sv.NumWeights; k++)
            {
                uint wi = sv.WeightBegin + k;
                if (wi >= deformer->Weights.Count)
                {
                    break;
                }

                Ufbx.SkinWeight sw = deformer->Weights.Data[wi];
                float weight = Finite(sw.Weight, where + " skin weight");
                if (weight <= 0f || sw.ClusterIndex >= (uint)mapping.ClusterToJoint.Length)
                {
                    continue;
                }

                int joint = mapping.ClusterToJoint[sw.ClusterIndex];
                if (joint < 0 || joint > ushort.MaxValue)
                {
                    continue;
                }

                if (count < 4)
                {
                    j[count] = (ushort)joint;
                    w[count] = weight;
                    count++;
                }
                else
                {
                    // Find the smallest of the 4 kept weights and replace if this weight is stronger.
                    int smallest = 0;
                    for (int s = 1; s < 4; s++)
                    {
                        if (w[s] < w[smallest])
                        {
                            smallest = s;
                        }
                    }

                    if (weight > w[smallest])
                    {
                        j[smallest] = (ushort)joint;
                        w[smallest] = weight;
                    }
                }
            }

            float sum = w[0] + w[1] + w[2] + w[3];
            if (sum <= 1e-6f)
            {
                return;
            }

            float inv = 1f / sum;
            outJoints = new UShort4 { X = j[0], Y = j[1], Z = j[2], W = j[3] };
            outWeights = CleanZero(new Vector4(w[0] * inv, w[1] * inv, w[2] * inv, w[3] * inv));
        }

        // ---- Materials & Textures --------------------------------------------------------------------------------------------------

        private int GetOrCreateMaterial(Ufbx.Material* material)
        {
            if (_materialIndex.TryGetValue((nint)material, out int cached))
            {
                return cached;
            }

            string matName = ReadString(material->Name) is { Length: > 0 } mn ? mn : $"material_{_materials.Count}";
            string where = $"material '{Clean(matName)}'";
            bool usePbr = material->Features.Pbr.Enabled;

            // Base color
            Ufbx.MaterialMap colorMap = usePbr ? material->Pbr.BaseColor : material->Fbx.DiffuseColor;
            Ufbx.MaterialMap factorMap = usePbr ? material->Pbr.BaseFactor : material->Fbx.DiffuseFactor;
            TextureBinding? baseColorTex = ResolveTexture(EnabledTexture(colorMap), matName);
            Vector3 colorRgb = colorMap.HasValue ? FiniteVec3(colorMap.ValueVec3, where + " base color") : Vector3.One;
            float colorFactor = factorMap.HasValue ? Finite(factorMap.ValueReal, where + " base factor") : 1f;
            Vector3 baseRgb = Vector3.Clamp(colorRgb * colorFactor, Vector3.Zero, Vector3.One);

            // Opacity / alpha
            float alpha = 1f;
            if (material->Pbr.Opacity.HasValue)
            {
                alpha = Math.Clamp(Finite(material->Pbr.Opacity.ValueReal, where + " opacity"), 0f, 1f);
            }
            else if (material->Fbx.TransparencyFactor.HasValue)
            {
                float tf = Finite(material->Fbx.TransparencyFactor.ValueReal, where + " transparency factor");
                if (material->Fbx.TransparencyColor.HasValue)
                {
                    Vector3 tc = FiniteVec3(material->Fbx.TransparencyColor.ValueVec3, where + " transparency color");
                    tf *= MathF.Max(tc.X, MathF.Max(tc.Y, tc.Z));
                }

                alpha = Math.Clamp(1f - tf, 0f, 1f);
            }

            // The renderer reads opacity from the alpha of the base colour's picture: one of its own cannot be used, and without it the surface is drawn whole.
            Ufbx.Texture* opacityTex = EnabledTexture(material->Pbr.Opacity);
            if (opacityTex == null)
            {
                opacityTex = EnabledTexture(material->Fbx.TransparencyFactor);
            }

            if (opacityTex == null)
            {
                opacityTex = EnabledTexture(material->Fbx.TransparencyColor);
            }

            Ufbx.Texture* colorTex = EnabledTexture(colorMap);
            bool alphaInColor = opacityTex != null && colorTex != null && SameTextureSource(opacityTex, colorTex);
            if (opacityTex != null && !alphaInColor)
            {
                Log.Warn(LogCategory, $"'{fileName}': material '{Clean(matName)}' has a picture of its own for its opacity ('{Clean(TextureLabel(opacityTex))}'), which is not used: put it in the alpha of the base colour's picture.");
            }

            string? alphaMode = alpha < 0.9999f || alphaInColor ? "BLEND" : null;

            // Metallic & roughness
            float metallic = 0f;
            float roughness = 1f;
            TextureBinding? metallicRoughnessTex = null;
            if (usePbr)
            {
                if (material->Features.Metalness.Enabled && material->Pbr.Metalness.HasValue)
                {
                    metallic = Math.Clamp(Finite(material->Pbr.Metalness.ValueReal, where + " metallic"), 0f, 1f);
                }

                if (material->Features.RoughnessAsGlossiness.Enabled && material->Pbr.Glossiness.HasValue)
                {
                    roughness = Math.Clamp(1f - Finite(material->Pbr.Glossiness.ValueReal, where + " glossiness"), 0.05f, 1f);
                }
                else if (material->Pbr.Roughness.HasValue)
                {
                    roughness = Math.Clamp(Finite(material->Pbr.Roughness.ValueReal, where + " roughness"), 0.05f, 1f);
                }

                Ufbx.Texture* metTex = EnabledTexture(material->Pbr.Metalness);
                Ufbx.Texture* roughTex = EnabledTexture(material->Pbr.Roughness);
                Ufbx.Texture* glossTex = EnabledTexture(material->Pbr.Glossiness);
                if (metTex != null && roughTex != null && SameTextureSource(metTex, roughTex))
                {
                    metallicRoughnessTex = ResolveTexture(metTex, matName);
                }
                else if (metTex != null || roughTex != null || glossTex != null)
                {
                    var separate = new List<string>();
                    if (metTex != null)
                    {
                        separate.Add($"metallic '{Clean(TextureLabel(metTex))}'");
                    }

                    if (roughTex != null)
                    {
                        separate.Add($"roughness '{Clean(TextureLabel(roughTex))}'");
                    }

                    if (glossTex != null)
                    {
                        separate.Add($"glossiness '{Clean(TextureLabel(glossTex))}'");
                    }

                    Log.Warn(LogCategory, $"'{fileName}': material '{Clean(matName)}' has separate metallic/roughness texture(s) ({string.Join(", ", separate)}), which are not used: combine roughness in green and metallic in blue into one picture (or export glTF).");
                }
            }
            else
            {
                metallic = 0f;
                bool hasSpecular = material->ShaderType != Ufbx.ShaderType.FbxLambert
                    && material->Features.Specular.Enabled
                    && material->Fbx.SpecularExponent.HasValue
                    && (!material->Fbx.SpecularFactor.HasValue || material->Fbx.SpecularFactor.ValueReal > 0.0);
                if (hasSpecular)
                {
                    double n = Math.Max(0.0, Finite(material->Fbx.SpecularExponent.ValueReal, where + " specular exponent"));
                    roughness = Math.Clamp((float)Math.Sqrt(2.0 / (n + 2.0)), 0.05f, 1f);
                }
                else
                {
                    roughness = 1f;
                }
            }

            // Emission
            Ufbx.MaterialMap emColorMap = usePbr ? material->Pbr.EmissionColor : material->Fbx.EmissionColor;
            Ufbx.MaterialMap emFactorMap = usePbr ? material->Pbr.EmissionFactor : material->Fbx.EmissionFactor;
            TextureBinding? emissiveTex = ResolveTexture(EnabledTexture(emColorMap), matName);
            Vector3 emissive = Vector3.Zero;
            float emissiveStrength = 1f;
            if (emColorMap.HasValue || emissiveTex is not null)
            {
                Vector3 emRgb = emColorMap.HasValue ? Vector3.Max(FiniteVec3(emColorMap.ValueVec3, where + " emission color"), Vector3.Zero) : Vector3.One;
                float emFactor = emFactorMap.HasValue ? MathF.Max(0f, Finite(emFactorMap.ValueReal, where + " emission factor")) : 1f;
                emissive = emRgb * emFactor;
                if (emissiveTex is not null && emissive == Vector3.Zero)
                {
                    emissive = Vector3.One;
                }

                float peak = MathF.Max(emissive.X, MathF.Max(emissive.Y, emissive.Z));
                if (peak > 1f)
                {
                    emissive /= peak;
                    emissiveStrength = peak;
                    _extensionsUsed.Add("KHR_materials_emissive_strength");
                }
            }

            // Normal / bump map
            TextureBinding? normalTex = null;
            float normalScale = 1f;
            Ufbx.Texture* directNormal = usePbr ? EnabledTexture(material->Pbr.NormalMap) : null;
            if (directNormal == null)
            {
                directNormal = EnabledTexture(material->Fbx.NormalMap);
            }

            if (directNormal != null)
            {
                normalTex = ResolveTexture(directNormal, matName);
                if (material->Pbr.NormalMap.HasValue && material->Pbr.NormalMap.ValueReal > 0.0)
                {
                    normalScale = Finite(material->Pbr.NormalMap.ValueReal, where + " normal scale");
                }
            }
            else if (EnabledTexture(material->Fbx.Bump) is var bumpTex && bumpTex != null)
            {
                if (LooksLikeNormalMap(bumpTex))
                {
                    normalTex = ResolveTexture(bumpTex, matName);
                    if (material->Fbx.BumpFactor.HasValue && material->Fbx.BumpFactor.ValueReal > 0.0)
                    {
                        normalScale = Finite(material->Fbx.BumpFactor.ValueReal, where + " bump factor");
                    }
                }
                else
                {
                    Log.Warn(LogCategory, $"'{fileName}': material '{Clean(matName)}' has a bump map '{Clean(TextureLabel(bumpTex))}' that is not a normal map; ignored.");
                }
            }

            // Occlusion
            TextureBinding? occlusionTex = usePbr ? ResolveTexture(EnabledTexture(material->Pbr.AmbientOcclusion), matName) : null;

            bool unlit = material->Features.Unlit.Enabled;
            if (unlit)
            {
                _extensionsUsed.Add("KHR_materials_unlit");
            }

            int index = _materials.Count;
            _materials.Add(new MaterialDef
            {
                Name = matName,
                BaseColorFactor = new Vector4(baseRgb, alpha),
                BaseColorTexture = baseColorTex,
                MetallicFactor = metallic,
                RoughnessFactor = roughness,
                MetallicRoughnessTexture = metallicRoughnessTex,
                NormalTexture = normalTex,
                NormalScale = normalScale,
                OcclusionTexture = occlusionTex,
                EmissiveFactor = emissive,
                EmissiveStrength = emissiveStrength,
                EmissiveTexture = emissiveTex,
                AlphaMode = alphaMode,
                DoubleSided = material->Features.DoubleSided.Enabled,
                Unlit = unlit,
            });
            _materialIndex[(nint)material] = index;
            return index;
        }

        private static Ufbx.Texture* EnabledTexture(in Ufbx.MaterialMap map)
        {
            if (map.Texture == null || !map.TextureEnabled)
            {
                return null;
            }

            Ufbx.Texture* texture = map.Texture;
            if (texture->Type != Ufbx.TextureType.File && texture->FileTextures.Count > 0)
            {
                texture = texture->FileTextures.Data[0];
            }

            return texture;
        }

        private static bool SameTextureSource(Ufbx.Texture* a, Ufbx.Texture* b)
        {
            if (a == b)
            {
                return true;
            }

            if (a->HasFile && b->HasFile && a->FileIndex == b->FileIndex)
            {
                return true;
            }

            string pa = TextureRawPath(a);
            string pb = TextureRawPath(b);
            return pa.Length > 0 && string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeNormalMap(Ufbx.Texture* texture)
        {
            if (texture->Shader != null)
            {
                string shaderName = ReadString(texture->Shader->ShaderName);
                if (shaderName.Contains("normal", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string label = TextureLabel(texture);
            string stem = Path.GetFileNameWithoutExtension(label.Replace('\\', '/'));
            return stem.Contains("normal", StringComparison.OrdinalIgnoreCase)
                || stem.Contains("nrm", StringComparison.OrdinalIgnoreCase)
                || stem.Contains("norm", StringComparison.OrdinalIgnoreCase)
                || stem.EndsWith("_n", StringComparison.OrdinalIgnoreCase)
                || stem.EndsWith("-n", StringComparison.OrdinalIgnoreCase)
                || stem.EndsWith("_nm", StringComparison.OrdinalIgnoreCase)
                || stem.EndsWith("-nm", StringComparison.OrdinalIgnoreCase);
        }

        private TextureBinding? ResolveTexture(Ufbx.Texture* texture, string matName)
        {
            if (texture == null)
            {
                return null;
            }

            int imageIndex;
            if (texture->Content.Size > 0 && texture->Content.Data != null)
            {
                ReadOnlySpan<byte> content = new(texture->Content.Data, checked((int)texture->Content.Size));
                string? mime = EmbeddedImageMimeType(content);
                if (mime is null)
                {
                    Log.Warn(LogCategory, $"'{fileName}': material '{Clean(matName)}' has an embedded texture '{Clean(TextureLabel(texture))}' that is not PNG or JPEG; ignored.");
                    return null;
                }

                string key = "embedded:" + (texture->HasFile ? texture->FileIndex.ToString(CultureInfo.InvariantCulture) : ((nint)texture).ToString(CultureInfo.InvariantCulture));
                if (!_imageByKey.TryGetValue(key, out imageIndex))
                {
                    int bv = AddBufferViewBytes(content);
                    string imgName = TextureImageName(texture);
                    imageIndex = _images.Count;
                    _images.Add(new ImageDef(imgName, null, bv, mime));
                    _imageByKey[key] = imageIndex;
                }
            }
            else
            {
                string raw = TextureRawPath(texture);
                if (raw.Length == 0)
                {
                    return null;
                }

                string? resolvedRelative = ResolveExternalTexturePath(raw, matName);
                if (resolvedRelative is null)
                {
                    return null;
                }

                string uri = EscapeRelativeUri(resolvedRelative);
                string key = "uri:" + uri;
                if (!_imageByKey.TryGetValue(key, out imageIndex))
                {
                    imageIndex = _images.Count;
                    _images.Add(new ImageDef(null, uri, null, null));
                    _imageByKey[key] = imageIndex;
                }
            }

            int wrapS = texture->WrapU == Ufbx.WrapMode.Clamp ? WrapClampToEdge : WrapRepeat;
            int wrapT = texture->WrapV == Ufbx.WrapMode.Clamp ? WrapClampToEdge : WrapRepeat;
            if (!_samplerIndex.TryGetValue((wrapS, wrapT), out int samplerIndex))
            {
                samplerIndex = _samplers.Count;
                _samplers.Add(new SamplerDef(wrapS, wrapT));
                _samplerIndex[(wrapS, wrapT)] = samplerIndex;
            }

            if (!_textureIndex.TryGetValue((imageIndex, samplerIndex), out int textureIndex))
            {
                textureIndex = _textures.Count;
                _textures.Add(new TextureDef(imageIndex, samplerIndex));
                _textureIndex[(imageIndex, samplerIndex)] = textureIndex;
            }

            int texCoord = ResolveTexCoord(texture);
            Vector2? uvOffset = null;
            Vector2? uvScale = null;
            float uvRotation = 0f;
            if (texture->HasUvTransform)
            {
                // The matrix takes a UV to the place in the picture that is read there: u' = a u + b v + c, v' = d u + e v + f, with v up. glTF's v goes down on both sides, and KHR_texture_transform is an offset, a rotation
                // and a scale (a shear, which few tools write, is lost).
                string what = $"texture '{Clean(TextureLabel(texture))}' UV transform";
                Ufbx.Matrix m = texture->UvToTexture;
                float a = Finite(m.M00, what);
                float b = Finite(m.M01, what);
                float d = Finite(m.M10, what);
                float e = Finite(m.M11, what);
                uvRotation = MathF.Atan2(d, a);
                (float sin, float cos) = MathF.SinCos(uvRotation);
                uvOffset = new Vector2(Finite(m.M01 + m.M03, what), Finite(1.0 - m.M11 - m.M13, what));
                uvScale = new Vector2(MathF.Sqrt((a * a) + (d * d)), (e * cos) - (b * sin));
                _extensionsUsed.Add("KHR_texture_transform");
            }

            return new TextureBinding(textureIndex, texCoord, uvOffset, uvScale, uvRotation);
        }

        private string? ResolveExternalTexturePath(string raw, string matName) =>
            FindPicture(raw, $"material '{Clean(matName)}'", fileName, baseDirectory, _modelStem, canReadExternal ? readFile : null);

        private int ResolveTexCoord(Ufbx.Texture* texture)
        {
            string uvSet = ReadString(texture->UvSet);
            if (uvSet.Length == 0)
            {
                return 0;
            }

            for (nuint m = 0; m < scene->Meshes.Count; m++)
            {
                Ufbx.Mesh* mesh = scene->Meshes.Data[m];
                if (mesh->UvSets.Count > 1 && string.Equals(ReadString(mesh->UvSets.Data[1].Name), uvSet, StringComparison.Ordinal)
                    && !string.Equals(ReadString(mesh->UvSets.Data[0].Name), uvSet, StringComparison.Ordinal))
                {
                    return 1;
                }
            }

            return 0;
        }

        private static string? EmbeddedImageMimeType(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            {
                return "image/png";
            }

            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                return "image/jpeg";
            }

            return null;
        }

        // ---- Animations ------------------------------------------------------------------------------------------------------------

        private void ConvertAnimations()
        {
            for (nuint s = 0; s < scene->AnimStacks.Count; s++)
            {
                Ufbx.AnimStack* stack = scene->AnimStacks.Data[s];
                if (stack == null || stack->Anim == null)
                {
                    continue;
                }

                string stackName = ReadString(stack->Name) is { Length: > 0 } sn ? sn : $"anim_{s}";
                Ufbx.BakeOpts bakeOpts = default;
                bakeOpts.ResampleRate = 30.0;
                bakeOpts.TrimStartTime = true;
                bakeOpts.TempAllocator.MemoryLimit = memoryLimit;
                bakeOpts.ResultAllocator.MemoryLimit = memoryLimit;

                Ufbx.Error error = default;
                Ufbx.BakedAnim* baked = UfbxApi.BakeAnim(scene, stack->Anim, &bakeOpts, &error);
                if (baked == null)
                {
                    throw new ContentException($"'{fileName}': animation '{Clean(stackName)}' could not be baked: {FormatError(&error)}");
                }

                try
                {
                    var anim = new AnimationDef(stackName);
                    AddNodeAnimationTracks(baked, anim);
                    AddMorphAnimationTracks(baked, anim);
                    if (anim.Channels.Count > 0)
                    {
                        _animations.Add(anim);
                    }
                }
                finally
                {
                    UfbxApi.FreeBakedAnim(baked);
                }
            }
        }

        private void AddNodeAnimationTracks(Ufbx.BakedAnim* baked, AnimationDef anim)
        {
            for (nuint i = 0; i < baked->Nodes.Count; i++)
            {
                Ufbx.BakedNode bn = baked->Nodes.Data[i];
                if (bn.TypedId >= scene->Nodes.Count)
                {
                    continue;
                }

                Ufbx.Node* node = scene->Nodes.Data[bn.TypedId];
                if (node == null || !_nodeIndex.TryGetValue((nint)node, out int gltfNodeIndex))
                {
                    continue;
                }

                string nodeLabel = Clean(ReadString(node->Name));
                Ufbx.Transform rest = node->LocalTransform;

                // Translation
                if (bn.TranslationKeys.Count > 0 && !IsConstantVec3Equal(bn.TranslationKeys, bn.ConstantTranslation, rest.Translation))
                {
                    int keyCount = checked((int)bn.TranslationKeys.Count);
                    var times = new float[keyCount];
                    var values = new Vector3[keyCount];
                    float prevTime = 0f;
                    for (int k = 0; k < keyCount; k++)
                    {
                        Ufbx.BakedVec3 key = bn.TranslationKeys.Data[k];
                        float t = FiniteTime(key.Time, prevTime, $"animation '{Clean(anim.Name)}' node '{nodeLabel}' time");
                        prevTime = t;
                        times[k] = t;
                        values[k] = FiniteVec3(key.Value, $"animation '{Clean(anim.Name)}' node '{nodeLabel}' translation");
                    }

                    int inAcc = AddScalarAccessor(times, withBounds: true);
                    int outAcc = AddVec3Accessor(values, withBounds: false);
                    int sampler = anim.Samplers.Count;
                    anim.Samplers.Add(new AnimSamplerDef(inAcc, outAcc));
                    anim.Channels.Add(new AnimChannelDef(sampler, gltfNodeIndex, "translation"));
                }

                // Rotation
                if (bn.RotationKeys.Count > 0 && !IsConstantQuatEqual(bn.RotationKeys, bn.ConstantRotation, rest.Rotation))
                {
                    int keyCount = checked((int)bn.RotationKeys.Count);
                    var times = new float[keyCount];
                    var values = new Vector4[keyCount];
                    float prevTime = 0f;
                    Quaternion prevQ = default;
                    for (int k = 0; k < keyCount; k++)
                    {
                        Ufbx.BakedQuat key = bn.RotationKeys.Data[k];
                        float t = FiniteTime(key.Time, prevTime, $"animation '{Clean(anim.Name)}' node '{nodeLabel}' time");
                        prevTime = t;
                        times[k] = t;
                        Quaternion q = FiniteNormalizedQuat(key.Value, $"animation '{Clean(anim.Name)}' node '{nodeLabel}' rotation");
                        if (k > 0 && Quaternion.Dot(prevQ, q) < 0f)
                        {
                            q = -q;
                        }

                        prevQ = q;
                        values[k] = CleanZero(new Vector4(q.X, q.Y, q.Z, q.W));
                    }

                    int inAcc = AddScalarAccessor(times, withBounds: true);
                    int outAcc = AddAccessor(values.AsSpan(), ComponentFloat, keyCount, "VEC4");
                    int sampler = anim.Samplers.Count;
                    anim.Samplers.Add(new AnimSamplerDef(inAcc, outAcc));
                    anim.Channels.Add(new AnimChannelDef(sampler, gltfNodeIndex, "rotation"));
                }

                // Scale
                if (bn.ScaleKeys.Count > 0 && !IsConstantVec3Equal(bn.ScaleKeys, bn.ConstantScale, rest.Scale))
                {
                    int keyCount = checked((int)bn.ScaleKeys.Count);
                    var times = new float[keyCount];
                    var values = new Vector3[keyCount];
                    float prevTime = 0f;
                    for (int k = 0; k < keyCount; k++)
                    {
                        Ufbx.BakedVec3 key = bn.ScaleKeys.Data[k];
                        float t = FiniteTime(key.Time, prevTime, $"animation '{Clean(anim.Name)}' node '{nodeLabel}' time");
                        prevTime = t;
                        times[k] = t;
                        values[k] = FiniteVec3(key.Value, $"animation '{Clean(anim.Name)}' node '{nodeLabel}' scale");
                    }

                    int inAcc = AddScalarAccessor(times, withBounds: true);
                    int outAcc = AddVec3Accessor(values, withBounds: false);
                    int sampler = anim.Samplers.Count;
                    anim.Samplers.Add(new AnimSamplerDef(inAcc, outAcc));
                    anim.Channels.Add(new AnimChannelDef(sampler, gltfNodeIndex, "scale"));
                }
            }
        }

        private void AddMorphAnimationTracks(Ufbx.BakedAnim* baked, AnimationDef anim)
        {
            if (_morphNodes.Count == 0 || baked->Elements.Count == 0)
            {
                return;
            }

            foreach (AnimatedMorphNode morphNode in _morphNodes)
            {
                int targetCount = morphNode.ChannelElementIds.Length;
                Ufbx.BakedProp*[] props = new Ufbx.BakedProp*[targetCount];
                bool anyAnimated = false;
                var timeSet = new List<double>();

                for (int c = 0; c < targetCount; c++)
                {
                    Ufbx.BakedElement* elem = UfbxApi.FindBakedElementByElementId(baked, morphNode.ChannelElementIds[c]);
                    if (elem == null)
                    {
                        continue;
                    }

                    Ufbx.BakedProp* deformProp = FindBakedProp(elem, "DeformPercent");
                    if (deformProp == null || deformProp->Keys.Count == 0)
                    {
                        continue;
                    }

                    if (IsConstantWeightEqual(deformProp->Keys, deformProp->ConstantValue, morphNode.RestWeights[c]))
                    {
                        continue;
                    }

                    props[c] = deformProp;
                    anyAnimated = true;
                    for (nuint k = 0; k < deformProp->Keys.Count; k++)
                    {
                        timeSet.Add(deformProp->Keys.Data[k].Time);
                    }
                }

                if (!anyAnimated || timeSet.Count == 0)
                {
                    continue;
                }

                timeSet.Sort();
                var uniqueTimes = new List<double>(timeSet.Count);
                foreach (double t in timeSet)
                {
                    if (uniqueTimes.Count == 0 || t - uniqueTimes[^1] > 1e-6)
                    {
                        uniqueTimes.Add(t);
                    }
                }

                int keyCount = uniqueTimes.Count;
                var times = new float[keyCount];
                var weights = new float[keyCount * targetCount];
                float prevTime = 0f;
                for (int k = 0; k < keyCount; k++)
                {
                    double sampleTime = uniqueTimes[k];
                    float t = FiniteTime(sampleTime, prevTime, $"animation '{Clean(anim.Name)}' morph time");
                    prevTime = t;
                    times[k] = t;

                    for (int c = 0; c < targetCount; c++)
                    {
                        float value = props[c] != null
                            ? Finite(UfbxApi.EvaluateBakedVec3(props[c]->Keys, sampleTime).X / 100.0, $"animation '{Clean(anim.Name)}' morph weight")
                            : morphNode.RestWeights[c];
                        weights[(k * targetCount) + c] = value;
                    }
                }

                int inAcc = AddScalarAccessor(times, withBounds: true);
                int outAcc = AddScalarAccessor(weights, withBounds: false);
                int sampler = anim.Samplers.Count;
                anim.Samplers.Add(new AnimSamplerDef(inAcc, outAcc));
                anim.Channels.Add(new AnimChannelDef(sampler, morphNode.GltfNodeIndex, "weights"));
            }
        }

        private static Ufbx.BakedProp* FindBakedProp(Ufbx.BakedElement* element, string propName)
        {
            for (nuint p = 0; p < element->Props.Count; p++)
            {
                Ufbx.BakedProp* prop = &element->Props.Data[p];
                if (string.Equals(ReadString(prop->Name), propName, StringComparison.Ordinal))
                {
                    return prop;
                }
            }

            return null;
        }

        private static bool IsConstantVec3Equal(Ufbx.BakedVec3List keys, CBool isConstant, Ufbx.Vec3 rest)
        {
            if (isConstant && keys.Count > 0)
            {
                return Vec3Near(keys.Data[0].Value, rest);
            }

            for (nuint k = 0; k < keys.Count; k++)
            {
                if (!Vec3Near(keys.Data[k].Value, rest))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsConstantQuatEqual(Ufbx.BakedQuatList keys, CBool isConstant, Ufbx.Quat rest)
        {
            if (isConstant && keys.Count > 0)
            {
                return QuatNear(keys.Data[0].Value, rest);
            }

            for (nuint k = 0; k < keys.Count; k++)
            {
                if (!QuatNear(keys.Data[k].Value, rest))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsConstantWeightEqual(Ufbx.BakedVec3List keys, CBool isConstant, float restWeight)
        {
            if (isConstant && keys.Count > 0)
            {
                return Math.Abs((keys.Data[0].Value.X / 100.0) - restWeight) <= 1e-5;
            }

            for (nuint k = 0; k < keys.Count; k++)
            {
                if (Math.Abs((keys.Data[k].Value.X / 100.0) - restWeight) > 1e-5)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool Vec3Near(Ufbx.Vec3 a, Ufbx.Vec3 b) =>
            Math.Abs(a.X - b.X) <= 1e-5 && Math.Abs(a.Y - b.Y) <= 1e-5 && Math.Abs(a.Z - b.Z) <= 1e-5;

        private static bool QuatNear(Ufbx.Quat a, Ufbx.Quat b)
        {
            double dot = (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z) + (a.W * b.W);
            double la = Math.Sqrt((a.X * a.X) + (a.Y * a.Y) + (a.Z * a.Z) + (a.W * a.W));
            double lb = Math.Sqrt((b.X * b.X) + (b.Y * b.Y) + (b.Z * b.Z) + (b.W * b.W));
            return la > 1e-8 && lb > 1e-8 && Math.Abs(dot / (la * lb)) >= 1.0 - 1e-6;
        }

        // ---- BufferViews & Accessors -----------------------------------------------------------------------------------------------

        private int AddBufferViewBytes(ReadOnlySpan<byte> bytes)
        {
            int offset = _bin.AppendBytes(bytes, fileName);
            int index = _bufferViews.Count;
            _bufferViews.Add(new BufferViewDef(offset, bytes.Length));
            return index;
        }

        private int AddAccessor<T>(ReadOnlySpan<T> items, int componentType, int count, string type, float[]? min = null, float[]? max = null)
            where T : unmanaged
        {
            int offset = _bin.Append(items, fileName);
            int byteLength = items.Length * sizeof(T);
            int bv = _bufferViews.Count;
            _bufferViews.Add(new BufferViewDef(offset, byteLength));
            int acc = _accessors.Count;
            _accessors.Add(new AccessorDef(bv, componentType, count, type, min, max));
            return acc;
        }

        private int AddVec3Accessor(ReadOnlySpan<Vector3> items, bool withBounds)
        {
            float[]? min = null;
            float[]? max = null;
            if (withBounds && items.Length > 0)
            {
                Vector3 lo = items[0];
                Vector3 hi = items[0];
                for (int i = 1; i < items.Length; i++)
                {
                    lo = Vector3.Min(lo, items[i]);
                    hi = Vector3.Max(hi, items[i]);
                }

                min = [lo.X, lo.Y, lo.Z];
                max = [hi.X, hi.Y, hi.Z];
            }

            return AddAccessor(items, ComponentFloat, items.Length, "VEC3", min, max);
        }

        private int AddScalarAccessor(ReadOnlySpan<float> items, bool withBounds)
        {
            float[]? min = null;
            float[]? max = null;
            if (withBounds && items.Length > 0)
            {
                float lo = items[0];
                float hi = items[0];
                for (int i = 1; i < items.Length; i++)
                {
                    if (items[i] < lo)
                    {
                        lo = items[i];
                    }

                    if (items[i] > hi)
                    {
                        hi = items[i];
                    }
                }

                min = [lo];
                max = [hi];
            }

            return AddAccessor(items, ComponentFloat, items.Length, "SCALAR", min, max);
        }

        // ---- GLB Assembly (Utf8JsonWriter, AOT-safe) -------------------------------------------------------------------------------

        private byte[] AssembleGlb()
        {
            _bin.Align4();
            int binLength = _bin.Length;

            var jsonBuffer = new ArrayBufferWriter<byte>(4096);
            using (var w = new Utf8JsonWriter(jsonBuffer))
            {
                w.WriteStartObject();

                w.WriteStartObject("asset");
                w.WriteString("version", "2.0");
                w.WriteEndObject();

                if (_extensionsUsed.Count > 0)
                {
                    w.WriteStartArray("extensionsUsed");
                    foreach (string ext in _extensionsUsed.Order(StringComparer.Ordinal))
                    {
                        w.WriteStringValue(ext);
                    }

                    w.WriteEndArray();
                }

                w.WriteNumber("scene", 0);
                w.WriteStartArray("scenes");
                w.WriteStartObject();
                if (_rootNodes.Count > 0)
                {
                    w.WriteStartArray("nodes");
                    foreach (int r in _rootNodes)
                    {
                        w.WriteNumberValue(r);
                    }

                    w.WriteEndArray();
                }

                w.WriteEndObject();
                w.WriteEndArray();

                if (_nodes.Count > 0)
                {
                    w.WriteStartArray("nodes");
                    foreach (NodeDef node in _nodes)
                    {
                        w.WriteStartObject();
                        if (node.Name is not null)
                        {
                            w.WriteString("name", node.Name);
                        }

                        if (node.Children.Count > 0)
                        {
                            w.WriteStartArray("children");
                            foreach (int c in node.Children)
                            {
                                w.WriteNumberValue(c);
                            }

                            w.WriteEndArray();
                        }

                        if (node.Mesh is { } mi)
                        {
                            w.WriteNumber("mesh", mi);
                        }

                        if (node.Skin is { } si)
                        {
                            w.WriteNumber("skin", si);
                        }

                        if (node.Translation != Vector3.Zero)
                        {
                            WriteVec3(w, "translation", node.Translation);
                        }

                        if (!IsIdentityQuat(node.Rotation))
                        {
                            WriteVec4(w, "rotation", new Vector4(node.Rotation.X, node.Rotation.Y, node.Rotation.Z, node.Rotation.W));
                        }

                        if (node.Scale != Vector3.One)
                        {
                            WriteVec3(w, "scale", node.Scale);
                        }

                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_meshes.Count > 0)
                {
                    w.WriteStartArray("meshes");
                    foreach (MeshDef mesh in _meshes)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", mesh.Name);
                        w.WriteStartArray("primitives");
                        foreach (PrimitiveDef prim in mesh.Primitives)
                        {
                            w.WriteStartObject();
                            w.WriteStartObject("attributes");
                            w.WriteNumber("POSITION", prim.PositionAccessor);
                            if (prim.NormalAccessor is { } nrm)
                            {
                                w.WriteNumber("NORMAL", nrm);
                            }

                            if (prim.TexCoord0Accessor is { } t0)
                            {
                                w.WriteNumber("TEXCOORD_0", t0);
                            }

                            if (prim.TexCoord1Accessor is { } t1)
                            {
                                w.WriteNumber("TEXCOORD_1", t1);
                            }

                            if (prim.Joints0Accessor is { } j0)
                            {
                                w.WriteNumber("JOINTS_0", j0);
                            }

                            if (prim.Weights0Accessor is { } w0)
                            {
                                w.WriteNumber("WEIGHTS_0", w0);
                            }

                            w.WriteEndObject();
                            w.WriteNumber("indices", prim.IndicesAccessor);
                            if (prim.Material is { } mat)
                            {
                                w.WriteNumber("material", mat);
                            }

                            if (prim.Targets is { Count: > 0 })
                            {
                                w.WriteStartArray("targets");
                                foreach (MorphTargetDef target in prim.Targets)
                                {
                                    w.WriteStartObject();
                                    w.WriteNumber("POSITION", target.PositionAccessor);
                                    if (target.NormalAccessor is { } mn)
                                    {
                                        w.WriteNumber("NORMAL", mn);
                                    }

                                    w.WriteEndObject();
                                }

                                w.WriteEndArray();
                            }

                            w.WriteEndObject();
                        }

                        w.WriteEndArray();
                        if (mesh.Weights is { Length: > 0 })
                        {
                            w.WriteStartArray("weights");
                            foreach (float wt in mesh.Weights)
                            {
                                w.WriteNumberValue(wt);
                            }

                            w.WriteEndArray();
                        }

                        if (mesh.TargetNames is { Length: > 0 })
                        {
                            w.WriteStartObject("extras");
                            w.WriteStartArray("targetNames");
                            foreach (string tn in mesh.TargetNames)
                            {
                                w.WriteStringValue(tn);
                            }

                            w.WriteEndArray();
                            w.WriteEndObject();
                        }

                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_skins.Count > 0)
                {
                    w.WriteStartArray("skins");
                    foreach (SkinDef skin in _skins)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", skin.Name);
                        w.WriteNumber("inverseBindMatrices", skin.InverseBindMatricesAccessor);
                        w.WriteStartArray("joints");
                        foreach (int j in skin.Joints)
                        {
                            w.WriteNumberValue(j);
                        }

                        w.WriteEndArray();
                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_materials.Count > 0)
                {
                    w.WriteStartArray("materials");
                    foreach (MaterialDef mat in _materials)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", mat.Name);
                        w.WriteStartObject("pbrMetallicRoughness");
                        WriteVec4(w, "baseColorFactor", mat.BaseColorFactor);
                        if (mat.BaseColorTexture is { } bct)
                        {
                            WriteTextureInfo(w, "baseColorTexture", bct);
                        }

                        w.WriteNumber("metallicFactor", mat.MetallicFactor);
                        w.WriteNumber("roughnessFactor", mat.RoughnessFactor);
                        if (mat.MetallicRoughnessTexture is { } mrt)
                        {
                            WriteTextureInfo(w, "metallicRoughnessTexture", mrt);
                        }

                        w.WriteEndObject();

                        if (mat.NormalTexture is { } nt)
                        {
                            WriteTextureInfo(w, "normalTexture", nt, scale: mat.NormalScale != 1f ? mat.NormalScale : null);
                        }

                        if (mat.OcclusionTexture is { } ot)
                        {
                            WriteTextureInfo(w, "occlusionTexture", ot);
                        }

                        if (mat.EmissiveFactor != Vector3.Zero)
                        {
                            WriteVec3(w, "emissiveFactor", mat.EmissiveFactor);
                        }

                        if (mat.EmissiveTexture is { } et)
                        {
                            WriteTextureInfo(w, "emissiveTexture", et);
                        }

                        if (mat.AlphaMode is not null)
                        {
                            w.WriteString("alphaMode", mat.AlphaMode);
                        }

                        if (mat.DoubleSided)
                        {
                            w.WriteBoolean("doubleSided", true);
                        }

                        if (mat.Unlit || mat.EmissiveStrength > 1f)
                        {
                            w.WriteStartObject("extensions");
                            if (mat.Unlit)
                            {
                                w.WriteStartObject("KHR_materials_unlit");
                                w.WriteEndObject();
                            }

                            if (mat.EmissiveStrength > 1f)
                            {
                                w.WriteStartObject("KHR_materials_emissive_strength");
                                w.WriteNumber("emissiveStrength", mat.EmissiveStrength);
                                w.WriteEndObject();
                            }

                            w.WriteEndObject();
                        }

                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_textures.Count > 0)
                {
                    w.WriteStartArray("textures");
                    foreach (TextureDef tex in _textures)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("source", tex.Source);
                        w.WriteNumber("sampler", tex.Sampler);
                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_images.Count > 0)
                {
                    w.WriteStartArray("images");
                    foreach (ImageDef img in _images)
                    {
                        w.WriteStartObject();
                        if (img.Name is not null)
                        {
                            w.WriteString("name", img.Name);
                        }

                        if (img.Uri is not null)
                        {
                            w.WriteString("uri", img.Uri);
                        }

                        if (img.BufferView is { } bv)
                        {
                            w.WriteNumber("bufferView", bv);
                        }

                        if (img.MimeType is not null)
                        {
                            w.WriteString("mimeType", img.MimeType);
                        }

                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_samplers.Count > 0)
                {
                    w.WriteStartArray("samplers");
                    foreach (SamplerDef samp in _samplers)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("wrapS", samp.WrapS);
                        w.WriteNumber("wrapT", samp.WrapT);
                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_animations.Count > 0)
                {
                    w.WriteStartArray("animations");
                    foreach (AnimationDef anim in _animations)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", anim.Name);
                        w.WriteStartArray("samplers");
                        foreach (AnimSamplerDef samp in anim.Samplers)
                        {
                            w.WriteStartObject();
                            w.WriteNumber("input", samp.InputAccessor);
                            w.WriteNumber("output", samp.OutputAccessor);
                            w.WriteString("interpolation", "LINEAR");
                            w.WriteEndObject();
                        }

                        w.WriteEndArray();
                        w.WriteStartArray("channels");
                        foreach (AnimChannelDef ch in anim.Channels)
                        {
                            w.WriteStartObject();
                            w.WriteNumber("sampler", ch.SamplerIndex);
                            w.WriteStartObject("target");
                            w.WriteNumber("node", ch.NodeIndex);
                            w.WriteString("path", ch.Path);
                            w.WriteEndObject();
                            w.WriteEndObject();
                        }

                        w.WriteEndArray();
                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_accessors.Count > 0)
                {
                    w.WriteStartArray("accessors");
                    foreach (AccessorDef acc in _accessors)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("bufferView", acc.BufferView);
                        w.WriteNumber("componentType", acc.ComponentType);
                        w.WriteNumber("count", acc.Count);
                        w.WriteString("type", acc.Type);
                        if (acc.Min is not null)
                        {
                            w.WriteStartArray("min");
                            foreach (float v in acc.Min)
                            {
                                w.WriteNumberValue(v);
                            }

                            w.WriteEndArray();
                        }

                        if (acc.Max is not null)
                        {
                            w.WriteStartArray("max");
                            foreach (float v in acc.Max)
                            {
                                w.WriteNumberValue(v);
                            }

                            w.WriteEndArray();
                        }

                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (_bufferViews.Count > 0)
                {
                    w.WriteStartArray("bufferViews");
                    foreach (BufferViewDef bv in _bufferViews)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("buffer", 0);
                        w.WriteNumber("byteOffset", bv.ByteOffset);
                        w.WriteNumber("byteLength", bv.ByteLength);
                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                if (binLength > 0)
                {
                    w.WriteStartArray("buffers");
                    w.WriteStartObject();
                    w.WriteNumber("byteLength", binLength);
                    w.WriteEndObject();
                    w.WriteEndArray();
                }

                w.WriteEndObject();
            }

            ReadOnlySpan<byte> jsonSpan = jsonBuffer.WrittenSpan;
            int jsonPad = (4 - (jsonSpan.Length & 3)) & 3;
            int jsonChunkLen = jsonSpan.Length + jsonPad;
            long totalLen = 12L + 8L + jsonChunkLen + (binLength > 0 ? 8L + binLength : 0L);
            if (totalLen > MaxGlbBytes)
            {
                throw new ContentException($"'{fileName}' converts to more than 2 GB, which is over the limit.");
            }

            byte[] glb = new byte[(int)totalLen];
            Span<byte> dst = glb;
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), 0x46546C67u); // "glTF"
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), 2u);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), (uint)totalLen);

            int pos = 12;
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos, 4), (uint)jsonChunkLen);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos + 4, 4), 0x4E4F534Au); // "JSON"
            pos += 8;
            jsonSpan.CopyTo(dst.Slice(pos, jsonSpan.Length));
            pos += jsonSpan.Length;
            for (int i = 0; i < jsonPad; i++)
            {
                dst[pos++] = 0x20;
            }

            if (binLength > 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos, 4), (uint)binLength);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos + 4, 4), 0x004E4942u); // "BIN\0"
                pos += 8;
                _bin.WrittenSpan.CopyTo(dst.Slice(pos, binLength));
            }

            return glb;
        }

        private static void WriteTextureInfo(Utf8JsonWriter w, string propertyName, TextureBinding binding, float? scale = null)
        {
            w.WriteStartObject(propertyName);
            w.WriteNumber("index", binding.TextureIndex);
            if (binding.TexCoord != 0)
            {
                w.WriteNumber("texCoord", binding.TexCoord);
            }

            if (scale is { } s)
            {
                w.WriteNumber("scale", s);
            }

            if (binding.Offset is not null || binding.Scale is not null || binding.Rotation != 0f)
            {
                w.WriteStartObject("extensions");
                w.WriteStartObject("KHR_texture_transform");
                if (binding.Offset is { } off)
                {
                    w.WriteStartArray("offset");
                    w.WriteNumberValue(off.X);
                    w.WriteNumberValue(off.Y);
                    w.WriteEndArray();
                }

                if (binding.Scale is { } sc)
                {
                    w.WriteStartArray("scale");
                    w.WriteNumberValue(sc.X);
                    w.WriteNumberValue(sc.Y);
                    w.WriteEndArray();
                }

                if (binding.Rotation != 0f)
                {
                    w.WriteNumber("rotation", binding.Rotation);
                }

                w.WriteEndObject();
                w.WriteEndObject();
            }

            w.WriteEndObject();
        }

        private static void WriteVec3(Utf8JsonWriter w, string propertyName, Vector3 v)
        {
            w.WriteStartArray(propertyName);
            w.WriteNumberValue(v.X);
            w.WriteNumberValue(v.Y);
            w.WriteNumberValue(v.Z);
            w.WriteEndArray();
        }

        private static void WriteVec4(Utf8JsonWriter w, string propertyName, Vector4 v)
        {
            w.WriteStartArray(propertyName);
            w.WriteNumberValue(v.X);
            w.WriteNumberValue(v.Y);
            w.WriteNumberValue(v.Z);
            w.WriteNumberValue(v.W);
            w.WriteEndArray();
        }

        // ---- Math & validation helpers ---------------------------------------------------------------------------------------------

        private float Finite(double value, string what)
        {
            float f = (float)value;
            if (!float.IsFinite(f))
            {
                throw new ContentException($"'{fileName}' has a non-finite value in {what}.");
            }

            return f == 0f ? 0f : f;
        }

        private float FiniteTime(double value, float minTime, string what)
        {
            float t = Finite(value, what);
            return t < minTime ? minTime : t;
        }

        private Vector3 FiniteVec3(Ufbx.Vec3 v, string what) =>
            new(Finite(v.X, what), Finite(v.Y, what), Finite(v.Z, what));

        private Quaternion FiniteNormalizedQuat(Ufbx.Quat q, string what)
        {
            float x = Finite(q.X, what);
            float y = Finite(q.Y, what);
            float z = Finite(q.Z, what);
            float w = Finite(q.W, what);
            float lenSq = (x * x) + (y * y) + (z * z) + (w * w);
            if (lenSq <= 1e-12f)
            {
                return Quaternion.Identity;
            }

            float inv = 1f / MathF.Sqrt(lenSq);
            return new Quaternion(CleanZero(x * inv), CleanZero(y * inv), CleanZero(z * inv), CleanZero(w * inv));
        }

        private void AppendMatrix4x4(List<float> dst, Ufbx.Matrix m, string what)
        {
            // ufbx_matrix stores 4 columns (cols[0..2] basis vectors, cols[3] translation), matching glTF's column-major MAT4.
            dst.Add(Finite(m.M00, what));
            dst.Add(Finite(m.M10, what));
            dst.Add(Finite(m.M20, what));
            dst.Add(0f);
            dst.Add(Finite(m.M01, what));
            dst.Add(Finite(m.M11, what));
            dst.Add(Finite(m.M21, what));
            dst.Add(0f);
            dst.Add(Finite(m.M02, what));
            dst.Add(Finite(m.M12, what));
            dst.Add(Finite(m.M22, what));
            dst.Add(0f);
            dst.Add(Finite(m.M03, what));
            dst.Add(Finite(m.M13, what));
            dst.Add(Finite(m.M23, what));
            dst.Add(1f);
        }

        private static float CleanZero(float v) => v == 0f ? 0f : v;

        private static Vector3 CleanZero(Vector3 v) => new(CleanZero(v.X), CleanZero(v.Y), CleanZero(v.Z));

        private static Vector4 CleanZero(Vector4 v) => new(CleanZero(v.X), CleanZero(v.Y), CleanZero(v.Z), CleanZero(v.W));

        private static bool IsIdentityQuat(Quaternion q) =>
            MathF.Abs(q.X) <= 1e-6f && MathF.Abs(q.Y) <= 1e-6f && MathF.Abs(q.Z) <= 1e-6f && MathF.Abs(MathF.Abs(q.W) - 1f) <= 1e-6f;

        private static bool IsIdentityTransform(Ufbx.Transform t) =>
            Math.Abs(t.Translation.X) <= 1e-6 && Math.Abs(t.Translation.Y) <= 1e-6 && Math.Abs(t.Translation.Z) <= 1e-6
            && Math.Abs(t.Rotation.X) <= 1e-6 && Math.Abs(t.Rotation.Y) <= 1e-6 && Math.Abs(t.Rotation.Z) <= 1e-6 && Math.Abs(Math.Abs(t.Rotation.W) - 1.0) <= 1e-6
            && Math.Abs(t.Scale.X - 1.0) <= 1e-6 && Math.Abs(t.Scale.Y - 1.0) <= 1e-6 && Math.Abs(t.Scale.Z - 1.0) <= 1e-6;

        private static Ufbx.Vec2 GetVec2(in Ufbx.VertexVec2 attr, uint index)
        {
            if (!attr.Exists || index >= attr.Indices.Count)
            {
                return default;
            }

            uint vi = attr.Indices.Data[index];
            return vi < attr.Values.Count ? attr.Values.Data[vi] : default;
        }

        private static Ufbx.Vec3 GetVec3(in Ufbx.VertexVec3 attr, uint index)
        {
            if (!attr.Exists || index >= attr.Indices.Count)
            {
                return default;
            }

            uint vi = attr.Indices.Data[index];
            return vi < attr.Values.Count ? attr.Values.Data[vi] : default;
        }
    }

    // ---- Shared string & path helpers ------------------------------------------------------------------------------------------

    private static string ReadString(Ufbx.String s) =>
        s.Data == null || s.Length == 0 ? "" : Encoding.UTF8.GetString(s.Data, checked((int)s.Length));

    private static string FormatError(Ufbx.Error* error)
    {
        byte* buf = stackalloc byte[512];
        nuint len = UfbxApi.FormatError(buf, 512, error);
        if (len > 0)
        {
            return Encoding.UTF8.GetString(buf, (int)Math.Min(len, 511));
        }

        string desc = ReadString(error->Description);
        return desc.Length > 0 ? desc : error->Type.ToString();
    }

    private static string TextureRawPath(Ufbx.Texture* texture)
    {
        if (ReadString(texture->RelativeFilename) is { Length: > 0 } rel)
        {
            return rel;
        }

        if (ReadString(texture->Filename) is { Length: > 0 } file)
        {
            return file;
        }

        return ReadString(texture->AbsoluteFilename);
    }

    /// <summary>What a message calls the texture: the name of its file, as the path in front of it is one of the computer that wrote the model.</summary>
    private static string TextureLabel(Ufbx.Texture* texture)
    {
        string file = LastSegment(TextureRawPath(texture).Replace('\\', '/'));
        return file.Length > 0 ? file : ReadString(texture->Name) is { Length: > 0 } name ? name : "texture";
    }

    private static string TextureImageName(Ufbx.Texture* texture)
    {
        string raw = TextureRawPath(texture);
        if (raw.Length > 0)
        {
            string last = LastSegment(raw.Replace('\\', '/'));
            if (last.Length > 0)
            {
                return last;
            }
        }

        return ReadString(texture->Name) is { Length: > 0 } name ? name : $"texture_{texture->TypedId}";
    }

    /// <summary>
    /// The picture a model names, as a path relative to the model's folder, from the first of <see cref="TextureCandidates"/> that <paramref name="read"/> can read; null, with a warning, when it is no picture the
    /// engine reads or is nowhere. <paramref name="who"/> names what uses it, for the warning. Null for <paramref name="read"/> when the model has no folder.
    /// </summary>
    internal static string? FindPicture(string raw, string who, string fileName, string baseDirectory, string modelStem, Func<string, byte[]>? read)
    {
        List<string> candidates = TextureCandidates(raw, modelStem);
        if (candidates.Count == 0)
        {
            return null;
        }

        string fileNameOnly = LastSegment(candidates[0]);
        string ext = Path.GetExtension(fileNameOnly);
        if (ext.Length == 0 || !s_supportedTextureExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            Log.Warn(LogCategory, $"'{fileName}': {who} uses texture '{Clean(fileNameOnly)}' ({(ext.Length == 0 ? "no extension" : ext)}), which is not a supported image format; ignored.");
            return null;
        }

        if (read is null)
        {
            Log.Warn(LogCategory, $"'{fileName}': texture '{Clean(fileNameOnly)}' cannot be resolved without a base directory.");
            return null;
        }

        foreach (string candidate in candidates)
        {
            string full = Resolve(baseDirectory, candidate);
            try
            {
                _ = read(full);
                return candidate;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException)
            {
                // Try the next location.
            }
        }

        Log.Warn(LogCategory, $"'{fileName}': texture '{Clean(fileNameOnly)}' was not found beside the model.");
        return null;
    }

    private static string Resolve(string baseDirectory, string relative) =>
        VfsPath.IsVirtual(baseDirectory)
            ? VfsPath.Normalize(VfsPath.Combine(baseDirectory, relative))
            : Path.Combine(baseDirectory, relative.Replace('/', Path.DirectorySeparatorChar));

    private static bool IsAbsolutePath(string slashed) =>
        slashed.Length > 0 && (slashed[0] == '/'
            || (slashed.Length >= 2 && char.IsAsciiLetter(slashed[0]) && slashed[1] == ':')
            || slashed.Contains("://", StringComparison.Ordinal));

    internal static string LastSegment(string slashed)
    {
        int slash = slashed.LastIndexOf('/');
        return slash >= 0 ? slashed[(slash + 1)..] : slashed;
    }

    /// <summary>
    /// Where the file a model names for a texture is looked for, relative to the model's folder and in this order: the path as it is written, then its file name beside the model, in <c>textures/</c>, in
    /// <c>&lt;model&gt;.fbm/</c> and in a <c>textures</c> folder beside the model's own (kits have one for all their models). An absolute path, or one that leaves the model's folder, is where the file was on the machine that wrote the model: only its name is looked for. Empty when it names no file.
    /// </summary>
    internal static List<string> TextureCandidates(string raw, string modelStem)
    {
        var candidates = new List<string>(7);
        if (TryNormalizeRelative(raw, out string? relative))
        {
            candidates.Add(relative);
        }

        string name = LastSegment(relative ?? raw.Replace('\\', '/'));
        if (name.Length > 0 && name is not "." and not "..")
        {
            foreach (string candidate in (ReadOnlySpan<string>)[name, "textures/" + name, "Textures/" + name, modelStem + ".fbm/" + name, "../textures/" + name, "../Textures/" + name])
            {
                if (!candidates.Contains(candidate))
                {
                    candidates.Add(candidate);
                }
            }
        }

        return candidates;
    }

    /// <summary>The path with forward slashes and without <c>.</c> and <c>..</c>; false for one that is absolute, leaves the folder it starts in or names nothing.</summary>
    internal static bool TryNormalizeRelative(string raw, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        string slashed = raw.Replace('\\', '/');
        if (IsAbsolutePath(slashed))
        {
            return false;
        }

        var segments = new List<string>();
        foreach (string part in slashed.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (segments.Count == 0)
                {
                    return false;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(part);
        }

        if (segments.Count == 0)
        {
            return false;
        }

        normalized = string.Join('/', segments);
        return true;
    }

    internal static string EscapeRelativeUri(string relative) =>
        string.Join('/', relative.Split('/').Select(Uri.EscapeDataString));

    private static string Clean(string name)
    {
        var text = new StringBuilder(Math.Min(name.Length, 64));
        foreach (char c in name.Length > 64 ? name[..64] : name)
        {
            text.Append(char.IsControl(c) ? '?' : c);
        }

        return text.ToString();
    }
}
