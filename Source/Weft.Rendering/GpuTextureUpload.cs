using System;
using Weft.Content;
using Weft.Content.Textures;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>Controls how many top mip levels are dropped for world textures (<c>graphics.texture_quality</c>).</summary>
public enum TextureQuality
{
    /// <summary>Full resolution (no top mip levels skipped by quality setting).</summary>
    High = 0,

    /// <summary>Half width and height for world textures (1 top mip level skipped).</summary>
    Medium = 1,

    /// <summary>Quarter width and height for world textures (2 top mip levels skipped).</summary>
    Low = 2,
}

/// <summary>Puts a <see cref="TextureData"/> in a GPU image.</summary>
internal static class GpuTextureUpload
{
    /// <summary>How many top mip levels to skip for <paramref name="texture"/> under <paramref name="quality"/>.</summary>
    public static int MipsToSkip(TextureData texture, TextureQuality quality)
    {
        ArgumentNullException.ThrowIfNull(texture);
        int qualityDrop = texture.Group == WtexGroup.Ui ? 0 : (int)quality;
        return Math.Clamp(Math.Max(0, qualityDrop + texture.LodBias), 0, Math.Max(0, texture.LevelCount - 1));
    }

    /// <summary>
    /// Creates the image and uploads every mip level from <see cref="MipsToSkip"/> down in one go, leaving it readable by shaders. A packed texture (<see cref="TextureData.IsPacked"/>, what a cooked game's file
    /// gives) is uploaded from its own buffer, with a region at each kept level's offset: no level is copied before the staging buffer. One whose levels are arrays is gathered into one buffer first.
    /// </summary>
    public static GpuImage Upload(GraphicsDevice device, TextureData texture, TextureQuality quality = TextureQuality.High)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(texture);
        int skip = MipsToSkip(texture, quality);
        int uploadLevels = texture.LevelCount - skip;
        var description = new ImageDescription(
            texture.Format,
            (uint)Math.Max(1, texture.Width >> skip),
            (uint)Math.Max(1, texture.Height >> skip),
            ImageUsage.Sampled,
            MipLevels: (uint)uploadLevels);
        GpuImage image = device.CreateImage(description, texture.Name);
        try
        {
            var regions = new ImageRegion[uploadLevels];
            if (texture.IsPacked)
            {
                for (int dest = 0; dest < regions.Length; dest++)
                {
                    int src = dest + skip;
                    regions[dest] = Region((ulong)texture.LevelOffsets[src], dest, src, texture);
                }

                device.UploadImage(image, texture.Texels.Span, regions, ImageState.ShaderRead);
                return image;
            }

            long total = 0;
            for (int src = skip; src < texture.LevelCount; src++)
            {
                total += texture.Mips[src].Length;
            }

            byte[] blob = new byte[total];
            ulong offset = 0;
            for (int dest = 0; dest < regions.Length; dest++)
            {
                int src = dest + skip;
                texture.Mips[src].CopyTo(blob, (int)offset);
                regions[dest] = Region(offset, dest, src, texture);
                offset += (ulong)texture.Mips[src].Length;
            }

            device.UploadImage(image, blob, regions, ImageState.ShaderRead);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static ImageRegion Region(ulong offset, int destLevel, int sourceLevel, TextureData texture) =>
        new(offset, (uint)destLevel, 0, (uint)Math.Max(1, texture.Width >> sourceLevel), (uint)Math.Max(1, texture.Height >> sourceLevel));
}
