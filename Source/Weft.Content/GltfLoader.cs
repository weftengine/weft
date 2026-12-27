using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Interop;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using Gltf = Weft.Native.Cgltf;

namespace Weft.Content;

/// <summary>
/// Reads glTF 2.0 (.gltf with its files, or .glb) into a <see cref="ModelData"/>: the default scene's meshes placed in the world, metallic-roughness
/// materials with their textures decoded, and punctual lights. Supported extensions: KHR_texture_transform, KHR_texture_basisu, KHR_materials_emissive_strength,
/// KHR_materials_unlit, KHR_materials_clearcoat, KHR_materials_sheen, KHR_materials_specular, KHR_materials_ior, KHR_materials_anisotropy, KHR_lights_punctual. Draco and meshopt compression are
/// refused with a clear error; any other extension is ignored, with one note in the log for the file (a note, not an error: a file that requires one is shown without it, as before).
/// </summary>
public static class GltfLoader
{
    /// <summary>The extensions the loader reads (or, for the compressions, refuses itself): the ones that are not in this list are ignored with a note.</summary>
    private static readonly HashSet<string> s_known = new(StringComparer.Ordinal)
    {
        "KHR_texture_transform",
        "KHR_texture_basisu",
        "KHR_materials_emissive_strength",
        "KHR_materials_unlit",
        "KHR_materials_clearcoat",
        "KHR_materials_sheen",
        "KHR_materials_specular",
        "KHR_materials_ior",
        "KHR_materials_anisotropy",
        "KHR_lights_punctual",
        "KHR_mesh_quantization",
        "KHR_draco_mesh_compression",
        "EXT_meshopt_compression",
    };

    public static ModelData Load(string path, ContentOptions? options = null)
    {
        options ??= new ContentOptions();
        byte[] bytes;
        try
        {
            bytes = (options.ReadFile ?? File.ReadAllBytes)(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ContentException($"Cannot read '{path}': {e.Message}", e);
        }

        string directory = VfsPath.IsVirtual(path) ? VfsPath.DirectoryOf(VfsPath.Normalize(path)) : Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        return Load(bytes, directory, options, Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>Reads a model from memory. Files it refers to are looked for in <paramref name="baseDirectory"/>, a folder or a virtual path such as <c>res://models</c> (read with <see cref="ContentOptions.ReadFile"/>).</summary>
    public static ModelData Load(ReadOnlySpan<byte> file, string baseDirectory, ContentOptions? options = null, string name = "model") =>
        new Builder(options ?? new ContentOptions(), baseDirectory, name).Build(file);

    /// <summary>What cgltf's file callbacks read with, and why the last read failed.</summary>
    private sealed class FileReader(Func<string, byte[]> read)
    {
        public byte[] Read(string path) => read(path);

        public string? LastError { get; set; }
    }

    /// <summary>cgltf's allocator and file reader in managed code. They are called from native code, so nothing may throw out of them.</summary>
    private static unsafe class CgltfMemory
    {
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        public static void* Alloc(void* user, nuint size)
        {
            try
            {
                return NativeMemory.Alloc(Math.Max(size, 1));
            }
            catch (OutOfMemoryException)
            {
                return null; // cgltf answers OutOfMemory
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        public static void Free(void* user, void* pointer) => NativeMemory.Free(pointer);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        public static Gltf.Result Read(Gltf.MemoryOptions* memory, Gltf.FileOptions* file, byte* path, nuint* size, void** data)
        {
            var reader = (FileReader?)GCHandle.FromIntPtr((nint)file->UserData).Target;
            try
            {
                string name = Utf8.FromPointer(path) ?? "";
                byte[] bytes = reader!.Read(VfsPath.IsVirtual(name) ? VfsPath.Normalize(name) : name);
                // cgltf says how much it needs (0: all there is) and does not look at what it got.
                if ((nuint)bytes.Length < *size)
                {
                    reader.LastError = $"'{name}' has {bytes.Length} bytes and {*size} are needed";
                    return Gltf.Result.DataTooShort;
                }

                void* buffer = memory->AllocFunc(memory->UserData, (nuint)Math.Max(bytes.Length, 1));
                if (buffer == null)
                {
                    return Gltf.Result.OutOfMemory;
                }

                bytes.CopyTo(new Span<byte>(buffer, bytes.Length));
                *size = (nuint)bytes.Length;
                *data = buffer;
                return Gltf.Result.Success;
            }
            catch (Exception e)
            {
                if (reader is not null)
                {
                    reader.LastError = e.Message;
                }

                return e is FileNotFoundException or DirectoryNotFoundException ? Gltf.Result.FileNotFound : Gltf.Result.IoError;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        public static void Release(Gltf.MemoryOptions* memory, Gltf.FileOptions* file, void* data) => memory->FreeFunc(memory->UserData, data);
    }

    private sealed unsafe class Builder
    {
        private const string LogCategory = "Content";

        private readonly ContentOptions _options;
        private readonly string _baseDirectory;
        private readonly string _name;
        private readonly List<MeshData> _meshes = [];
        private readonly Dictionary<(nint Primitive, int Skin), int> _meshByPrimitive = [];
        private readonly List<MaterialData> _materials = [];
        private readonly Dictionary<nint, int> _materialByPointer = [];
        private readonly List<TextureData> _textures = [];
        private readonly List<DeferredTexture> _deferred = [];
        private readonly Dictionary<(nint Image, nint Sampler, bool Srgb), int> _textureByKey = [];
        private readonly List<MeshInstance> _instances = [];
        private readonly List<LightData> _lights = [];
        private readonly List<SkinData> _skins = [];
        private readonly Dictionary<nint, int> _skinByPointer = [];
        private readonly Dictionary<nint, int> _nodeToJointIndex = [];
        private readonly List<ModelNode> _nodes = [];
        private readonly List<ushort[]> _jointsOfSkin = []; // for each skin of the file: the place of each of its joints in the skeleton
        private readonly HashSet<nint> _aboveJoints = []; // the nodes that are not joints and have some below them
        private readonly List<AnimationClipData> _animations = [];
        private Gltf.Data* _data;
        private int _defaultMaterial = -1;
        private long _vertexTotal;
        private bool _saidMorphTargets;

        public Builder(ContentOptions options, string baseDirectory, string name)
        {
            _options = options;
            _baseDirectory = baseDirectory;
            _name = name;
        }

        public ModelData Build(ReadOnlySpan<byte> file)
        {
            // cgltf does not copy a .glb's binary chunk: its buffers point into the memory given to Parse, so that memory has to stay
            // put until Free. A managed array (even pinned only for the call) would be moved or collected under the data's feet.
            byte* memory = (byte*)NativeMemory.Alloc((nuint)Math.Max(file.Length, 1));
            file.CopyTo(new Span<byte>(memory, file.Length));

            // cgltf allocates with ours and reads the files it refers to (external .bin buffers) through ours, so that a model in a pack or a zip loads like one on disk.
            var reader = new FileReader(_options.ReadFile ?? File.ReadAllBytes);
            GCHandle readerHandle = GCHandle.Alloc(reader);
            var parseOptions = new Gltf.Options();
            parseOptions.Memory.AllocFunc = &CgltfMemory.Alloc;
            parseOptions.Memory.FreeFunc = &CgltfMemory.Free;
            parseOptions.File.Read = &CgltfMemory.Read;
            parseOptions.File.Release = &CgltfMemory.Release;
            parseOptions.File.UserData = (void*)GCHandle.ToIntPtr(readerHandle);

            Gltf.Data* data;
            Gltf.Result result = CgltfApi.Parse(&parseOptions, memory, (nuint)file.Length, &data);
            if (result != Gltf.Result.Success)
            {
                readerHandle.Free();
                NativeMemory.Free(memory);
                throw new ContentException($"'{_name}' is not a readable glTF file: {result}");
            }

            _data = data;
            try
            {
                CheckSizes();
                CheckDepth();
                DecodeStrings();

                // External .bin files are found relative to this path; embedded buffers need none.
                string reference = Resolve(_name + Assets.AssetFormats.Gltf.Extension);
                fixed (byte* path = Utf8.ToZeroTerminated(reference))
                {
                    result = CgltfApi.LoadBuffers(&parseOptions, data, path);
                }

                if (result != Gltf.Result.Success)
                {
                    throw new ContentException($"'{_name}' refers to data that cannot be loaded: {result}{(reader.LastError is { } why ? $" ({why})" : "")}");
                }

                result = CgltfApi.Validate(data);
                if (result != Gltf.Result.Success)
                {
                    throw new ContentException($"'{_name}' is not valid glTF: {result}");
                }

                RefuseCompression();
                NoteExtensions();
                LoadSkins();
                VisitScene();
                LoadAnimations();
                return Finish();
            }
            finally
            {
                CgltfApi.Free(data);
                NativeMemory.Free(memory);
                readerHandle.Free();
            }
        }

        /// <summary>
        /// Refuses every size, offset and count over <see cref="int.MaxValue"/>, which no array here could hold. It comes before cgltf's own checks, which multiply and add them in 64 bits without looking whether the
        /// result went round: a count that is too large would pass for a small one.
        /// </summary>
        private void CheckSizes()
        {
            for (nuint i = 0; i < _data->BuffersCount; i++)
            {
                CheckSize("buffer", i, _data->Buffers[i].Size);
            }

            for (nuint i = 0; i < _data->BufferViewsCount; i++)
            {
                Gltf.BufferView* view = &_data->BufferViews[i];
                CheckSize("buffer view", i, Math.Max(Math.Max(view->Offset, view->Size), view->Stride));
            }

            for (nuint i = 0; i < _data->AccessorsCount; i++)
            {
                Gltf.Accessor* accessor = &_data->Accessors[i];
                CheckSize("accessor", i, Math.Max(Math.Max(accessor->Offset, accessor->Count), accessor->Stride));
                if (accessor->BufferView == null && accessor->Count > (ulong)_options.MaxVertices)
                {
                    throw new ContentException($"'{_name}': accessor {i} has {accessor->Count} values and no data, more than is read here."); // the values are zeros, so the size of the file says nothing about them
                }

                if (accessor->IsSparse != 0)
                {
                    CheckSize("accessor", i, Math.Max(Math.Max(accessor->Sparse.Count, accessor->Sparse.IndicesByteOffset), accessor->Sparse.ValuesByteOffset));
                }
            }
        }

        /// <summary>Makes the names and the URIs what the file means: cgltf leaves them as the JSON spells them, and an exporter may write every letter that is not ASCII as an escape (<c>\u00c9p\u00e9e</c>).</summary>
        private void DecodeStrings()
        {
            Each(_data->Buffers, _data->BuffersCount, buffer => DecodeString(buffer->Uri));
            Each(_data->Images, _data->ImagesCount, image =>
            {
                DecodeString(image->Name);
                DecodeString(image->Uri);
            });
            Each(_data->Materials, _data->MaterialsCount, material => DecodeString(material->Name));
            Each(_data->Meshes, _data->MeshesCount, mesh => DecodeString(mesh->Name));
            Each(_data->Nodes, _data->NodesCount, node => DecodeString(node->Name));
            Each(_data->Skins, _data->SkinsCount, skin => DecodeString(skin->Name));
            Each(_data->Animations, _data->AnimationsCount, animation => DecodeString(animation->Name));
            Each(_data->Lights, _data->LightsCount, light => DecodeString(light->Name));
        }

        private delegate void Visit<T>(T* item)
            where T : unmanaged;

        private static void Each<T>(T* items, nuint count, Visit<T> visit)
            where T : unmanaged
        {
            for (nuint i = 0; i < count; i++)
            {
                visit(&items[i]);
            }
        }

        // In place: what an escape stands for is never longer than the escape. (cgltf_decode_string does the same, and makes two broken letters of one that is written as two escapes, 😀.)
        private static void DecodeString(byte* text)
        {
            if (text == null)
            {
                return;
            }

            ReadOnlySpan<byte> raw = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text);
            if (!raw.Contains((byte)'\\'))
            {
                return;
            }

            string spelled = System.Text.Encoding.UTF8.GetString(raw);
            var decoded = new System.Text.StringBuilder(spelled.Length);
            for (int i = 0; i < spelled.Length; i++)
            {
                if (spelled[i] != '\\' || i + 1 == spelled.Length)
                {
                    decoded.Append(spelled[i]);
                    continue;
                }

                char escape = spelled[++i];
                if (escape == 'u' && i + 4 < spelled.Length && ushort.TryParse(spelled.AsSpan(i + 1, 4), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out ushort unit))
                {
                    decoded.Append((char)unit);
                    i += 4;
                    continue;
                }

                decoded.Append(escape switch { 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => escape });
            }

            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(decoded.ToString());
            if (bytes.Length <= raw.Length)
            {
                bytes.CopyTo(new Span<byte>(text, bytes.Length));
                text[bytes.Length] = 0;
            }
        }

        /// <summary>Refuses nodes that are too deep inside each other, or in a loop. Also before cgltf's checks, which walk up from every node to its root.</summary>
        private void CheckDepth()
        {
            for (nuint i = 0; i < _data->NodesCount; i++)
            {
                int depth = 0;
                for (Gltf.Node* up = _data->Nodes[i].Parent; up != null; up = up->Parent)
                {
                    if (++depth >= ModelData.MaxDepth)
                    {
                        throw new ContentException($"'{_name}' has more than {ModelData.MaxDepth} nodes inside each other, or nodes in a loop.");
                    }
                }
            }
        }

        private void CheckSize(string what, nuint index, nuint size)
        {
            if (size > int.MaxValue)
            {
                throw new ContentException($"'{_name}': {what} {index} has a size, an offset or a count of {size}, and the most is {int.MaxValue}.");
            }
        }

        /// <summary>A file the model refers to, as a path inside the folder it is in: a folder, or a virtual path (where <c>..</c> stops at the root of its scheme).</summary>
        private string Resolve(string relative) =>
            VfsPath.IsVirtual(_baseDirectory) ? VfsPath.Normalize(VfsPath.Combine(_baseDirectory, relative)) : Path.Combine(_baseDirectory, relative);

        private void RefuseCompression()
        {
            for (nuint m = 0; m < _data->MeshesCount; m++)
            {
                for (nuint p = 0; p < _data->Meshes[m].PrimitivesCount; p++)
                {
                    if (_data->Meshes[m].Primitives[p].HasDracoMeshCompression != 0)
                    {
                        throw new ContentException($"'{_name}' uses Draco mesh compression, which is not supported. Re-export it uncompressed (or with meshopt-free quantization).");
                    }
                }
            }

            for (nuint v = 0; v < _data->BufferViewsCount; v++)
            {
                if (_data->BufferViews[v].HasMeshoptCompression != 0)
                {
                    throw new ContentException($"'{_name}' uses EXT_meshopt_compression, which is not supported.");
                }
            }
        }

        /// <summary>
        /// One note in the log for the extensions the file uses that the loader does not read (the file is shown without them), and an error for the ones it requires: glTF says a viewer that cannot
        /// read a required extension must not show the file.
        /// </summary>
        private void NoteExtensions()
        {
            var ignored = new List<string>();
            for (nuint i = 0; i < _data->ExtensionsUsedCount; i++)
            {
                string name = Utf8.FromPointer(_data->ExtensionsUsed[i]) ?? "";
                if (!s_known.Contains(name) && !ignored.Contains(name))
                {
                    ignored.Add(name);
                }
            }

            var required = new List<string>();
            for (nuint i = 0; i < _data->ExtensionsRequiredCount; i++)
            {
                string name = Utf8.FromPointer(_data->ExtensionsRequired[i]) ?? "";
                if (!s_known.Contains(name) && !required.Contains(name))
                {
                    required.Add(name);
                }
            }

            // glTF says a viewer that cannot read an extension a file requires must not show the file: it would be drawn wrongly.
            if (required.Count > 0)
            {
                throw new ContentException($"'{_name}' requires {string.Join(", ", required.Select(Clean))}, which the engine does not read.");
            }

            ignored.RemoveAll(required.Contains);
            if (ignored.Count > 0)
            {
                Log.Info(LogCategory, $"'{_name}' uses {string.Join(", ", ignored.Select(Clean))}, which the engine does not read; ignored.");
            }
        }

        /// <summary>A name from the file, for a message: without control characters and cut short.</summary>
        private static string Clean(string name)
        {
            var text = new System.Text.StringBuilder(Math.Min(name.Length, 64));
            foreach (char c in name.Length > 64 ? name[..64] : name)
            {
                text.Append(char.IsControl(c) ? '?' : c);
            }

            return text.ToString();
        }

        private void VisitScene()
        {
            Gltf.Scene* scene = _data->Scene != null ? _data->Scene : _data->ScenesCount > 0 ? _data->Scenes : null;
            if (scene != null)
            {
                for (nuint i = 0; i < scene->NodesCount; i++)
                {
                    VisitNode(scene->Nodes[i]);
                }

                return;
            }

            // No scene: every node without a parent is a root.
            for (nuint i = 0; i < _data->NodesCount; i++)
            {
                if (_data->Nodes[i].Parent == null)
                {
                    VisitNode(&_data->Nodes[i]);
                }
            }
        }

        private void VisitNode(Gltf.Node* node)
        {
            Matrix4x4 world = WorldMatrix(node);
            if (Utf8.FromPointer(node->Name) is { Length: > 0 } name)
            {
                int joint = -1;
                for (Gltf.Node* up = node; up != null && !_nodeToJointIndex.TryGetValue((nint)up, out joint); up = up->Parent)
                {
                    joint = -1;
                }

                _nodes.Add(new ModelNode(name, world, joint));
            }

            if (node->Mesh != null)
            {
                int skinIndex = node->Skin != null && _skinByPointer.TryGetValue((nint)node->Skin, out int si) ? si : -1;
                for (nuint p = 0; p < node->Mesh->PrimitivesCount; p++)
                {
                    int mesh = MeshFor(node->Mesh, &node->Mesh->Primitives[p], (int)p, skinIndex);
                    if (mesh >= 0)
                    {
                        _instances.Add(new MeshInstance(mesh, world, skinIndex >= 0 ? 0 : -1));
                    }
                }
            }

            if (node->Light != null)
            {
                _lights.Add(Light(node->Light, world));
            }

            for (nuint c = 0; c < node->ChildrenCount; c++)
            {
                VisitNode(node->Children[c]);
            }
        }

        private static Matrix4x4 LocalMatrix(Gltf.Node* node)
        {
            float* m = stackalloc float[16];
            CgltfApi.NodeTransformLocal(node, m);
            return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
        }

        private static Matrix4x4 WorldMatrix(Gltf.Node* node)
        {
            // glTF stores matrices column-major for column vectors; read as rows that is exactly System.Numerics' row-vector convention.
            float* m = stackalloc float[16];
            CgltfApi.NodeTransformWorld(node, m);
            return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
        }

        private static LightData Light(Gltf.Light* light, Matrix4x4 world)
        {
            LightKind kind = light->Type switch
            {
                Gltf.LightType.Directional => LightKind.Directional,
                Gltf.LightType.Spot => LightKind.Spot,
                _ => LightKind.Point,
            };
            Vector3 direction = Vector3.TransformNormal(-Vector3.UnitZ, world);
            return new LightData(
                Utf8.FromPointer(light->Name) ?? "",
                kind,
                new Vector3(light->Color[0], light->Color[1], light->Color[2]),
                light->Intensity,
                light->Range,
                light->SpotInnerConeAngle,
                light->SpotOuterConeAngle == 0f ? MathF.PI / 4f : light->SpotOuterConeAngle,
                world.Translation,
                direction.LengthSquared() > 0f ? Vector3.Normalize(direction) : -Vector3.UnitZ);
        }

        private int MeshFor(Gltf.Mesh* mesh, Gltf.Primitive* primitive, int primitiveIndex, int skin)
        {
            // Nodes that draw one mesh with two skins need its vertices twice: they name other joints.
            var key = ((nint)primitive, _data->SkinsCount > 1 ? skin : 0);
            if (_meshByPrimitive.TryGetValue(key, out int known))
            {
                return known;
            }

            int index = -1;
            if (primitive->Type is Gltf.PrimitiveType.Triangles or Gltf.PrimitiveType.TriangleStrip or Gltf.PrimitiveType.TriangleFan)
            {
                index = BuildMesh(mesh, primitive, primitiveIndex, skin);
            }
            else
            {
                Log.Warn(LogCategory, $"'{_name}': skipping a {primitive->Type} primitive; only triangles are drawn.");
            }

            _meshByPrimitive[key] = index;
            return index;
        }

        private int BuildMesh(Gltf.Mesh* mesh, Gltf.Primitive* primitive, int primitiveIndex, int skin)
        {
            Gltf.Accessor* positions = null;
            Gltf.Accessor* normals = null;
            Gltf.Accessor* tangents = null;
            Gltf.Accessor* uvs = null;
            Gltf.Accessor* uvs1 = null;
            Gltf.Accessor* joints0 = null;
            Gltf.Accessor* weights0 = null;
            for (nuint a = 0; a < primitive->AttributesCount; a++)
            {
                Gltf.Attribute* attribute = &primitive->Attributes[a];
                switch (attribute->Type)
                {
                    case Gltf.AttributeType.Position when attribute->Index == 0:
                        positions = attribute->Data;
                        break;
                    case Gltf.AttributeType.Normal when attribute->Index == 0:
                        normals = attribute->Data;
                        break;
                    case Gltf.AttributeType.Tangent when attribute->Index == 0:
                        tangents = attribute->Data;
                        break;
                    case Gltf.AttributeType.Texcoord when attribute->Index == 0:
                        uvs = attribute->Data;
                        break;
                    case Gltf.AttributeType.Texcoord when attribute->Index == 1:
                        uvs1 = attribute->Data;
                        break;
                    case Gltf.AttributeType.Joints when attribute->Index == 0:
                        joints0 = attribute->Data;
                        break;
                    case Gltf.AttributeType.Weights when attribute->Index == 0:
                        weights0 = attribute->Data;
                        break;
                }
            }

            string meshName = (Utf8.FromPointer(mesh->Name) is { Length: > 0 } n ? n : "mesh") + (mesh->PrimitivesCount > 1 ? $"#{primitiveIndex}" : "");
            if (positions == null)
            {
                throw new ContentException($"'{_name}': mesh '{meshName}' has no POSITION attribute.");
            }

            CheckLimits(meshName, positions, primitive);
            int count = checked((int)positions->Count);
            var vertices = new Vertex[count];
            float[] floats = ReadFloats(positions, 3);
            for (int i = 0; i < count; i++)
            {
                vertices[i].Position = new Vector3(floats[i * 3], floats[i * 3 + 1], floats[i * 3 + 2]);
            }

            if (normals != null)
            {
                floats = ReadFloats(normals, 3);
                for (int i = 0; i < count; i++)
                {
                    vertices[i].Normal = new Vector3(floats[i * 3], floats[i * 3 + 1], floats[i * 3 + 2]);
                }
            }

            if (tangents != null)
            {
                floats = ReadFloats(tangents, 4);
                for (int i = 0; i < count; i++)
                {
                    vertices[i].Tangent = new Vector4(floats[i * 4], floats[i * 4 + 1], floats[i * 4 + 2], floats[i * 4 + 3]);
                }
            }

            if (uvs != null)
            {
                floats = ReadFloats(uvs, 2);
                for (int i = 0; i < count; i++)
                {
                    vertices[i].Uv0 = new Vector2(floats[i * 2], floats[i * 2 + 1]);
                }
            }

            // The second set: a file that has none gives a material that asks for it the first (the other choice is every texel at the corner of the image).
            if (uvs1 != null)
            {
                floats = ReadFloats(uvs1, 2);
                for (int i = 0; i < count; i++)
                {
                    vertices[i].Uv1 = new Vector2(floats[i * 2], floats[i * 2 + 1]);
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    vertices[i].Uv1 = vertices[i].Uv0;
                }
            }

            uint[] indices = TriangleIndices(primitive, count);
            int material = primitive->Material != null ? MaterialFor(primitive->Material) : DefaultMaterial();

            SkinVertex[]? skinVertices = ReadSkinVertices(joints0, weights0, count, skin >= 0 ? _jointsOfSkin[skin] : null);
            List<MorphTargetData>? morphTargets = ReadMorphTargets(primitive, count);
            if (morphTargets is not null && !_saidMorphTargets)
            {
                _saidMorphTargets = true;
                Log.Warn(LogCategory, $"'{_name}': mesh '{Clean(meshName)}' has morph targets (blend shapes, as for a face), which are not drawn: the mesh keeps its base shape.");
            }

            float[]? defaultMorphWeights = null;
            if (morphTargets is not null && mesh->WeightsCount > 0 && mesh->Weights != null)
            {
                defaultMorphWeights = new float[checked((int)mesh->WeightsCount)];
                for (int w = 0; w < defaultMorphWeights.Length; w++)
                {
                    defaultMorphWeights[w] = mesh->Weights[w];
                }
            }

            // What a vertex has besides itself (its joints, its morph targets) goes with it through all that follows, by the number it has in the file.
            uint[]? origins = null;
            if (skinVertices is not null || morphTargets is not null)
            {
                origins = new uint[count];
                for (int i = 0; i < count; i++)
                {
                    origins[i] = (uint)i;
                }
            }

            if (normals == null)
            {
                origins = origins is null ? null : indices; // each corner of each triangle is a vertex of its own, in this order
                (vertices, indices) = MeshProcessing.WithFlatNormals(vertices, indices);
            }

            // The tangents a normal map, a clearcoat's normal map or an anisotropic lobe needs, when the file has none: MikkTSpace, which splits the vertices where the tangent space differs.
            if (tangents == null && _materials[material].NeedsTangents)
            {
                if (indices.Length / 3 > MikkTSpace.MaxTriangles)
                {
                    throw new ContentException($"'{_name}': mesh '{meshName}' has {indices.Length / 3} triangles; its tangents are made for at most {MikkTSpace.MaxTriangles}. Split it in the tool that made it.");
                }

                (vertices, indices, origins) = MikkTSpace.Generate(vertices, indices, origins);
            }

            if (_options.OptimizeMeshes)
            {
                (vertices, indices, origins) = MeshProcessing.Optimize(vertices, indices, origins);
            }

            if (origins is not null)
            {
                skinVertices = At(skinVertices, origins);
                morphTargets = morphTargets?.ConvertAll(target => new MorphTargetData(target.Name, At(target.PositionDeltas, origins)!, At(target.NormalDeltas, origins)));
            }

            // The levels of detail, as clusters: level 0 is the mesh itself, its triangles in the clusters' order.
            ClusterHierarchy? clusters = null;
            if (_options.BuildClusters && skinVertices is null)
            {
                (indices, clusters) = ClusterLod.Build(vertices, indices);
            }

            Vector3 min = new(float.MaxValue);
            Vector3 max = new(float.MinValue);
            foreach (Vertex v in vertices)
            {
                min = Vector3.Min(min, v.Position);
                max = Vector3.Max(max, v.Position);
            }

            _meshes.Add(new MeshData(meshName, vertices, indices, material, min, max)
            {
                SkinVertices = skinVertices,
                MorphTargets = morphTargets,
                DefaultMorphWeights = defaultMorphWeights,
                Clusters = clusters,
            });
            return _meshes.Count - 1;
        }

        private static T[]? At<T>(T[]? items, uint[] places) => items is null ? null : Array.ConvertAll(places, place => items[place]);

        private static float[] ReadFloats(Gltf.Accessor* accessor, int components)
        {
            if ((int)CgltfApi.NumComponents(accessor->Type) != components)
            {
                throw new ContentException($"An attribute has {CgltfApi.NumComponents(accessor->Type)} components where {components} are expected.");
            }

            long length = (long)accessor->Count * components;
            if (length > Array.MaxLength)
            {
                throw new ContentException($"An attribute has {accessor->Count} values of {components} numbers, more than can be read.");
            }

            float[] result = new float[length];
            fixed (float* data = result)
            {
                CgltfApi.AccessorUnpackFloats(accessor, data, (nuint)result.Length);
            }

            return result;
        }

        /// <summary>Refuses a mesh that would take the model over <see cref="ContentOptions.MaxVertices"/>, from what the file declares, before a vertex or an index is allocated.</summary>
        private void CheckLimits(string meshName, Gltf.Accessor* positions, Gltf.Primitive* primitive)
        {
            long limit = _options.MaxVertices;
            _vertexTotal += (long)positions->Count;
            long indices = primitive->Indices != null ? (long)primitive->Indices->Count : 0;
            if (_vertexTotal > limit || (limit <= long.MaxValue / 6 && indices > limit * 6))
            {
                throw new ContentException($"'{_name}': mesh '{meshName}' takes the model over {limit} vertices ({_vertexTotal} so far, {indices} indices), more than is read here.");
            }
        }

        private static uint[] TriangleIndices(Gltf.Primitive* primitive, int vertexCount)
        {
            uint[] source;
            if (primitive->Indices != null)
            {
                source = new uint[checked((int)primitive->Indices->Count)];
                fixed (uint* data = source)
                {
                    CgltfApi.AccessorUnpackIndices(primitive->Indices, data, sizeof(uint), (nuint)source.Length);
                }
            }
            else
            {
                source = new uint[vertexCount];
                for (int i = 0; i < source.Length; i++)
                {
                    source[i] = (uint)i;
                }
            }

            foreach (uint index in source)
            {
                if (index >= (uint)vertexCount)
                {
                    throw new ContentException($"A mesh indexes vertex {index} but has only {vertexCount}.");
                }
            }

            switch (primitive->Type)
            {
                case Gltf.PrimitiveType.TriangleStrip:
                {
                    var list = new List<uint>();
                    for (int i = 2; i < source.Length; i++)
                    {
                        // Every second triangle of a strip is wound the other way.
                        if ((i & 1) == 0)
                        {
                            list.AddRange([source[i - 2], source[i - 1], source[i]]);
                        }
                        else
                        {
                            list.AddRange([source[i - 1], source[i - 2], source[i]]);
                        }
                    }

                    return [.. list];
                }

                case Gltf.PrimitiveType.TriangleFan:
                {
                    var list = new List<uint>();
                    for (int i = 2; i < source.Length; i++)
                    {
                        list.AddRange([source[0], source[i - 1], source[i]]);
                    }

                    return [.. list];
                }

                default:
                    return source.Length % 3 == 0 ? source : source[..(source.Length / 3 * 3)];
            }
        }

        private int DefaultMaterial()
        {
            if (_defaultMaterial < 0)
            {
                _materials.Add(new MaterialData { Name = "default" });
                _defaultMaterial = _materials.Count - 1;
            }

            return _defaultMaterial;
        }

        private int MaterialFor(Gltf.Material* material)
        {
            if (_materialByPointer.TryGetValue((nint)material, out int known))
            {
                return known;
            }

            Gltf.PbrMetallicRoughness* pbr = &material->PbrMetallicRoughness;
            bool metallicRoughness = material->HasPbrMetallicRoughness != 0;
            float strength = material->HasEmissiveStrength != 0 ? material->EmissiveStrength.EmissiveStrength_ : 1f;
            var data = new MaterialData
            {
                Name = Utf8.FromPointer(material->Name) ?? "",
                BaseColorFactor = metallicRoughness ? new Vector4(pbr->BaseColorFactor[0], pbr->BaseColorFactor[1], pbr->BaseColorFactor[2], pbr->BaseColorFactor[3]) : Vector4.One,
                BaseColorTexture = metallicRoughness ? TextureFor(&pbr->BaseColorTexture, srgb: true) : null,
                MetallicFactor = metallicRoughness ? pbr->MetallicFactor : 1f,
                RoughnessFactor = metallicRoughness ? pbr->RoughnessFactor : 1f,
                MetallicRoughnessTexture = metallicRoughness ? TextureFor(&pbr->MetallicRoughnessTexture, srgb: false) : null,
                NormalTexture = TextureFor(&material->NormalTexture, srgb: false),
                NormalScale = material->NormalTexture.Texture != null ? material->NormalTexture.Scale : 1f,
                OcclusionTexture = TextureFor(&material->OcclusionTexture, srgb: false),
                OcclusionStrength = material->OcclusionTexture.Texture != null ? material->OcclusionTexture.Scale : 1f,
                EmissiveFactor = new Vector3(material->EmissiveFactor[0], material->EmissiveFactor[1], material->EmissiveFactor[2]) * strength,
                EmissiveTexture = TextureFor(&material->EmissiveTexture, srgb: true),
                AlphaMode = material->AlphaMode switch { Gltf.AlphaMode.Mask => AlphaMode.Mask, Gltf.AlphaMode.Blend => AlphaMode.Blend, _ => AlphaMode.Opaque },
                AlphaCutoff = material->AlphaCutoff,
                DoubleSided = material->DoubleSided != 0,
                Unlit = material->Unlit != 0,
            };

            data = WithExtensions(data, material);
            _materials.Add(data);
            _materialByPointer[(nint)material] = _materials.Count - 1;
            return _materials.Count - 1;
        }

        /// <summary>The notes already made, so that each kind of out-of-range value is told once for the file.</summary>
        private readonly HashSet<string> _noted = [];

        /// <summary>
        /// <paramref name="value"/> kept within <paramref name="low"/> and <paramref name="high"/>; a value that is not a number becomes <paramref name="fallback"/>. A value that had to be changed is told once
        /// for the file, by <paramref name="what"/>.
        /// </summary>
        private float Limited(float value, float low, float high, float fallback, string what)
        {
            float limited = float.IsFinite(value) ? Math.Clamp(value, low, high) : fallback;
            if (limited != value && _noted.Add(what))
            {
                Log.Warn(LogCategory, $"'{_name}': {what} is {(float.IsFinite(value) ? value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "not a number")}, outside {low} to {high}; it is kept in that range.");
            }

            return limited;
        }

        private Vector3 LimitedColor(float* values, float high, string what) =>
            new(Limited(values[0], 0f, high, 0f, what), Limited(values[1], 0f, high, 0f, what), Limited(values[2], 0f, high, 0f, what));

        /// <summary>
        /// The material with the layers of the extensions it has: clearcoat, sheen, specular, index of refraction and anisotropy (glTF's <c>KHR_materials_*</c>), their values kept within the ranges
        /// the extensions give: a weight or roughness from 0 to 1, a colour from 0 up, an index of refraction of 1 or more (or exactly 0).
        /// </summary>
        private MaterialData WithExtensions(MaterialData data, Gltf.Material* material)
        {
            TextureRef? clearcoatTexture = null;
            TextureRef? clearcoatRoughnessTexture = null;
            TextureRef? clearcoatNormalTexture = null;
            float clearcoat = 0f;
            float clearcoatRoughness = 0f;
            float clearcoatNormalScale = 1f;
            if (material->HasClearcoat != 0)
            {
                Gltf.Clearcoat* coat = &material->Clearcoat;
                clearcoat = Limited(coat->ClearcoatFactor, 0f, 1f, 0f, "a clearcoat factor");
                clearcoatRoughness = Limited(coat->ClearcoatRoughnessFactor, 0f, 1f, 0f, "a clearcoat roughness");
                if (clearcoat > 0f)
                {
                    clearcoatTexture = TextureFor(&coat->ClearcoatTexture, srgb: false);
                    clearcoatRoughnessTexture = TextureFor(&coat->ClearcoatRoughnessTexture, srgb: false);
                    clearcoatNormalTexture = TextureFor(&coat->ClearcoatNormalTexture, srgb: false);
                    clearcoatNormalScale = coat->ClearcoatNormalTexture.Texture != null ? Limited(coat->ClearcoatNormalTexture.Scale, -Models.WmdlFile.MaxNormalScale, Models.WmdlFile.MaxNormalScale, 1f, "a clearcoat normal scale") : 1f;
                }
            }

            Vector3 sheenColor = Vector3.Zero;
            float sheenRoughness = 0f;
            TextureRef? sheenColorTexture = null;
            TextureRef? sheenRoughnessTexture = null;
            if (material->HasSheen != 0)
            {
                Gltf.Sheen* sheen = &material->Sheen;
                sheenColor = LimitedColor(sheen->SheenColorFactor, 1f, "a sheen color");
                sheenRoughness = Limited(sheen->SheenRoughnessFactor, 0f, 1f, 0f, "a sheen roughness");
                if (sheenColor.X > 0f || sheenColor.Y > 0f || sheenColor.Z > 0f)
                {
                    sheenColorTexture = TextureFor(&sheen->SheenColorTexture, srgb: true);
                    sheenRoughnessTexture = TextureFor(&sheen->SheenRoughnessTexture, srgb: false);
                }
            }

            float specular = 1f;
            Vector3 specularColor = Vector3.One;
            TextureRef? specularTexture = null;
            TextureRef? specularColorTexture = null;
            if (material->HasSpecular != 0)
            {
                Gltf.Specular* spec = &material->Specular;
                specular = Limited(spec->SpecularFactor, 0f, 1f, 1f, "a specular factor");
                specularColor = LimitedColor(spec->SpecularColorFactor, Models.WmdlFile.MaxSpecularColor, "a specular color");
                specularTexture = TextureFor(&spec->SpecularTexture, srgb: false);
                specularColorTexture = TextureFor(&spec->SpecularColorTexture, srgb: true);
            }

            // An ior of exactly 0 is KHR_materials_ior's special value (the specular-glossiness compatibility mode: the Fresnel term is 1); any other must be 1 or more.
            float ior = material->HasIor != 0 ? (material->Ior.Ior_ == 0f ? 0f : Limited(material->Ior.Ior_, 1f, Models.WmdlFile.MaxIor, MaterialData.DefaultIor, "an index of refraction")) : MaterialData.DefaultIor;

            float strength = 0f;
            float rotation = 0f;
            TextureRef? anisotropyTexture = null;
            if (material->HasAnisotropy != 0)
            {
                Gltf.Anisotropy* anisotropy = &material->Anisotropy;
                strength = Limited(anisotropy->AnisotropyStrength, 0f, 1f, 0f, "an anisotropy strength");
                rotation = float.IsFinite(anisotropy->AnisotropyRotation) ? anisotropy->AnisotropyRotation % (2f * MathF.PI) : 0f;
                if (strength > 0f)
                {
                    anisotropyTexture = TextureFor(&anisotropy->AnisotropyTexture, srgb: false);
                }
            }

            return new MaterialData
            {
                Name = data.Name,
                BaseColorFactor = data.BaseColorFactor,
                BaseColorTexture = data.BaseColorTexture,
                MetallicFactor = data.MetallicFactor,
                RoughnessFactor = data.RoughnessFactor,
                MetallicRoughnessTexture = data.MetallicRoughnessTexture,
                NormalTexture = data.NormalTexture,
                NormalScale = data.NormalScale,
                OcclusionTexture = data.OcclusionTexture,
                OcclusionStrength = data.OcclusionStrength,
                EmissiveFactor = data.EmissiveFactor,
                EmissiveTexture = data.EmissiveTexture,
                AlphaMode = data.AlphaMode,
                AlphaCutoff = data.AlphaCutoff,
                DoubleSided = data.DoubleSided,
                Unlit = data.Unlit,
                ClearcoatFactor = clearcoat,
                ClearcoatTexture = clearcoatTexture,
                ClearcoatRoughnessFactor = clearcoatRoughness,
                ClearcoatRoughnessTexture = clearcoatRoughnessTexture,
                ClearcoatNormalTexture = clearcoatNormalTexture,
                ClearcoatNormalScale = clearcoatNormalScale,
                SheenColorFactor = sheenColor,
                SheenColorTexture = sheenColorTexture,
                SheenRoughnessFactor = sheenRoughness,
                SheenRoughnessTexture = sheenRoughnessTexture,
                SpecularFactor = specular,
                SpecularTexture = specularTexture,
                SpecularColorFactor = specularColor,
                SpecularColorTexture = specularColorTexture,
                Ior = ior,
                AnisotropyStrength = strength,
                AnisotropyRotation = rotation,
                AnisotropyTexture = anisotropyTexture,
            };
        }

        private TextureRef? TextureFor(Gltf.TextureView* view, bool srgb)
        {
            if (view->Texture == null)
            {
                return null;
            }

            Gltf.Texture* texture = view->Texture;
            Gltf.Image* image = texture->HasBasisu != 0 && texture->BasisuImage != null ? texture->BasisuImage : texture->Image;
            if (image == null)
            {
                Log.Warn(LogCategory, $"'{_name}': a texture has no image I can read (WebP is not supported).");
                return null;
            }

            var key = ((nint)image, (nint)texture->Sampler, srgb);
            if (!_textureByKey.TryGetValue(key, out int index))
            {
                _textures.Add(_options.DeferTextures ? DeferTexture(texture, image, srgb) : DecodeTexture(texture, image, srgb));
                index = _textures.Count - 1;
                _textureByKey[key] = index;
            }

            Vector2 offset = Vector2.Zero;
            Vector2 scale = Vector2.One;
            float rotation = 0f;
            int texCoord = view->Texcoord;
            if (view->HasTransform != 0)
            {
                offset = new Vector2(view->Transform.Offset[0], view->Transform.Offset[1]);
                scale = new Vector2(view->Transform.Scale[0], view->Transform.Scale[1]);
                rotation = view->Transform.Rotation;
                texCoord = view->Transform.HasTexcoord != 0 ? view->Transform.Texcoord : texCoord;
            }

            if (texCoord is < 0 or > 1)
            {
                if (_noted.Add("texcoord"))
                {
                    Log.Warn(LogCategory, $"'{_name}': a texture uses TEXCOORD_{texCoord}; only TEXCOORD_0 and TEXCOORD_1 are read, and it reads TEXCOORD_0.");
                }

                texCoord = 0;
            }

            return new TextureRef(index, texCoord, offset, scale, rotation);
        }

        private string ImageName(Gltf.Image* image) =>
            Utf8.FromPointer(image->Name) is { Length: > 0 } n ? n : Utf8.FromPointer(image->Uri) is { Length: > 0 } uri && !uri.StartsWith("data:", StringComparison.Ordinal) ? Uri.UnescapeDataString(uri) : $"image{image - _data->Images}";

        /// <summary>A texture with no pixels, and the image kept to be read later (<see cref="ContentOptions.DeferTextures"/>): a file is read when it is asked for, and an image inside the glTF is copied now (the glTF's memory is gone by then).</summary>
        private TextureData DeferTexture(Gltf.Texture* texture, Gltf.Image* image, bool srgb)
        {
            string name = ImageName(image);
            SamplerData sampler = SamplerFor(texture->Sampler);
            Func<byte[]> read;
            if (image->BufferView != null || (Utf8.FromPointer(image->Uri) ?? "").StartsWith("data:", StringComparison.Ordinal))
            {
                byte[] file = ImageBytes(name, image);
                read = () => file;
            }
            else
            {
                string uri = Utf8.FromPointer(image->Uri) ?? throw new ContentException($"'{_name}': image '{name}' has neither a URI nor a buffer view.");
                string path = Resolve(Uri.UnescapeDataString(uri));
                Func<string, byte[]> reader = _options.ReadFile ?? File.ReadAllBytes;
                read = () =>
                {
                    try
                    {
                        return reader(path);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        throw new ContentException($"'{_name}': cannot read image '{path}': {e.Message}", e);
                    }
                };
            }

            _deferred.Add(new DeferredTexture(name, srgb, sampler, read));
            return new TextureData(name, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, 0, 0, [], srgb, sampler);
        }

        private TextureData DecodeTexture(Gltf.Texture* texture, Gltf.Image* image, bool srgb)
        {
            string name = ImageName(image);
            SamplerData sampler = SamplerFor(texture->Sampler);
            byte[] file = ImageBytes(name, image);
            if (Textures.TextureLoader.TryReadSize(file, out int width, out int height) && (long)width * height > _options.MaxImagePixels)
            {
                throw new ContentException($"'{_name}': image '{name}' is {width}x{height} pixels, more than is read here.");
            }

            return Ktx2Loader.IsKtx2(file)
                ? Ktx2Loader.Load(name, file, srgb, _options.TextureCaps, sampler)
                : ImageDecoder.Decode(name, file, srgb, sampler, _options.GenerateMips, _options.MaxTextureSize, _options.MaxImagePixels);
        }

        private static SamplerData SamplerFor(Gltf.Sampler* sampler)
        {
            if (sampler == null)
            {
                return SamplerData.Default;
            }

            static TextureWrap Wrap(Gltf.WrapMode mode) => mode switch
            {
                Gltf.WrapMode.ClampToEdge => TextureWrap.ClampToEdge,
                Gltf.WrapMode.MirroredRepeat => TextureWrap.MirroredRepeat,
                _ => TextureWrap.Repeat,
            };

            bool nearest = sampler->MagFilter == Gltf.FilterType.Nearest;
            bool mipmaps = sampler->MinFilter is Gltf.FilterType.Undefined or Gltf.FilterType.NearestMipmapNearest or Gltf.FilterType.LinearMipmapNearest
                or Gltf.FilterType.NearestMipmapLinear or Gltf.FilterType.LinearMipmapLinear;
            return new SamplerData(nearest ? TextureFilter.Nearest : TextureFilter.Linear, mipmaps, Wrap(sampler->WrapS), Wrap(sampler->WrapT));
        }

        private byte[] ImageBytes(string name, Gltf.Image* image)
        {
            if (image->BufferView != null)
            {
                byte* data = CgltfApi.BufferViewData(image->BufferView);
                if (data == null)
                {
                    throw new ContentException($"'{_name}': image '{name}' is in a buffer that has no data.");
                }

                return new ReadOnlySpan<byte>(data, checked((int)image->BufferView->Size)).ToArray();
            }

            string uri = Utf8.FromPointer(image->Uri) ?? throw new ContentException($"'{_name}': image '{name}' has neither a URI nor a buffer view.");
            if (uri.StartsWith("data:", StringComparison.Ordinal))
            {
                int comma = uri.IndexOf(',', StringComparison.Ordinal);
                if (comma < 0 || !uri[..comma].EndsWith(";base64", StringComparison.Ordinal))
                {
                    throw new ContentException($"'{_name}': image '{name}' has a data URI that is not base64.");
                }

                try
                {
                    return Convert.FromBase64String(uri[(comma + 1)..]);
                }
                catch (FormatException e)
                {
                    throw new ContentException($"'{_name}': image '{name}' has base64 data that is not valid.", e);
                }
            }

            string path = Resolve(Uri.UnescapeDataString(uri));
            try
            {
                return (_options.ReadFile ?? File.ReadAllBytes)(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new ContentException($"'{_name}': cannot read image '{path}': {e.Message}", e);
            }
        }

        private ModelData Finish()
        {
            Vector3 min = new(float.MaxValue);
            Vector3 max = new(float.MinValue);
            foreach (MeshInstance instance in _instances)
            {
                MeshData mesh = _meshes[instance.Mesh];
                for (int corner = 0; corner < 8; corner++)
                {
                    var point = new Vector3((corner & 1) != 0 ? mesh.BoundsMax.X : mesh.BoundsMin.X, (corner & 2) != 0 ? mesh.BoundsMax.Y : mesh.BoundsMin.Y, (corner & 4) != 0 ? mesh.BoundsMax.Z : mesh.BoundsMin.Z);
                    Vector3 world = Vector3.Transform(point, instance.World);
                    min = Vector3.Min(min, world);
                    max = Vector3.Max(max, world);
                }
            }

            if (_instances.Count == 0)
            {
                min = max = Vector3.Zero;
            }

            return new ModelData
            {
                Name = _name,
                Meshes = _meshes,
                Instances = _instances,
                Materials = _materials,
                Textures = _textures,
                DeferredTextures = _deferred,
                Lights = _lights,
                BoundsMin = min,
                BoundsMax = max,
                Skins = _skins,
                Animations = _animations,
                Nodes = _nodes,
            };
        }

        /// <summary>
        /// The skeleton: the joints of every skin of the file, each once. A file often has a skin for each mesh of one character (the body, the clothes), and the renderer has one pose for a model; so what the file has as several
        /// skins is one, and the vertices of each mesh name its joints (<see cref="JointsOf"/>). A joint that two skins bind in different ways has a second joint at its place, which moves with it.
        /// </summary>
        private void LoadSkins()
        {
            var nodes = new List<nint>();
            var binds = new List<Matrix4x4>();
            var placesOf = new Dictionary<nint, List<(Matrix4x4 Bind, int Place)>>();
            var skinPlaces = new List<int[]>();
            var again = new List<(int Joint, Matrix4x4 Bind)>();
            for (nuint s = 0; s < _data->SkinsCount; s++)
            {
                Gltf.Skin* skin = &_data->Skins[s];
                float[]? ibmFloats = skin->InverseBindMatrices != null ? ReadFloats(skin->InverseBindMatrices, 16) : null;
                var places = new int[checked((int)skin->JointsCount)];
                for (int j = 0; j < places.Length; j++)
                {
                    nint node = (nint)skin->Joints[j];
                    if (node == 0)
                    {
                        throw new ContentException($"'{_name}': skin '{Utf8.FromPointer(skin->Name) ?? $"skin_{s}"}' has a null joint at index {j}.");
                    }

                    Matrix4x4 bind = ibmFloats is not null && (j * 16) + 15 < ibmFloats.Length ? MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(ibmFloats.AsSpan(j * 16, 16))) : Matrix4x4.Identity;
                    if (_nodeToJointIndex.TryAdd(node, nodes.Count))
                    {
                        placesOf[node] = [(bind, nodes.Count)];
                        nodes.Add(node);
                        binds.Add(bind);
                    }

                    List<(Matrix4x4 Bind, int Place)> known = placesOf[node];
                    int same = known.FindIndex(k => AreSame(k.Bind, bind));
                    if (same < 0)
                    {
                        // One that is bound in another way comes after all the joints: its place is counted from the end here.
                        same = known.Count;
                        again.Add((_nodeToJointIndex[node], bind));
                        known.Add((bind, -again.Count));
                    }

                    places[j] = known[same].Place;
                }

                skinPlaces.Add(places);
                _skinByPointer[(nint)skin] = (int)s;
            }

            if (nodes.Count + again.Count > Models.WmdlFile.MaxJoints)
            {
                throw new ContentException($"'{_name}' has {nodes.Count + again.Count} joints, and the most is {Models.WmdlFile.MaxJoints}.");
            }

            if (skinPlaces.Count == 0)
            {
                return;
            }

            var joints = new SkeletonJoint[nodes.Count + again.Count];
            for (int j = 0; j < nodes.Count; j++)
            {
                joints[j] = Joint((Gltf.Node*)nodes[j], j, binds[j]);
            }

            for (int j = 0; j < again.Count; j++)
            {
                joints[nodes.Count + j] = new SkeletonJoint(joints[again[j].Joint].Name, again[j].Joint, again[j].Bind, Vector3.Zero, Quaternion.Identity, Vector3.One);
            }

            foreach (int[] places in skinPlaces)
            {
                _jointsOfSkin.Add(Array.ConvertAll(places, place => (ushort)(place >= 0 ? place : nodes.Count - place - 1)));
            }

            _skins.Add(new SkinData(Utf8.FromPointer(_data->Skins[0].Name) ?? "skin_0", joints) { MeshToModel = MeshToModel(nodes, joints) });
        }

        // An exporter computes the matrix of each skin anew: the last digits differ.
        private static bool AreSame(Matrix4x4 a, Matrix4x4 b)
        {
            for (int row = 0; row < 4; row++)
            {
                Vector4 difference = Vector4.Abs(a.GetRow(row) - b.GetRow(row));
                Vector4 allowed = Vector4.Max(Vector4.One, Vector4.Abs(a.GetRow(row))) * 1e-5f;
                if (Vector4.Max(difference, allowed) != allowed)
                {
                    return false;
                }
            }

            return true;
        }

        private SkeletonJoint Joint(Gltf.Node* node, int index, Matrix4x4 bind)
        {
            // Up to the next joint: what is between them is not part of the skeleton, but it places it.
            int parentIndex = -1;
            Matrix4x4 between = Matrix4x4.Identity;
            for (Gltf.Node* up = node->Parent; up != null; up = up->Parent)
            {
                if (_nodeToJointIndex.TryGetValue((nint)up, out int found))
                {
                    parentIndex = found;
                    break;
                }

                between *= LocalMatrix(up);
                _aboveJoints.Add((nint)up);
            }

            Vector3 t = Vector3.Zero;
            Quaternion r = Quaternion.Identity;
            Vector3 sc = Vector3.One;
            if (node->HasMatrix != 0)
            {
                var m = new Matrix4x4(
                    node->Matrix[0], node->Matrix[1], node->Matrix[2], node->Matrix[3],
                    node->Matrix[4], node->Matrix[5], node->Matrix[6], node->Matrix[7],
                    node->Matrix[8], node->Matrix[9], node->Matrix[10], node->Matrix[11],
                    node->Matrix[12], node->Matrix[13], node->Matrix[14], node->Matrix[15]);
                Matrix4x4.Decompose(m, out sc, out r, out t);
            }
            else
            {
                if (node->HasTranslation != 0)
                {
                    t = new Vector3(node->Translation[0], node->Translation[1], node->Translation[2]);
                }

                if (node->HasRotation != 0)
                {
                    r = new Quaternion(node->Rotation[0], node->Rotation[1], node->Rotation[2], node->Rotation[3]);
                }

                if (node->HasScale != 0)
                {
                    sc = new Vector3(node->Scale[0], node->Scale[1], node->Scale[2]);
                }
            }

            return new SkeletonJoint(Utf8.FromPointer(node->Name) ?? $"joint_{index}", parentIndex, bind, t, r, sc) { ParentTransform = between };
        }

        // Where the skeleton at rest puts the mesh, by its topmost joint.
        private static Matrix4x4 MeshToModel(List<nint> nodes, SkeletonJoint[] joints)
        {
            int root = Array.FindIndex(joints, joint => joint.ParentIndex < 0);
            if (root < 0)
            {
                return Matrix4x4.Identity;
            }

            Matrix4x4 rest = joints[root].InverseBindMatrix * WorldMatrix((Gltf.Node*)nodes[root]);
            return Matrix4x4.Decompose(rest, out Vector3 scale, out _, out Vector3 at) && float.IsFinite(at.LengthSquared()) && MathF.Abs(scale.X * scale.Y * scale.Z) > 0 ? rest : Matrix4x4.Identity;
        }

        private static SkinVertex[]? ReadSkinVertices(Gltf.Accessor* joints0, Gltf.Accessor* weights0, int count, ushort[]? joints)
        {
            if (joints0 == null || weights0 == null)
            {
                return null;
            }

            if (joints0->Count < (nuint)count || weights0->Count < (nuint)count)
            {
                throw new ContentException("Skinning attribute accessor has fewer elements than POSITION.");
            }

            uint[] jRaw = new uint[count * 4];
            fixed (uint* jp = jRaw)
            {
                for (int i = 0; i < count; i++)
                {
                    _ = CgltfApi.AccessorReadUint(joints0, (nuint)i, jp + (i * 4), 4);
                }
            }

            float[] wRaw = ReadFloats(weights0, 4);
            var result = new SkinVertex[count];
            for (int i = 0; i < count; i++)
            {
                int o = i * 4;
                float w0 = MathF.Max(0f, wRaw[o + 0]);
                float w1 = MathF.Max(0f, wRaw[o + 1]);
                float w2 = MathF.Max(0f, wRaw[o + 2]);
                float w3 = MathF.Max(0f, wRaw[o + 3]);
                float sum = w0 + w1 + w2 + w3;
                Vector4 w = sum > 1e-6f ? new Vector4(w0, w1, w2, w3) / sum : new Vector4(1f, 0f, 0f, 0f);
                result[i] = new SkinVertex(
                    JointAt(jRaw[o + 0]),
                    JointAt(jRaw[o + 1]),
                    JointAt(jRaw[o + 2]),
                    JointAt(jRaw[o + 3]),
                    w);
            }

            return result;

            // A joint past the end of the skin is its last one, as in the shader.
            ushort JointAt(uint index) => joints is { Length: > 0 } ? joints[Math.Min(index, (uint)joints.Length - 1)] : (ushort)Math.Min(index, ushort.MaxValue);
        }

        private static List<MorphTargetData>? ReadMorphTargets(Gltf.Primitive* primitive, int count)
        {
            if (primitive->TargetsCount == 0 || primitive->Targets == null)
            {
                return null;
            }

            var targets = new List<MorphTargetData>(checked((int)primitive->TargetsCount));
            for (nuint t = 0; t < primitive->TargetsCount; t++)
            {
                Gltf.MorphTarget* target = &primitive->Targets[t];
                Gltf.Accessor* posAcc = null;
                Gltf.Accessor* nrmAcc = null;
                for (nuint a = 0; a < target->AttributesCount; a++)
                {
                    Gltf.Attribute* attr = &target->Attributes[a];
                    if (attr->Type == Gltf.AttributeType.Position)
                    {
                        posAcc = attr->Data;
                    }
                    else if (attr->Type == Gltf.AttributeType.Normal)
                    {
                        nrmAcc = attr->Data;
                    }
                }

                if (posAcc != null && posAcc->Count < (nuint)count)
            {
                throw new ContentException("Morph target POSITION accessor has fewer elements than base POSITION.");
            }

            if (nrmAcc != null && nrmAcc->Count < (nuint)count)
            {
                throw new ContentException("Morph target NORMAL accessor has fewer elements than base POSITION.");
            }

            var pos = new Vector3[count];
                if (posAcc != null)
                {
                    float[] pf = ReadFloats(posAcc, 3);
                    for (int i = 0; i < count; i++)
                    {
                        pos[i] = new Vector3(pf[i * 3], pf[i * 3 + 1], pf[i * 3 + 2]);
                    }
                }

                Vector3[]? nrm = null;
                if (nrmAcc != null)
                {
                    nrm = new Vector3[count];
                    float[] nf = ReadFloats(nrmAcc, 3);
                    for (int i = 0; i < count; i++)
                    {
                        nrm[i] = new Vector3(nf[i * 3], nf[i * 3 + 1], nf[i * 3 + 2]);
                    }
                }

                targets.Add(new MorphTargetData($"target_{t}", pos, nrm));
            }

            return targets;
        }

        // Whether the keyframes are not all the same value.
        private static bool Moves(float[] values, int keys, AnimationInterpolation interpolation)
        {
            int stride = values.Length / Math.Max(keys, 1);
            int first = interpolation == AnimationInterpolation.CubicSpline ? stride / 3 : 0;
            int count = interpolation == AnimationInterpolation.CubicSpline ? stride / 3 : stride;
            for (int key = 1; key < keys; key++)
            {
                for (int c = first; c < first + count; c++)
                {
                    if (MathF.Abs(values[(key * stride) + c] - values[c]) > 1e-5f)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private void LoadAnimations()
        {
            for (nuint a = 0; a < _data->AnimationsCount; a++)
            {
                Gltf.Animation* anim = &_data->Animations[a];
                string clipName = Utf8.FromPointer(anim->Name) ?? $"anim_{a}";
                var channels = new List<AnimationChannelData>(checked((int)anim->ChannelsCount));
                float duration = 0f;

                for (nuint c = 0; c < anim->ChannelsCount; c++)
                {
                    Gltf.AnimationChannel* ch = &anim->Channels[c];
                    if (ch->Sampler == null || ch->Sampler->Input == null || ch->Sampler->Output == null || ch->TargetNode == null)
                    {
                        continue;
                    }

                    AnimationTargetPath? path = ch->TargetPath switch
                    {
                        Gltf.AnimationPathType.Translation => AnimationTargetPath.Translation,
                        Gltf.AnimationPathType.Rotation => AnimationTargetPath.Rotation,
                        Gltf.AnimationPathType.Scale => AnimationTargetPath.Scale,
                        Gltf.AnimationPathType.Weights => AnimationTargetPath.Weights,
                        _ => null,
                    };
                    if (path is null)
                    {
                        continue;
                    }

                    AnimationInterpolation interp = ch->Sampler->Interpolation switch
                    {
                        Gltf.InterpolationType.Step => AnimationInterpolation.Step,
                        Gltf.InterpolationType.CubicSpline => AnimationInterpolation.CubicSpline,
                        _ => AnimationInterpolation.Linear,
                    };

                    float[] times = ReadFloats(ch->Sampler->Input, 1);
                    if (times.Length == 0)
                    {
                        continue;
                    }

                    duration = MathF.Max(duration, times[^1]);

                    int components = path.Value switch
                    {
                        AnimationTargetPath.Rotation => 4,
                        AnimationTargetPath.Weights => ch->TargetNode->Mesh != null && ch->TargetNode->Mesh->WeightsCount > 0
                            ? checked((int)ch->TargetNode->Mesh->WeightsCount)
                            : Math.Max(1, checked((int)ch->Sampler->Output->Count) / (times.Length * (interp == AnimationInterpolation.CubicSpline ? 3 : 1))),
                        _ => 3,
                    };

                    int scalarComponents = (int)CgltfApi.NumComponents(ch->Sampler->Output->Type);
                    float[] values = ReadFloats(ch->Sampler->Output, scalarComponents);
                    int targetIndex = _nodeToJointIndex.TryGetValue((nint)ch->TargetNode, out int ji) ? ji : -1;
                    string targetName = Utf8.FromPointer(ch->TargetNode->Name) ?? "";
                    if (targetIndex < 0 && path != AnimationTargetPath.Weights && _aboveJoints.Contains((nint)ch->TargetNode) && Moves(values, times.Length, interp))
                    {
                        Log.Warn("Content", $"'{_name}': animation '{clipName}' moves the node '{targetName}', which the skeleton is on and which is not a joint of it: that movement is left out. Animate the root joint, or make the node a joint.");
                    }

                    channels.Add(new AnimationChannelData(targetIndex, targetName, path.Value, interp, times, values, components));
                }

                _animations.Add(new AnimationClipData(clipName, duration, channels));
            }
        }
    }
}
