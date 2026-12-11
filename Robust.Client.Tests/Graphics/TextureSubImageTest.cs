using NUnit.Framework;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Maths;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Robust.Client.Tests.Graphics;

public sealed class TextureSubImageTest
{
    [Test]
    public void NonOriginRegionUsesSourceRowsAndFlipsForGl()
    {
        using var image = new Image<L8>(6, 5);
        for (var y = 0; y < image.Height; y++)
        for (var x = 0; x < image.Width; x++)
            image[x, y] = new L8((byte) (y * 10 + x));

        var region = new UIBox2i(2, 2, 5, 5);
        Clyde.ValidateSubImageRegion(image.Width, image.Height, region);
        var packed = new L8[9];
        Clyde.FlipCopySubRegion(region, image, packed);
        Assert.That(packed.Select(pixel => pixel.PackedValue), Is.EqualTo(new byte[] { 42, 43, 44, 32, 33, 34, 22, 23, 24 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Clyde.ValidateSubImageRegion(6, 5, new UIBox2i(2, 2, 7, 4)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Clyde.ValidateSubImageRegion(6, 5, new UIBox2i(2, 2, 4, 6)));
    }
}
