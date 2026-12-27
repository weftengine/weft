using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Weft.Content.Tests;

/// <summary>
/// Writes a glTF of a skeleton and its clips, with a mesh skinned to it (a character) or without one: the file an animation is exported to on its own, which has nodes and clips and no mesh, skin or material.
/// </summary>
internal sealed class RigGltf
{
    /// <summary>A joint: its name, the place of its parent in the list (-1 for none; parents come first) and where it is from its parent at rest.</summary>
    public readonly record struct Joint(string Name, int Parent, Vector3 Translation);

    /// <summary>What a clip does to a joint, by name: two keys, at 0 and at the end of the clip, of a translation or of a rotation.</summary>
    public readonly record struct Channel(string Joint, Vector3? From = null, Vector3? To = null, Quaternion? Turn = null);

    private readonly List<byte> _buffer = [];
    private readonly List<string> _views = [];
    private readonly List<string> _accessors = [];
    private readonly List<string> _clips = [];
    private readonly Joint[] _joints;

    public RigGltf(params Joint[] joints) => _joints = joints;

    /// <summary>Whether the file has a triangle skinned to the first joint, and so a skin.</summary>
    public bool Mesh { get; init; }

    /// <summary>The scale of a node above the skeleton that is no joint, as converters write one; null for none.</summary>
    public float? Armature { get; init; }

    /// <summary>A node that hangs from a joint and is none itself (an empty that an artist put in a hand); null for none.</summary>
    public Joint? Empty { get; init; }

    private static string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Text(string value) => "\"" + JsonEncodedText.Encode(value) + "\"";

    private int Add<T>(ReadOnlySpan<T> data, int componentType, string type, int count, string bounds = "")
        where T : unmanaged
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(data);
        _views.Add($"{{\"buffer\":0,\"byteOffset\":{_buffer.Count},\"byteLength\":{bytes.Length}}}");
        _buffer.AddRange(bytes);
        while (_buffer.Count % 4 != 0)
        {
            _buffer.Add(0);
        }

        _accessors.Add($"{{\"bufferView\":{_views.Count - 1},\"componentType\":{componentType},\"count\":{count},\"type\":\"{type}\"{bounds}}}");
        return _accessors.Count - 1;
    }

    /// <summary>Adds a clip of <paramref name="seconds"/> seconds.</summary>
    public RigGltf Clip(string name, float seconds, params Channel[] channels)
    {
        int times = Add<float>([0f, seconds], 5126, "SCALAR", 2, $",\"min\":[0],\"max\":[{F(seconds)}]");
        var samplers = new List<string>();
        var targets = new List<string>();
        void Target(string joint, string path, int output)
        {
            samplers.Add($"{{\"input\":{times},\"output\":{output}}}");
            targets.Add($"{{\"sampler\":{samplers.Count - 1},\"target\":{{\"node\":{Array.FindIndex(_joints, j => j.Name == joint)},\"path\":\"{path}\"}}}}");
        }

        foreach (Channel channel in channels)
        {
            if (channel.To is { } to)
            {
                Target(channel.Joint, "translation", Add<Vector3>([channel.From ?? Vector3.Zero, to], 5126, "VEC3", 2));
            }

            if (channel.Turn is { } turn)
            {
                Target(channel.Joint, "rotation", Add<Quaternion>([Quaternion.Identity, turn], 5126, "VEC4", 2));
            }
        }

        _clips.Add($"{{\"name\":{Text(name)},\"samplers\":[{string.Join(',', samplers)}],\"channels\":[{string.Join(',', targets)}]}}");
        return this;
    }

    public byte[] ToBytes()
    {
        // The joints are the first nodes, so that a joint and its node have the same number; the armature and the mesh come after.
        var nodes = new List<string>();
        for (int i = 0; i < _joints.Length; i++)
        {
            int[] children = [.. Enumerable.Range(0, _joints.Length).Where(c => _joints[c].Parent == i)];
            if (Empty?.Parent == i)
            {
                children = [.. children, _joints.Length];
            }

            Vector3 at = _joints[i].Translation;
            nodes.Add($"{{\"name\":{Text(_joints[i].Name)},\"translation\":[{F(at.X)},{F(at.Y)},{F(at.Z)}]{(children.Length > 0 ? $",\"children\":[{string.Join(',', children)}]" : "")}}}");
        }

        if (Empty is { } empty)
        {
            nodes.Add($"{{\"name\":{Text(empty.Name)},\"translation\":[{F(empty.Translation.X)},{F(empty.Translation.Y)},{F(empty.Translation.Z)}],\"rotation\":[0,0,{F(MathF.Sqrt(0.5f))},{F(MathF.Sqrt(0.5f))}]}}"); // a quarter turn about Z
        }

        List<int> roots = [.. Enumerable.Range(0, _joints.Length).Where(i => _joints[i].Parent < 0)];
        if (Armature is { } scale)
        {
            nodes.Add($"{{\"name\":\"Armature\",\"scale\":[{F(scale)},{F(scale)},{F(scale)}],\"children\":[{string.Join(',', roots)}]}}");
            roots = [nodes.Count - 1];
        }

        string mesh = "";
        if (Mesh)
        {
            int positions = Add<Vector3>([Vector3.Zero, Vector3.UnitX, Vector3.UnitY], 5126, "VEC3", 3, ",\"min\":[0,0,0],\"max\":[1,1,0]");
            int joints = Add<ushort>(new ushort[12], 5123, "VEC4", 3);
            int weights = Add<Vector4>([Vector4.UnitX, Vector4.UnitX, Vector4.UnitX], 5126, "VEC4", 3);
            nodes.Add("{\"name\":\"Body\",\"mesh\":0,\"skin\":0}");
            roots.Add(nodes.Count - 1);
            mesh = $",\"meshes\":[{{\"name\":\"Body\",\"primitives\":[{{\"attributes\":{{\"POSITION\":{positions},\"JOINTS_0\":{joints},\"WEIGHTS_0\":{weights}}}}}]}}],\"skins\":[{{\"name\":\"Rig\",\"joints\":[{string.Join(',', Enumerable.Range(0, _joints.Length))}]}}]";
        }

        string clips = _clips.Count > 0 ? $",\"animations\":[{string.Join(',', _clips)}]" : "";
        string data = _buffer.Count > 0
            ? $",\"accessors\":[{string.Join(',', _accessors)}],\"bufferViews\":[{string.Join(',', _views)}],\"buffers\":[{{\"byteLength\":{_buffer.Count},\"uri\":\"data:application/octet-stream;base64,{Convert.ToBase64String([.. _buffer])}\"}}]"
            : "";
        return Encoding.UTF8.GetBytes($"{{\"asset\":{{\"version\":\"2.0\"}},\"scene\":0,\"scenes\":[{{\"nodes\":[{string.Join(',', roots)}]}}],\"nodes\":[{string.Join(',', nodes)}]{mesh}{clips}{data}}}");
    }
}
