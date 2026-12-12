using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Weft.Content.Import;

namespace Weft.Content.Textures;

/// <summary>
/// The forms a cooked game's textures take, one per kind of platform the game is made for. Every target the engine exports for is a desktop one today: all desktop Vulkan GPUs (and the software one the tests
/// use), and the Metal GPUs of Apple silicon and of Intel Macs, sample the BC formats, so one profile serves <c>linux-x64</c>, <c>win-x64</c>, <c>osx-arm64</c> and <c>osx-x64</c>.
/// </summary>
public enum TextureProfile
{
    /// <summary>BC formats: colour and data are BC7, normal maps (<see cref="WtexTraits.NormalMapRG"/>) are BC5, a mask of one channel (<see cref="WtexChannels.R"/>) is BC4, and a texture of the user interface is RGBA8.</summary>
    Desktop = 0,
}

/// <summary>
/// Makes the form of a texture that a cooked game ships: a portable <see cref="WtexFile"/> (UASTC, which every GPU transcodes at load) is transcoded once, when the game is cooked, to what the GPUs of the
/// platform sample, so that the player's machine neither runs libktx nor transcodes anything: it reads the blocks and uploads them (<see cref="TextureLoader"/>). The result is a <see cref="WtexFile"/> of its own
/// (the <see cref="WtexTraits.Portable"/> flag cleared and the payload changed; everything else, the UID and the import hash included, is as it was). The file is the same bytes every time: the pixels of the
/// levels are stored as they are (the pack compresses the whole file), so that a cooked file can be uploaded from the pack's bytes with no copy.
/// </summary>
public static class TextureCooker
{
    /// <summary>The version of the cooking: change what a texture is made into and this changes, so that the cached forms are made again.</summary>
    public const int Version = 1;

    /// <summary>
    /// What made the cooked form of a texture: this tool's version, the transcoder's, and a fingerprint of <see cref="TargetOf"/>, the table of what each kind of texture becomes: changing the table changes the
    /// key of every cached form without anyone having to remember to change <see cref="Version"/>. It is part of the key of a cached form.
    /// </summary>
    public static string TranscoderVersion { get; } = string.Create(CultureInfo.InvariantCulture, $"wtex cook {Version}; ktx {BasisEncoder.KtxVersion}; targets {MappingFingerprint()}");

    /// <summary>A short hash of what <see cref="TargetOf"/> answers for every kind of portable texture (each payload, group, channels and normal map flag).</summary>
    private static string MappingFingerprint()
    {
        var table = new StringBuilder();
        foreach (WtexPayload payload in new[] { WtexPayload.Uastc, WtexPayload.Rgba8 })
        {
            foreach (WtexGroup group in Enum.GetValues<WtexGroup>())
            {
                foreach (WtexChannels channels in Enum.GetValues<WtexChannels>())
                {
                    foreach (bool normal in new[] { false, true })
                    {
                        var info = new WtexInfo
                        {
                            Width = 4,
                            Height = 4,
                            MipCount = 1,
                            Payload = payload,
                            Group = group,
                            Channels = channels,
                            Flags = WtexTraits.Portable | (normal ? WtexTraits.NormalMapRG : WtexTraits.None),
                        };
                        table.Append(CultureInfo.InvariantCulture, $"{payload}/{group}/{channels}/{normal}={TargetOf(info, TextureProfile.Desktop)};");
                    }
                }
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(table.ToString())).AsSpan(0, 4));
    }

    /// <summary>The description of the cooked form of a texture that is described by <paramref name="portable"/>: what <see cref="Cook"/> writes into its <c>META</c>.</summary>
    public static WtexInfo CookedInfo(WtexInfo portable, TextureProfile profile)
    {
        ArgumentNullException.ThrowIfNull(portable);
        return portable with { Payload = TargetOf(portable, profile), Flags = portable.Flags & ~WtexTraits.Portable };
    }

    /// <summary>Whether a texture of this shape can be cooked: a 2D one (an array, a cube map or a 3D texture is not one the engine loads, and stays as it is).</summary>
    public static bool CanCook(WtexInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return info.Layers == 1 && info.Faces == 1 && info.Depth == 1 && (info.Flags & (WtexTraits.Array | WtexTraits.Cube)) == 0;
    }

    /// <summary>The name of a profile, which is part of the name of a cached cooked texture.</summary>
    public static string NameOf(TextureProfile profile) => profile switch
    {
        TextureProfile.Desktop => "desktop",
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };

    /// <summary>Whether <paramref name="file"/> is a <c>.wtex</c> in its portable form, which a cooked game rewrites. Anything else (another file, a texture that is a GPU form already) is left as it is.</summary>
    /// <exception cref="ContentException">It starts like a texture and is not a readable one.</exception>
    public static bool NeedsCooking(ReadOnlyMemory<byte> file, string name) => WtexFile.IsWtex(file.Span) && WtexFile.Read(file, name).Info.IsPortable;

    /// <summary>
    /// The name of the file that caches the cooked form of a texture: the SHA-256 of the portable file, the profile and <see cref="TranscoderVersion"/>, in hexadecimal (32 characters), and <c>.wtex</c>. The same
    /// file cooked for the same profile by the same version has the same name; a change to any of the three has another.
    /// </summary>
    public static string CacheName(ReadOnlySpan<byte> portable, TextureProfile profile)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(TranscoderVersion + "\n" + NameOf(profile) + "\n"));
        hash.AppendData(portable);
        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 16)) + ".wtex";
    }

    /// <summary>The payload a portable texture becomes for <paramref name="profile"/>: what <see cref="Cook"/> makes of it.</summary>
    public static WtexPayload TargetOf(WtexInfo info, TextureProfile profile)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (profile != TextureProfile.Desktop)
        {
            throw new ArgumentOutOfRangeException(nameof(profile));
        }

        if (info.Payload != WtexPayload.Uastc)
        {
            return info.Payload; // RGBA8 stays what the import settings asked for (compression none), and a form that is not UASTC is a GPU one already
        }

        return info.Group == WtexGroup.Ui
            ? WtexPayload.Rgba8
            : info.Channels == WtexChannels.R
                ? WtexPayload.Bc4
                : (info.Flags & WtexTraits.NormalMapRG) != 0 ? WtexPayload.Bc5 : WtexPayload.Bc7;
    }

    /// <summary>The GPU form of a portable texture for <paramref name="profile"/>.</summary>
    /// <param name="name">What the file is called in messages.</param>
    /// <param name="portable">The <c>.wtex</c>, <see cref="WtexInfo.IsPortable"/>.</param>
    /// <param name="profile">The platform's profile.</param>
    /// <returns>The bytes of a <c>.wtex</c> that is not portable: the same texture (shape, flags, group, sampler, UID and import hash) with the payload the platform samples.</returns>
    /// <exception cref="ContentException">The file is not a portable <c>.wtex</c> that can be cooked (a texture that is not 2D, or damaged), or libktx cannot transcode it.</exception>
    public static byte[] Cook(string name, ReadOnlyMemory<byte> portable, TextureProfile profile)
    {
        ArgumentNullException.ThrowIfNull(name);
        WtexFile wtex = WtexFile.Read(portable, name);
        WtexInfo info = wtex.Info;
        if (!info.IsPortable)
        {
            throw new ContentException($"Texture '{name}' is not in its portable form: there is nothing to cook.");
        }

        if (!CanCook(info))
        {
            throw new ContentException($"Texture '{name}' is an array, a cube map or a 3D texture; only 2D textures are cooked.");
        }

        WtexPayload target = TargetOf(info, profile);
        ReadOnlyMemory<byte>[] levels;
        if (info.Payload == WtexPayload.Uastc)
        {
            TextureTarget transcode = target switch
            {
                WtexPayload.Bc5 => TextureTarget.Bc5,
                WtexPayload.Bc4 => TextureTarget.Bc4,
                WtexPayload.Rgba8 => TextureTarget.Rgba8,
                _ => TextureTarget.Bc7,
            };
            TextureData texture = Ktx2Loader.Transcode(name, wtex.ToKtx2(), (info.Flags & WtexTraits.Srgb) != 0, transcode, info.Sampler);
            if (texture.Mips.Count != info.MipCount)
            {
                throw new ContentException($"Texture '{name}' has {info.MipCount} mip levels and the transcoder made {texture.Mips.Count}.");
            }

            var made = new ReadOnlyMemory<byte>[texture.Mips.Count];
            for (int level = 0; level < made.Length; level++)
            {
                made[level] = texture.Mips[level];
            }

            levels = made;
        }
        else
        {
            levels = wtex.ReadLevels();
        }

        WtexInfo cooked = CookedInfo(info, profile);
        if (cooked.Check() is { } problem)
        {
            throw new ContentException($"Texture '{name}' cannot be cooked: it {problem}.");
        }

        for (int level = 0; level < levels.Length; level++)
        {
            if (levels[level].Length != cooked.LevelSize(level))
            {
                throw new ContentException($"Texture '{name}': the transcoder made {levels[level].Length} bytes for level {level}; {target} needs {cooked.LevelSize(level)}.");
            }
        }

        return WtexFile.Write(cooked, levels, new WtexWriteOptions { Uid = wtex.Uid, ImportHash = wtex.ImportHash, ZstdLevel = 0 });
    }
}
