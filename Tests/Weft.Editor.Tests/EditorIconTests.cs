using System.Collections.Generic;
using System.Linq;
using Weft.Host;
using Weft.Platform;
using Xunit;

namespace Weft.Editor.Tests;

public class EditorIconTests
{
    [Fact]
    public void TheEmbeddedImagesAreSquareRgbaOfTheExpectedSizes()
    {
        IReadOnlyList<WindowIconImage> images = EngineIcon.Load();

        Assert.Equal(EngineIcon.Sizes, images.Select(i => i.Width));
        Assert.Equal(256, images[0].Width);
        foreach (WindowIconImage image in images)
        {
            Assert.Equal(image.Width, image.Height);
            Assert.Equal(image.Width * image.Height * 4, image.Rgba.Length);
        }
    }

    [Fact]
    public void TheMarkIsTheCompactOneAWhiteGlyphOnBlack()
    {
        WindowIconImage image = EngineIcon.Load()[0];

        // Variant B is a black square with a white glyph: opaque everywhere, black in the corner, and a good part of the middle white.
        Assert.All(Enumerable.Range(0, image.Width * image.Height), i => Assert.Equal(255, image.Rgba[(i * 4) + 3]));
        Assert.Equal(0, image.Rgba[0]);
        int white = Enumerable.Range(0, image.Width * image.Height).Count(i => image.Rgba[i * 4] > 200);
        Assert.InRange(white, image.Width * image.Height / 10, image.Width * image.Height / 2);
    }
}
