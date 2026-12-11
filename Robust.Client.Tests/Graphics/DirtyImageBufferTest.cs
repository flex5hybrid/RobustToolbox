using System.Runtime.InteropServices;
using NUnit.Framework;
using Robust.Client.Graphics;
using Robust.Shared.Maths;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;
using Color = Robust.Shared.Maths.Color;

namespace Robust.Client.Tests.Graphics;

public sealed class DirtyImageBufferTest
{
    [Test]
    public void AccumulatesPaintsAndRetriesOnlyDirtyPixels()
    {
        using var buffer = new DirtyImageBuffer();
        using var texture = new RecordingTexture((8, 6));
        var pixels = new Rgba32[48];
        var full = new UIBox2i(Vector2i.Zero, texture.Size);
        buffer.Update(texture.Size, pixels, []);
        buffer.Upload(texture);
        Assert.That(texture.LastRegion, Is.EqualTo(full));

        Array.Fill(pixels, new Rgba32(1, 2, 3, 4));
        buffer.Update(texture.Size, pixels, [new UIBox2i(3, 2, 4, 3)]);
        Array.Fill(pixels, new Rgba32(5, 6, 7, 8));
        buffer.Update(texture.Size, pixels, [new UIBox2i(5, 4, 6, 5), new UIBox2i(9, 9, 10, 10)]);
        texture.Fail = true;
        Assert.Throws<InvalidOperationException>(() => buffer.Upload(texture));
        texture.Fail = false;
        buffer.Upload(texture);
        Assert.That(texture.LastRegion, Is.EqualTo(new UIBox2i(3, 2, 6, 5)));
        Assert.That(texture.Pixels[2 * 8 + 3], Is.EqualTo(new Rgba32(1, 2, 3, 4)));
        Assert.That(texture.Pixels[4 * 8 + 5], Is.EqualTo(new Rgba32(5, 6, 7, 8)));
        Assert.That(texture.Pixels[3 * 8 + 4], Is.EqualTo(default(Rgba32)));
        buffer.Upload(texture);
        Assert.That(texture.Uploads, Is.EqualTo(2));
    }

    [Test]
    public void ResizeAndLatePaintHaveSeparateLifetimes()
    {
        using var buffer = new DirtyImageBuffer();
        using var old = new RecordingTexture((8, 6));
        using var current = new RecordingTexture((5, 4));
        buffer.Update(old.Size, new Rgba32[48], []);
        buffer.Upload(old);

        var pixels = Enumerable.Repeat(new Rgba32(4, 3, 2, 1), 20).ToArray();
        buffer.Update(current.Size, pixels, [new UIBox2i(2, 1, 3, 2)]);
        buffer.Upload(old);
        Assert.That(old.Uploads, Is.EqualTo(1));
        buffer.Upload(current);
        Assert.That(current.LastRegion, Is.EqualTo(new UIBox2i(Vector2i.Zero, current.Size)));
        Assert.That(current.Pixels, Is.EqualTo(pixels));
        buffer.Dispose();
        buffer.Update(old.Size, new Rgba32[48], []);
        buffer.Upload(old);
        Assert.That(old.Uploads, Is.EqualTo(1));
        Assert.That(buffer.Size, Is.EqualTo(Vector2i.Zero));
    }

    [Test]
    public void SmallDamageOnFullHdSurfaceUploadsOnlyChangedRegion()
    {
        using var buffer = new DirtyImageBuffer();
        using var texture = new RecordingTexture((1920, 1080));
        var pixels = new Rgba32[1920 * 1080];
        buffer.Update(texture.Size, pixels, []);
        buffer.Upload(texture);
        Assert.That(texture.LastRegion.Width * texture.LastRegion.Height * 4, Is.EqualTo(8_294_400));
        var damage = UIBox2i.FromDimensions(123, 456, 32, 24);
        buffer.Update(texture.Size, pixels, [damage]);
        buffer.Upload(texture);
        Assert.That(texture.LastRegion, Is.EqualTo(damage));
        Assert.That(texture.LastRegion.Width * texture.LastRegion.Height * 4, Is.EqualTo(3_072));
    }

    private sealed class RecordingTexture(Vector2i size) : OwnedTexture(size)
    {
        public readonly Rgba32[] Pixels = new Rgba32[size.X * size.Y];
        public UIBox2i LastRegion;
        public int Uploads;
        public bool Fail;

        public override void SetSubImage<T>(Vector2i topLeft, Image<T> sourceImage, in UIBox2i sourceRegion)
        {
            if (Fail)
                throw new InvalidOperationException();

            Assert.That(topLeft, Is.EqualTo(sourceRegion.TopLeft));
            for (var y = sourceRegion.Top; y < sourceRegion.Bottom; y++)
            {
                var row = MemoryMarshal.Cast<T, Rgba32>(sourceImage.DangerousGetPixelRowMemory(y).Span);
                row.Slice(sourceRegion.Left, sourceRegion.Width).CopyTo(Pixels.AsSpan(y * Width + topLeft.X));
            }
            LastRegion = sourceRegion;
            Uploads++;
        }

        public override void SetSubImage<T>(Vector2i topLeft, Vector2i size, ReadOnlySpan<T> buffer) => throw new NotSupportedException();
        public override Color GetPixel(int x, int y) => throw new NotSupportedException();
    }
}
