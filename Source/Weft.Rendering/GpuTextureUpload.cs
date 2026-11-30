using System;
using Weft.Content;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>Puts a <see cref="TextureData"/> in a GPU image.</summary>
internal static class GpuTextureUpload
{
    /// <summary>
    /// Creates the image and uploads every mip level in one go, leaving it readable by shaders. A packed texture (<see cref="TextureData.IsPacked"/>, what a cooked game's file gives) is uploaded from its own
    /// buffer, with a region at each level's offset: no level is copied before the staging buffer. One whose levels are arrays is gathered into one buffer first.
    /// </summary>
    public static GpuImage Upload(GraphicsDevice device, TextureData texture)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(texture);
        var description = new ImageDescription(texture.Format, (uint)texture.Width, (uint)texture.Height, ImageUsage.Sampled, MipLevels: (uint)texture.LevelCount);
        GpuImage image = device.CreateImage(description, texture.Name);
        var regions = new ImageRegion[texture.LevelCount];
        if (texture.IsPacked)
        {
            for (int level = 0; level < regions.Length; level++)
            {
                regions[level] = Region((ulong)texture.LevelOffsets[level], level, texture);
            }

            device.UploadImage(image, texture.Texels.Span, regions, ImageState.ShaderRead);
            return image;
        }

        long total = 0;
        foreach (byte[] mip in texture.Mips)
        {
            total += mip.Length;
        }

        byte[] blob = new byte[total];
        ulong offset = 0;
        for (int level = 0; level < regions.Length; level++)
        {
            texture.Mips[level].CopyTo(blob, (int)offset);
            regions[level] = Region(offset, level, texture);
            offset += (ulong)texture.Mips[level].Length;
        }

        device.UploadImage(image, blob, regions, ImageState.ShaderRead);
        return image;
    }

    private static ImageRegion Region(ulong offset, int level, TextureData texture) =>
        new(offset, (uint)level, 0, (uint)Math.Max(1, texture.Width >> level), (uint)Math.Max(1, texture.Height >> level));
}
