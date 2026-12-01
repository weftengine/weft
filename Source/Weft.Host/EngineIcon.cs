using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Platform;

namespace Weft.Host;

/// <summary>
/// The Weft mark as a window icon: the editor's, and the dev runtime's when the game has none of its own. It is the compact mark (variant B of <c>Docs/contributing/brand.md</c>: the glyph on a black square,
/// without the hairline circle) rendered at <see cref="Sizes"/> and embedded as PNG files, decoded by the content importer's image decoder. An exported game never uses it.
/// </summary>
public static class EngineIcon
{
    /// <summary>The widths and heights, in pixels, of the embedded images (each is square).</summary>
    public static IReadOnlyList<int> Sizes { get; } = [256, 128, 64, 32];

    /// <summary>The images of the icon, the largest first, decoded to RGBA8.</summary>
    /// <exception cref="InvalidDataException">An embedded image is missing or is not what its name says (it cannot be, in a built engine).</exception>
    public static IReadOnlyList<WindowIconImage> Load()
    {
        var images = new List<WindowIconImage>(Sizes.Count);
        foreach (int size in Sizes)
        {
            string name = $"Icons/weft-icon-{size}.png";
            using Stream stream = typeof(EngineIcon).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException($"The embedded icon {name} is missing.");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            TextureData decoded = ImageDecoder.Decode(name, memory.ToArray(), srgb: false, SamplerData.Default, generateMips: false);
            if (decoded.Width != size || decoded.Height != size)
            {
                throw new InvalidDataException($"The embedded icon {name} is {decoded.Width}x{decoded.Height}, not {size}x{size}.");
            }

            images.Add(new WindowIconImage(size, size, decoded.Mips[0]));
        }

        return images;
    }

    /// <summary>Gives <paramref name="window"/> the Weft mark. False when the driver shows no icons; a problem with the images is logged by <see cref="Window.SetIcon(IReadOnlyList{WindowIconImage})"/> and is no reason to stop.</summary>
    public static bool Apply(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return window.SetIcon(Load());
    }
}
