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
}
