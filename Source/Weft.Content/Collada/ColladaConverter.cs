using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Xml.Linq;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using static Weft.Content.ColladaDocument;

namespace Weft.Content;

/// <summary>
/// Converts a COLLADA file (<c>.dae</c>) in memory into the bytes of a glTF 2.0 binary, so <see cref="GltfLoader"/> reads every model format through one path. Units and the up axis are applied to what is in the file
/// (vertices, transforms, bind matrices), so the result is in metres with Y up with no node that turns it. Only the file itself is read; the pictures its materials name are looked for as those of an FBX file are, never
/// outside the model's folder. It is all managed code: a damaged or hostile file, such as one of a mod, can be refused but cannot corrupt memory.
/// </summary>
internal static class ColladaConverter
{
    /// <summary>For the keys of imported models: raise it when a change here makes another model of the same file.</summary>
    public const string Reader = "collada 1";

    private const string LogCategory = "Content";

    /// <summary>The <c>.glb</c> of a COLLADA file, for <see cref="GltfLoader.Load(ReadOnlySpan{byte}, string, ContentOptions?, string)"/>.</summary>
    /// <exception cref="ContentException">It is not a COLLADA file this reads, or is over a limit.</exception>
    public static byte[] ToGlb(byte[] bytes, string baseDirectory, string fileName, ContentOptions options)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(baseDirectory);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(options);
        Func<string, byte[]>? read = options.ReadFile ?? (baseDirectory.Length > 0 ? File.ReadAllBytes : null);
        string stem = Path.GetFileNameWithoutExtension(fileName);
        return Refusing(fileName, () => new Conversion(
            ColladaDocument.Parse(bytes, fileName),
            options.MaxVertices,
            raw => FbxConverter.FindPicture(raw, "a material", fileName, baseDirectory, stem, read) is { } found ? FbxConverter.EscapeRelativeUri(found) : null).Run());
    }

    /// <summary>The paths of pictures that the file names, as it has them. Used by the editor's drop planner to bring along the textures beside a dropped <c>.dae</c>. Empty for a file that cannot be read.</summary>
    public static IReadOnlyList<string> ReferencedTextures(byte[] bytes, string fileName)
    {
        try
        {
            return Refusing(fileName, () => ColladaMaterial.ImagePaths(ColladaDocument.Parse(bytes, fileName)).ToArray());
        }
        catch (ContentException)
        {
            return []; // the import says what is wrong with it
        }
    }

    // Whatever a damaged file leads to here is an exception of this code, which says no more than that the file is damaged.
    private static T Refusing<T>(string fileName, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception e) when (e is ArgumentException or ArithmeticException or IndexOutOfRangeException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new ContentException($"'{fileName}' is not a readable COLLADA file: {e.Message}", e);
        }
    }

    private sealed class Conversion(ColladaDocument file, long maxVertices, Func<string, string?> picture)
    {
        private const int MaxKeys = 2_000_000;

        /// <summary>The nodes made to hold the meshes that are not their node's own.</summary>
        private const int MaxMeshNodes = 65536;

        private const int MaxChannelsOfNode = 256;

        // What a thing costs that is written into the glTF whatever it holds: a primitive, an animated node.
        private const int PrimitiveWork = 64;
        private const int AnimatedNodeWork = 64;

        private readonly GlbWriter _glb = new();
        private readonly List<ColladaMaterial> _materials = [];
        private readonly Dictionary<XElement, int> _materialIndices = [];
        private readonly List<string> _images = [];
        private readonly Dictionary<string, int> _imageIndices = new(StringComparer.Ordinal);
        private readonly List<Primitive[]> _meshes = [];
        private readonly Dictionary<string, int> _meshIndices = new(StringComparer.Ordinal);
        private readonly Dictionary<XElement, ColladaGeometry?> _geometries = [];
        private readonly Dictionary<XElement, ColladaSkin> _skins = [];
        private readonly Dictionary<XElement, (int Mesh, int? Skin)?> _instances = [];
        private readonly Dictionary<XElement, ColladaMaterial> _effects = [];
        private readonly Dictionary<string, int> _jointSets = new(StringComparer.Ordinal);
        private readonly Dictionary<XElement, ColladaNode> _nodesByElement = [];
        private JointNames? _sceneNames;
        private readonly List<(int[] Joints, int Matrices)> _gltfSkins = [];
        private readonly List<(string Name, int Mesh, int? Skin)> _extraNodes = [];
        private long _vertices;

        // From the file's axes and units to the engine's: metres, Y up.
        private Matrix4x4 _change = Matrix4x4.Identity;
        private Matrix4x4 _back = Matrix4x4.Identity;
        private Matrix4x4 _turn = Matrix4x4.Identity;

        private ColladaScene _scene = null!;

        private readonly record struct Motion(ColladaChannel Channel, int Transform, int Component);

        private sealed record Primitive(int Positions, int Normals, int? Uv0, int? Uv1, int? Joints, int? Weights, int Indices, int? Material);

        public byte[] Run()
        {
            ReadAsset();
            _scene = ColladaScene.Read(file);

            foreach (ColladaNode node in _scene.Nodes)
            {
                _nodesByElement.TryAdd(node.Element, node);
            }

            var nodeMeshes = new (int? Mesh, List<int> Extra)[_scene.Nodes.Count];
            foreach (ColladaNode node in _scene.Nodes)
            {
                nodeMeshes[node.Index] = Instances(node);
            }

            List<(string Name, List<(int Node, string Path, int Input, int Output, bool Step)> Channels)> animations = Animations();
            if (_vertices == 0 && animations.Count == 0 && _scene.Nodes.Count == 0)
            {
                throw file.Damaged("there is nothing in its scene.");
            }

            var json = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(json))
            {
                Write(writer, nodeMeshes, animations);
            }

            return _glb.Finish(json);
        }

        private void ReadAsset()
        {
            XElement? asset = Child(file.Root, "asset");
            float metres = float.TryParse(Child(asset, "unit")?.Attribute("meter")?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float m)
                && float.IsFinite(m) && m > 0f ? m : 1f;
            Matrix4x4 axes = Child(asset, "up_axis")?.Value.Trim() switch
            {
                "Z_UP" => new Matrix4x4(1f, 0f, 0f, 0f, 0f, 0f, -1f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, 1f),
                "X_UP" => new Matrix4x4(0f, 1f, 0f, 0f, -1f, 0f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f),
                _ => Matrix4x4.Identity,
            };
            _turn = axes;
            _change = axes * Matrix4x4.CreateScale(metres);
            _back = Matrix4x4.CreateScale(1f / metres) * Matrix4x4.Transpose(axes);
        }

        private Matrix4x4 Converted(Matrix4x4 local) => _back * local * _change;

        // ---- Meshes -------------------------------------------------------------------------------------------------------------

        // The mesh of a node's one geometry is the node's own; skinned meshes and further ones are nodes below it.
        private (int? Mesh, List<int> Extra) Instances(ColladaNode node)
        {
            int? own = null;
            var extra = new List<int>();
            bool single = node.Instances.Count == 1;
            foreach (XElement instance in node.Instances)
            {
                if (!_instances.TryGetValue(instance, out (int Mesh, int? Skin)? made))
                {
                    _instances[instance] = made = Instance(instance);
                }

                if (made is not var (mesh, skin))
                {
                    continue;
                }

                if (single && skin is null)
                {
                    own = mesh;
                }
                else if (_extraNodes.Count < MaxMeshNodes)
                {
                    extra.Add(_scene.Nodes.Count + _extraNodes.Count);
                    _extraNodes.Add((node.Name, mesh, skin));
                }
                else
                {
                    throw file.Damaged($"its scene shows more than {MaxMeshNodes} meshes, counting the instanced ones.");
                }
            }

            return (own, extra);
        }

        // The mesh and skin that an instance shows, the same in every copy of its node; null when it shows nothing.
        private (int Mesh, int? Skin)? Instance(XElement instance)
        {
            XElement target = file.Require(instance, "url");
            XElement? geometry = target;
            ColladaSkin? skin = null;
            int? gltfSkin = null;
            if (instance.Name.LocalName == "instance_controller")
            {
                geometry = ColladaSkin.GeometryOf(file, target);
                if (geometry is not null && Geometry(geometry) is { } shape && Child(target, "skin") is { } element)
                {
                    if (!_skins.TryGetValue(target, out skin))
                    {
                        _skins[target] = skin = ColladaSkin.Read(file, target, element, shape.Positions.Length);
                    }

                    gltfSkin = Skin(instance, target, skin);
                }
            }

            if (geometry is null || Geometry(geometry) is not { } mesh)
            {
                return null;
            }

            return (Mesh(instance, geometry, mesh, skin, skin is null ? "" : target.Attribute("id")?.Value ?? ""), gltfSkin);
        }

        private ColladaGeometry? Geometry(XElement element)
        {
            if (!_geometries.TryGetValue(element, out ColladaGeometry? geometry))
            {
                _geometries[element] = geometry = ColladaGeometry.Read(file, element, checked(maxVertices * 6));
            }

            return geometry;
        }

        // One glTF mesh for each geometry with each set of materials and each skin it is used with.
        private int Mesh(XElement instance, XElement element, ColladaGeometry geometry, ColladaSkin? skin, string skinId)
        {
            XElement? binding = Child(Child(instance, "bind_material"), "technique_common");
            var bound = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (XElement m in Children(binding, "instance_material"))
            {
                file.Spend(1);
                if (m.Attribute("symbol")?.Value is { } symbol)
                {
                    bound.TryAdd(symbol, m.Attribute("target")?.Value);
                }
            }

            file.Spend(geometry.Parts.Count);
            var materials = new int?[geometry.Parts.Count];
            for (int i = 0; i < materials.Length; i++)
            {
                if (file.Find(bound.GetValueOrDefault(geometry.Parts[i].Symbol)) is { } material)
                {
                    materials[i] = Material(material);
                }
            }

            string key = $"{element.Attribute("id")?.Value}\n{skinId}\n{string.Join(',', materials)}";
            if (_meshIndices.TryGetValue(key, out int known))
            {
                return known;
            }

            file.Spend(geometry.Positions.Length + geometry.Parts.Sum(p => (long)p.Corners.Count)); // for the normals
            Vector3[] smooth = SmoothNormals(geometry);
            Matrix4x4 bind = skin?.BindShape ?? Matrix4x4.Identity;
            Matrix4x4 positions = bind * _change;
            Matrix4x4 normals = (Matrix4x4.Invert(bind, out Matrix4x4 inverse) ? Matrix4x4.Transpose(inverse) : Matrix4x4.Identity) * _turn;
            var primitives = new Primitive[geometry.Parts.Count];
            for (int i = 0; i < primitives.Length; i++)
            {
                primitives[i] = Build(geometry, geometry.Parts[i].Corners, smooth, positions, normals, skin, materials[i]);
            }

            _meshes.Add(primitives);
            return _meshIndices[key] = _meshes.Count - 1;
        }

        // For the corners that name no normal: the mean of the faces around the position, the larger ones weighing more.
        private static Vector3[] SmoothNormals(ColladaGeometry geometry)
        {
            var sums = new Vector3[geometry.Positions.Length];
            foreach ((_, List<ColladaCorner> corners) in geometry.Parts)
            {
                for (int i = 0; i + 2 < corners.Count; i += 3)
                {
                    Vector3 a = geometry.Positions[corners[i].Position];
                    Vector3 face = Vector3.Cross(geometry.Positions[corners[i + 1].Position] - a, geometry.Positions[corners[i + 2].Position] - a);
                    sums[corners[i].Position] += face;
                    sums[corners[i + 1].Position] += face;
                    sums[corners[i + 2].Position] += face;
                }
            }

            return sums;
        }

        private Primitive Build(ColladaGeometry geometry, List<ColladaCorner> corners, Vector3[] smooth, Matrix4x4 transform, Matrix4x4 normalTransform, ColladaSkin? skin, int? material)
        {
            var seen = new Dictionary<ColladaCorner, uint>();
            var unique = new List<ColladaCorner>();
            file.Spend(PrimitiveWork + (long)corners.Count);
            var indices = new uint[corners.Count];
            for (int i = 0; i < corners.Count; i++)
            {
                if (!seen.TryGetValue(corners[i], out uint index))
                {
                    seen[corners[i]] = index = (uint)unique.Count;
                    unique.Add(corners[i]);
                }

                indices[i] = index;
            }

            _vertices += unique.Count;
            if (_vertices > maxVertices)
            {
                throw new ContentException($"'{file.FileName}' has more than {maxVertices} vertices.");
            }

            var positions = new Vector3[unique.Count];
            var normals = new Vector3[unique.Count];
            bool hasUv0 = unique.Exists(c => c.Uv0 >= 0), hasUv1 = unique.Exists(c => c.Uv1 >= 0);
            var uv0 = new Vector2[hasUv0 ? unique.Count : 0];
            var uv1 = new Vector2[hasUv1 ? unique.Count : 0];
            var joints = new ushort[skin is null ? 0 : unique.Count * 4];
            var weights = new float[skin is null ? 0 : unique.Count * 4];
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            for (int i = 0; i < unique.Count; i++)
            {
                ColladaCorner corner = unique[i];
                positions[i] = Vector3.Transform(geometry.Positions[corner.Position], transform);
                min = Vector3.Min(min, positions[i]);
                max = Vector3.Max(max, positions[i]);
                Vector3 normal = Vector3.TransformNormal(corner.Normal >= 0 ? geometry.Normals[corner.Normal] : smooth[corner.Position], normalTransform);
                normals[i] = normal.LengthSquared() > 1e-20f ? Vector3.Normalize(normal) : Vector3.UnitY;

                // COLLADA's coordinates go up from the bottom of the picture, glTF's go down from its top.
                if (hasUv0 && corner.Uv0 >= 0)
                {
                    uv0[i] = new Vector2(geometry.Uvs[corner.Uv0].X, 1f - geometry.Uvs[corner.Uv0].Y);
                }

                if (hasUv1 && corner.Uv1 >= 0)
                {
                    uv1[i] = new Vector2(geometry.Uvs[corner.Uv1].X, 1f - geometry.Uvs[corner.Uv1].Y);
                }

                if (skin is not null)
                {
                    skin.Indices.AsSpan(corner.Position * 4, 4).CopyTo(joints.AsSpan(i * 4));
                    skin.Weights.AsSpan(corner.Position * 4, 4).CopyTo(weights.AsSpan(i * 4));
                }
            }

            return new Primitive(
                _glb.Add<Vector3>(positions, GlbWriter.Float, positions.Length, "VEC3", min, max),
                _glb.Add<Vector3>(normals, GlbWriter.Float, normals.Length, "VEC3"),
                hasUv0 ? _glb.Add<Vector2>(uv0, GlbWriter.Float, uv0.Length, "VEC2") : null,
                hasUv1 ? _glb.Add<Vector2>(uv1, GlbWriter.Float, uv1.Length, "VEC2") : null,
                skin is null ? null : _glb.Add<ushort>(joints, GlbWriter.UnsignedShort, unique.Count, "VEC4"),
                skin is null ? null : _glb.Add<float>(weights, GlbWriter.Float, unique.Count, "VEC4"),
                _glb.Add<uint>(indices, GlbWriter.UnsignedInt, indices.Length, "SCALAR"),
                material);
        }

        private int Material(XElement element)
        {
            if (!_materialIndices.TryGetValue(element, out int index))
            {
                _materialIndices[element] = index = _materials.Count;
                ColladaMaterial material = ColladaMaterial.Read(file, element, _effects);
                material.BaseColorPath = Image(material.BaseColorPath);
                material.EmissivePath = Image(material.EmissivePath);
                material.NormalPath = Image(material.NormalPath);
                _materials.Add(material);
            }

            return index;
        }

        // The URI the picture has in the glTF, once it is known to be there.
        private string? Image(string? path)
        {
            if (path is null)
            {
                return null;
            }

            if (!_imageIndices.TryGetValue(path, out int index))
            {
                string? uri = picture(path);
                index = uri is null ? -1 : _images.Count;
                if (uri is not null)
                {
                    _images.Add(uri);
                }

                _imageIndices[path] = index;
            }

            return index < 0 ? null : _images[index];
        }

        // ---- Skins --------------------------------------------------------------------------------------------------------------

        private int Skin(XElement instance, XElement controller, ColladaSkin skin)
        {
            // The joints are looked for below the <skeleton>s the instance names, then in the whole scene. Instances that agree share one.
            string[] skeletons = [.. Children(instance, "skeleton").Select(s => s.Value.Trim())];
            file.Spend(skeletons.Length);
            string key = $"{controller.Attribute("id")?.Value}\n{string.Join('\n', skeletons)}";
            if (_jointSets.TryGetValue(key, out int known))
            {
                return known;
            }

            List<ColladaNode> roots = [.. skeletons.Select(file.Find).OfType<XElement>().Select(_nodesByElement.GetValueOrDefault).OfType<ColladaNode>()];
            var order = new List<ColladaNode>();
            var below = new Stack<ColladaNode>(Enumerable.Reverse(roots));
            while (below.TryPop(out ColladaNode? node) && order.Count < _scene.Nodes.Count)
            {
                order.Add(node);
                for (int i = node.Children.Count - 1; i >= 0; i--)
                {
                    below.Push(node.Children[i]);
                }
            }

            file.Spend(order.Count + skin.Joints.Length);
            var local = new JointNames(order);
            JointNames scene = _sceneNames ??= new JointNames(_scene.Nodes);
            int[] joints = [.. skin.Joints.Select(name =>
                (skin.NamedById ? local.ById(name) ?? scene.ById(name) : null) ?? local.BySid(name) ?? scene.BySid(name)
                    ?? local.ById(name) ?? scene.ById(name) ?? local.ByName(name) ?? scene.ByName(name)
                    ?? throw file.Damaged($"the joint '{ColladaDocument.Short(name)}' of a skin is not in the scene.")).Select(n => n.Index)];
            var matrices = new Matrix4x4[skin.InverseBind.Length];
            for (int i = 0; i < matrices.Length; i++)
            {
                matrices[i] = Converted(skin.InverseBind[i]);
                (matrices[i].M14, matrices[i].M24, matrices[i].M34, matrices[i].M44) = (0f, 0f, 0f, 1f); // glTF wants exactly this column
            }

            // A Matrix4x4 for row vectors, read row after row, is the column-major matrix of glTF.
            _gltfSkins.Add((joints, _glb.Add<Matrix4x4>(matrices, GlbWriter.Float, matrices.Length, "MAT4")));
            return _jointSets[key] = _gltfSkins.Count - 1;
        }

        // The nodes of a tree or of the scene by what a skin may call them: the first of each name.
        private sealed class JointNames
        {
            private readonly Dictionary<string, ColladaNode> _sids = new(StringComparer.Ordinal);
            private readonly Dictionary<string, ColladaNode> _ids = new(StringComparer.Ordinal);
            private readonly Dictionary<string, ColladaNode> _names = new(StringComparer.Ordinal);

            public JointNames(List<ColladaNode> nodes)
            {
                foreach (ColladaNode node in nodes)
                {
                    if (node.Element.Attribute("sid")?.Value is { } sid)
                    {
                        _sids.TryAdd(sid, node);
                    }

                    if (node.Element.Attribute("id")?.Value is { } id)
                    {
                        _ids.TryAdd(id, node);
                    }

                    _names.TryAdd(node.Name, node);
                }
            }

            public ColladaNode? BySid(string name) => _sids.GetValueOrDefault(name);

            public ColladaNode? ById(string name) => _ids.GetValueOrDefault(name);

            public ColladaNode? ByName(string name) => _names.GetValueOrDefault(name);
        }

        // ---- Animations ---------------------------------------------------------------------------------------------------------

        private List<(string, List<(int, string, int, int, bool)>)> Animations()
        {
            var byId = _scene.Nodes.Where(n => n.Element.Attribute("id") is not null).ToLookup(n => n.Element.Attribute("id")!.Value, StringComparer.Ordinal);
            var result = new List<(string, List<(int, string, int, int, bool)>)>();
            long keys = 0;
            foreach ((string name, List<ColladaChannel> channels) in ColladaChannel.ReadClips(file))
            {
                var moved = new List<(ColladaNode Node, List<Motion> Moving)>();
                var places = new Dictionary<ColladaNode, List<Motion>>();
                foreach (ColladaChannel channel in channels)
                {
                    foreach (ColladaNode named in byId[channel.Node])
                    {
                        file.Spend(1);
                        if (Below(named, channel.Below) is not { } node)
                        {
                            continue;
                        }

                        file.Spend(node.Transforms.Count);
                        int transform = node.Transforms.FindIndex(t => t.Sid == channel.Address), component = -1;
                        if (transform < 0)
                        {
                            (transform, component) = (node.Transforms.FindIndex(t => t.Sid == channel.Transform), channel.Component);
                        }

                        if (transform < 0)
                        {
                            continue;
                        }

                        if (!places.TryGetValue(node, out List<Motion>? moving))
                        {
                            moved.Add((node, places[node] = moving = []));
                        }

                        moving.Add(moving.Count < MaxChannelsOfNode
                            ? new Motion(channel, transform, component)
                            : throw file.Damaged($"a node has more than {MaxChannelsOfNode} animation channels."));
                    }
                }

                var written = new List<(int, string, int, int, bool)>();
                foreach ((ColladaNode node, List<Motion> moving) in moved)
                {
                    Sample(node, moving, written, ref keys);
                }

                if (written.Count > 0)
                {
                    result.Add((name, written));
                }
            }

            return result;
        }

        // The node that a target's sids lead to from the node it names; the nearest one of each sid.
        private ColladaNode? Below(ColladaNode node, string[] sids)
        {
            foreach (string sid in sids)
            {
                var below = new Queue<ColladaNode>(node.Children);
                ColladaNode? found = null;
                while (found is null && below.TryDequeue(out ColladaNode? next))
                {
                    file.Spend(1);
                    if (next.Element.Attribute("sid")?.Value == sid)
                    {
                        found = next;
                    }

                    foreach (ColladaNode child in next.Children)
                    {
                        below.Enqueue(child);
                    }
                }

                if (found is null)
                {
                    return null;
                }

                node = found;
            }

            return node;
        }

        // A node's channels as glTF has them: its translation, rotation and scale at every time one of them has a key.
        private void Sample(ColladaNode node, List<Motion> moving, List<(int, string, int, int, bool)> written, ref long keys)
        {
            file.Spend(AnimatedNodeWork);
            var set = new SortedSet<float>();
            foreach ((ColladaChannel channel, int transform, int component) in moving)
            {
                file.Spend(channel.Times.Length);
                set.UnionWith(channel.Times);

                // A turn of half a circle or more between two keys would be taken the short way round: keys between them.
                if (node.Transforms[transform].Kind == "rotate" && component == 3)
                {
                    for (int i = 1; i < channel.Times.Length; i++)
                    {
                        float delta = MathF.Abs(channel.Values.All(i)[0] - channel.Values.All(i - 1)[0]);
                        int steps = (int)Math.Min(MathF.Ceiling(delta / 90f), 64f);
                        file.Spend(Math.Max(steps, 0));
                        for (int s = 1; s < steps; s++)
                        {
                            set.Add(float.Lerp(channel.Times[i - 1], channel.Times[i], s / (float)steps));
                        }
                    }
                }
            }

            keys += set.Count;
            if (keys > MaxKeys)
            {
                throw file.Damaged($"its animations have more than {MaxKeys} keys.");
            }

            float[] times = [.. set];
            file.Spend(times.Length * (long)(moving.Count + node.Transforms.Count));
            var translations = new Vector3[times.Length];
            var rotations = new Quaternion[times.Length];
            var scales = new Vector3[times.Length];
            float[][] values = [.. node.Transforms.Select(t => (float[])t.Values.Clone())];
            for (int k = 0; k < times.Length; k++)
            {
                foreach ((ColladaChannel channel, int transform, int component) in moving)
                {
                    channel.Apply(times[k], values[transform], component);
                }

                (scales[k], rotations[k], translations[k]) = Parts(Converted(node.Local(values)));

                if (k > 0 && Quaternion.Dot(rotations[k - 1], rotations[k]) < 0f)
                {
                    rotations[k] = -rotations[k];
                }
            }

            bool step = moving.TrueForAll(m => m.Channel.Steps.All(s => s));
            int input = _glb.Add<float>(times, GlbWriter.Float, times.Length, "SCALAR", new Vector3(times[0]), new Vector3(times[^1]));
            written.Add((node.Index, "translation", input, _glb.Add<Vector3>(translations, GlbWriter.Float, times.Length, "VEC3"), step));
            written.Add((node.Index, "rotation", input, _glb.Add<Quaternion>(rotations, GlbWriter.Float, times.Length, "VEC4"), step));
            written.Add((node.Index, "scale", input, _glb.Add<Vector3>(scales, GlbWriter.Float, times.Length, "VEC3"), step));
        }

        // ---- The document -------------------------------------------------------------------------------------------------------

        private void Write(Utf8JsonWriter json, (int? Mesh, List<int> Extra)[] nodeMeshes, List<(string Name, List<(int Node, string Path, int Input, int Output, bool Step)> Channels)> animations)
        {
            json.WriteStartObject();
            json.WriteStartObject("asset");
            json.WriteString("version", "2.0");
            json.WriteEndObject();
            if (_materials.Exists(m => m.Unlit))
            {
                json.WriteStartArray("extensionsUsed");
                json.WriteStringValue("KHR_materials_unlit");
                json.WriteEndArray();
            }

            json.WriteNumber("scene", 0);
            json.WriteStartArray("scenes");
            json.WriteStartObject();
            WriteNumbers(json, "nodes", [.. _scene.Roots.Select(n => n.Index)]);
            json.WriteEndObject();
            json.WriteEndArray();

            if (_scene.Nodes.Count > 0)
            {
                HashSet<int> animated = [.. animations.SelectMany(a => a.Channels).Select(c => c.Node)];
                json.WriteStartArray("nodes");
                foreach (ColladaNode node in _scene.Nodes)
                {
                    json.WriteStartObject();
                    json.WriteString("name", node.Name);
                    WriteNumbers(json, "children", [.. node.Children.Select(c => c.Index), .. nodeMeshes[node.Index].Extra]);
                    WriteTransform(json, Converted(node.Local()), animated.Contains(node.Index));
                    if (nodeMeshes[node.Index].Mesh is { } mesh)
                    {
                        json.WriteNumber("mesh", mesh);
                    }

                    json.WriteEndObject();
                }

                foreach ((string name, int mesh, int? skin) in _extraNodes)
                {
                    json.WriteStartObject();
                    json.WriteString("name", name);
                    json.WriteNumber("mesh", mesh);
                    if (skin is { } s)
                    {
                        json.WriteNumber("skin", s);
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            WriteMeshes(json);
            WriteMaterials(json);

            if (_gltfSkins.Count > 0)
            {
                json.WriteStartArray("skins");
                foreach ((int[] joints, int matrices) in _gltfSkins)
                {
                    json.WriteStartObject();
                    WriteNumbers(json, "joints", joints);
                    json.WriteNumber("inverseBindMatrices", matrices);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            if (animations.Count > 0)
            {
                json.WriteStartArray("animations");
                foreach ((string name, var channels) in animations)
                {
                    json.WriteStartObject();
                    json.WriteString("name", name);
                    json.WriteStartArray("samplers");
                    foreach ((_, _, int input, int output, bool step) in channels)
                    {
                        json.WriteStartObject();
                        json.WriteNumber("input", input);
                        json.WriteNumber("output", output);
                        json.WriteString("interpolation", step ? "STEP" : "LINEAR");
                        json.WriteEndObject();
                    }

                    json.WriteEndArray();
                    json.WriteStartArray("channels");
                    for (int i = 0; i < channels.Count; i++)
                    {
                        json.WriteStartObject();
                        json.WriteNumber("sampler", i);
                        json.WriteStartObject("target");
                        json.WriteNumber("node", channels[i].Node);
                        json.WriteString("path", channels[i].Path);
                        json.WriteEndObject();
                        json.WriteEndObject();
                    }

                    json.WriteEndArray();
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            _glb.WriteBuffers(json);
            json.WriteEndObject();
        }

        private void WriteMeshes(Utf8JsonWriter json)
        {
            if (_meshes.Count == 0)
            {
                return;
            }

            json.WriteStartArray("meshes");
            foreach (Primitive[] mesh in _meshes)
            {
                json.WriteStartObject();
                json.WriteStartArray("primitives");
                foreach (Primitive primitive in mesh)
                {
                    json.WriteStartObject();
                    json.WriteStartObject("attributes");
                    json.WriteNumber("POSITION", primitive.Positions);
                    json.WriteNumber("NORMAL", primitive.Normals);
                    WriteOptional(json, "TEXCOORD_0", primitive.Uv0);
                    WriteOptional(json, "TEXCOORD_1", primitive.Uv1);
                    WriteOptional(json, "JOINTS_0", primitive.Joints);
                    WriteOptional(json, "WEIGHTS_0", primitive.Weights);
                    json.WriteEndObject();
                    json.WriteNumber("indices", primitive.Indices);
                    WriteOptional(json, "material", primitive.Material);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
                json.WriteEndObject();
            }

            json.WriteEndArray();
        }

        private void WriteMaterials(Utf8JsonWriter json)
        {
            if (_materials.Count > 0)
            {
                json.WriteStartArray("materials");
                foreach (ColladaMaterial material in _materials)
                {
                    json.WriteStartObject();
                    json.WriteString("name", material.Name);
                    json.WriteStartObject("pbrMetallicRoughness");
                    WriteNumbers(json, "baseColorFactor", material.BaseColor.X, material.BaseColor.Y, material.BaseColor.Z, material.BaseColor.W);
                    WriteTexture(json, "baseColorTexture", material.BaseColorPath);
                    json.WriteNumber("metallicFactor", 0);
                    json.WriteNumber("roughnessFactor", material.Roughness);
                    json.WriteEndObject();
                    WriteNumbers(json, "emissiveFactor", material.Emissive.X, material.Emissive.Y, material.Emissive.Z);
                    WriteTexture(json, "emissiveTexture", material.EmissivePath);
                    WriteTexture(json, "normalTexture", material.NormalPath);
                    if (material.Blend)
                    {
                        json.WriteString("alphaMode", "BLEND");
                    }

                    json.WriteBoolean("doubleSided", material.DoubleSided);
                    if (material.Unlit)
                    {
                        json.WriteStartObject("extensions");
                        json.WriteStartObject("KHR_materials_unlit");
                        json.WriteEndObject();
                        json.WriteEndObject();
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            if (_images.Count > 0)
            {
                json.WriteStartArray("textures");
                for (int i = 0; i < _images.Count; i++)
                {
                    json.WriteStartObject();
                    json.WriteNumber("source", i);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
                json.WriteStartArray("images");
                foreach (string uri in _images)
                {
                    json.WriteStartObject();
                    json.WriteString("uri", uri);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }
        }

        // A texture for each image, so their numbers are the same.
        private void WriteTexture(Utf8JsonWriter json, string name, string? uri)
        {
            if (uri is not null)
            {
                json.WriteStartObject(name);
                json.WriteNumber("index", _images.IndexOf(uri));
                json.WriteEndObject();
            }
        }

        private static void WriteTransform(Utf8JsonWriter json, Matrix4x4 local, bool animated)
        {
            if (!animated && !Matrix4x4.Decompose(local, out _, out _, out _))
            {
                WriteNumbers(json, "matrix", local.M11, local.M12, local.M13, 0f, local.M21, local.M22, local.M23, 0f, local.M31, local.M32, local.M33, 0f, local.M41, local.M42, local.M43, 1f);
                return;
            }

            (Vector3 scale, Quaternion rotation, Vector3 translation) = Parts(local);
            WriteNumbers(json, "translation", translation.X, translation.Y, translation.Z);
            WriteNumbers(json, "rotation", rotation.X, rotation.Y, rotation.Z, rotation.W);
            WriteNumbers(json, "scale", scale.X, scale.Y, scale.Z);
        }

        // A matrix as scale, rotation and translation. A sheared one has no such parts: its axes are squared up, and keep their lengths.
        private static (Vector3 Scale, Quaternion Rotation, Vector3 Translation) Parts(Matrix4x4 local)
        {
            if (Matrix4x4.Decompose(local, out Vector3 scale, out Quaternion rotation, out Vector3 translation))
            {
                return (scale, rotation, translation);
            }

            Vector3 x = new(local.M11, local.M12, local.M13), y = new(local.M21, local.M22, local.M23), z = new(local.M31, local.M32, local.M33);
            scale = new Vector3(x.Length(), y.Length(), z.Length());
            Vector3 right = scale.X > 1e-12f ? x / scale.X : Vector3.UnitX;
            Vector3 up = y - (right * Vector3.Dot(y, right));
            up = up.LengthSquared() > 1e-20f ? Vector3.Normalize(up) : Vector3.Normalize(Vector3.Cross(MathF.Abs(right.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitY, right));
            Vector3 front = Vector3.Cross(right, up);
            if (Vector3.Dot(front, z) < 0f)
            {
                scale.Z = -scale.Z; // a mirrored one
            }

            var turn = new Matrix4x4(right.X, right.Y, right.Z, 0f, up.X, up.Y, up.Z, 0f, front.X, front.Y, front.Z, 0f, 0f, 0f, 0f, 1f);
            return (scale, Quaternion.CreateFromRotationMatrix(turn), local.Translation);
        }

        private static void WriteOptional(Utf8JsonWriter json, string name, int? value)
        {
            if (value is { } v)
            {
                json.WriteNumber(name, v);
            }
        }

        // glTF has no empty arrays. A number that is not finite has no way to be written: it is zero.
        private static void WriteNumbers(Utf8JsonWriter json, string name, params ReadOnlySpan<float> values)
        {
            json.WriteStartArray(name);
            foreach (float value in values)
            {
                json.WriteNumberValue(float.IsFinite(value) ? value : 0f);
            }

            json.WriteEndArray();
        }

        private static void WriteNumbers(Utf8JsonWriter json, string name, int[] values)
        {
            if (values.Length == 0)
            {
                return;
            }

            json.WriteStartArray(name);
            foreach (int value in values)
            {
                json.WriteNumberValue(value);
            }

            json.WriteEndArray();
        }
    }
}
