using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.Client.Graphics;

/// <summary>Maps a pixel of a completed render target back into the map drawn there.</summary>
internal readonly record struct ViewportInputProjection(MapId Map, Matrix3x2 PixelToWorld)
{
    public static ViewportInputProjection FromView(MapId map, Vector2i size, Matrix3x2 view)
    {
        if (!Matrix3x2.Invert(view, out var inverse))
            return default;

        var pixelToView = Matrix3x2.CreateTranslation(-((Vector2) size) / 2f)
            * Matrix3x2.CreateScale(1f / EyeManager.PixelsPerMeter, -1f / EyeManager.PixelsPerMeter);
        return new ViewportInputProjection(map, pixelToView * inverse);
    }

    public MapCoordinates Project(Vector2 pixel, MapId currentMap)
    {
        return currentMap == Map && Map != MapId.Nullspace
            ? new MapCoordinates(Vector2.Transform(pixel, PixelToWorld), Map)
            : default;
    }
}
