using System;
using Robust.Shared.Maths;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;

namespace Robust.Client.Graphics;

/// <summary>Retains the latest CPU surface and uploads damage accumulated since the last successful draw.</summary>
internal sealed class DirtyImageBuffer : IDisposable
{
    private readonly object _sync = new();
    private Image<Rgba32>? _image;
    private UIBox2i? _dirty;
    private bool _disposed;

    public Vector2i Size
    {
        get
        {
            lock (_sync)
                return _image == null ? Vector2i.Zero : new Vector2i(_image.Width, _image.Height);
        }
    }

    public void Update(Vector2i size, ReadOnlySpan<Rgba32> pixels, ReadOnlySpan<UIBox2i> dirtyRects)
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            if (size.X <= 0 || size.Y <= 0 || pixels.Length != checked(size.X * size.Y))
                throw new ArgumentOutOfRangeException(nameof(size));

            var full = new UIBox2i(Vector2i.Zero, size);
            if (_image == null || size.X != _image.Width || size.Y != _image.Height)
            {
                var image = Image.LoadPixelData<Rgba32>(pixels, size.X, size.Y);
                _image?.Dispose();
                _image = image;
                _dirty = full;
                return;
            }

            foreach (var bounds in dirtyRects)
            {
                if (full.Intersection(bounds) is not { Width: > 0, Height: > 0 } region)
                    continue;

                for (var y = region.Top; y < region.Bottom; y++)
                {
                    pixels.Slice(y * size.X + region.Left, region.Width)
                        .CopyTo(_image.DangerousGetPixelRowMemory(y).Span[region.Left..]);
                }
                _dirty = _dirty is { } previous
                    ? new UIBox2i(Vector2i.ComponentMin(previous.TopLeft, region.TopLeft),
                        Vector2i.ComponentMax(previous.BottomRight, region.BottomRight))
                    : region;
            }
        }
    }

    public void Upload(OwnedTexture texture)
    {
        lock (_sync)
        {
            if (_dirty is not { } region || _image == null || texture.Width != _image.Width || texture.Height != _image.Height)
                return;

            texture.SetSubImage(region.TopLeft, _image, region);
            _dirty = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _image?.Dispose();
            _image = null;
            _dirty = null;
        }
    }
}
