using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Weft.Native.Cgltf;
using Weft.Native.Meshopt;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Content.Tests;

/// <summary>
/// A glTF file that is damaged, or made to harm: whatever its numbers and bytes say, it loads or it is a <see cref="ContentException"/>. No other exception, and the process goes on (cgltf, stb_image and meshoptimizer read
/// what the file gives them). The damage is the same in every run; a failure names its seed.
/// </summary>
public sealed partial class GltfDamageTests
{
    private const int Seeds = 1500;

    // What an index, a count, an offset or a size of a file can be that its reader did not think of.
    private static readonly string[] s_numbers =
        ["0", "-1", "1", "2", "3", "7", "255", "65535", "65536", "2147483647", "2147483648", "4294967295", "4294967296", "1073741824", "9223372036854775807", "18446744073709551615", "1e30", "-1e30", "1e999", "0.5", "5120", "5121", "5123", "5125", "5126"];

    private static readonly string[] s_words =
        ["SCALAR", "VEC2", "VEC3", "VEC4", "MAT4", "POSITION", "NORMAL", "TANGENT", "TEXCOORD_0", "JOINTS_0", "WEIGHTS_0", "translation", "rotation", "scale", "weights", "CUBICSPLINE", "STEP", "", "data:,", "data:image/png;base64,AAAA"];

    public GltfDamageTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
    }

    [GeneratedRegex(@"(?<=[:\[,]\s*)-?\d+(\.\d+)?([eE][-+]?\d+)?")]
    private static partial Regex Number { get; }

    [GeneratedRegex("\"(?:VEC\\d|SCALAR|MAT4|POSITION|NORMAL|TEXCOORD_0|JOINTS_0|WEIGHTS_0|LINEAR|STEP|translation|rotation|weights)\"")]
    private static partial Regex Word { get; }

    /// <summary>One to three numbers of the document are others, and now and then a word is.</summary>
    private static string DamageText(string json, Random random)
    {
        for (int edit = random.Next(1, 4); edit > 0; edit--)
        {
            bool word = random.Next(4) == 0;
            MatchCollection found = word ? Word.Matches(json) : Number.Matches(json);
            Match match = found[random.Next(found.Count)];
            string with = word ? $"\"{s_words[random.Next(s_words.Length)]}\"" : s_numbers[random.Next(s_numbers.Length)];
            json = json[..match.Index] + with + json[(match.Index + match.Length)..];
        }

        return json;
    }

    private static byte[] DamageBytes(byte[] good, Random random)
    {
        byte[] bytes = good.AsSpan(0, random.Next(4) == 0 ? random.Next(1, good.Length) : good.Length).ToArray();
        for (int edit = random.Next(1, 6); edit > 0; edit--)
        {
            bytes[random.Next(bytes.Length)] = (byte)(random.Next(3) == 0 ? 0xFF : random.Next(256));
        }

        return bytes;
    }

    // How many of the damaged files loaded all the same: with none, or with all, the test would show nothing.
    private static void OnlyContentExceptions(Func<Random, byte[]> damaged)
    {
        int loaded = 0;
        var wrong = new List<string>();
        for (int seed = 0; seed < Seeds; seed++)
        {
            byte[] file = damaged(new Random(seed));
            try
            {
                _ = GltfLoader.Load(file, "", new ContentOptions { BuildClusters = true }, "damaged");
                loaded++;
            }
            catch (ContentException)
            {
                // refused, with a reason
            }
            catch (Exception exception)
            {
                wrong.Add($"seed {seed}: {exception}");
            }
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} files gave another exception:\n{string.Join("\n\n", wrong.Take(4))}");
        Assert.InRange(loaded, 1, Seeds - 1);
    }

    [Fact]
    public void AnAnimatedModelWithOtherNumbersLoadsOrIsRefused() =>
        OnlyContentExceptions(random => AnimationImportTests.BuildSkinnedMorphAnimatedGlb(edit: json => DamageText(json, random)));

    [Fact]
    public void AnAnimatedModelWithOtherBytesLoadsOrIsRefused()
    {
        byte[] good = AnimationImportTests.BuildSkinnedMorphAnimatedGlb();
        OnlyContentExceptions(random => DamageBytes(good, random));
    }

    [Fact]
    public void ATexturedModelWithOtherNumbersLoadsOrIsRefused()
    {
        var builder = new GltfBuilder
        {
            Images = $"[{{\"uri\":\"{GltfBuilder.PngUri(4, 4, (x, y) => ((byte)x, (byte)y, 0, 255))}\"}}]",
            Samplers = "[{\"magFilter\":9729,\"minFilter\":9987,\"wrapS\":10497,\"wrapT\":33071}]",
            Textures = "[{\"source\":0,\"sampler\":0}]",
            Materials = "[{\"normalTexture\":{\"index\":0,\"scale\":1},\"alphaMode\":\"MASK\",\"alphaCutoff\":0.5,\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0,\"texCoord\":0},\"baseColorFactor\":[1,1,1,1]}}]",
            Nodes = "[{\"mesh\":0,\"scale\":[1,2,1],\"children\":[1]},{\"mesh\":0,\"translation\":[1,0,0],\"rotation\":[0,0,0,1]}]",
        };
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: [.. Enumerable.Repeat(Vector3.UnitZ, 4)], uvs: [new(0, 1), new(1, 1), new(1, 0), new(0, 0)], material: 0);
        string good = Encoding.UTF8.GetString(builder.ToBytes());
        OnlyContentExceptions(random => Encoding.UTF8.GetBytes(DamageText(good, random)));
    }
}
