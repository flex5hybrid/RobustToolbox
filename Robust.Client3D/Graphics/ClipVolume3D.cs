using System;
using System.Numerics;
using Robust.Shared.Maths;

namespace Robust.Client3D.Graphics;

/// <summary>Conservative OpenGL clip tests. System.Numerics multiplies row vectors.</summary>
internal readonly struct ClipVolume3D
{
    private readonly Vector4 _left, _right, _top, _bottom, _near, _far;

    public ClipVolume3D(in Matrix4x4 viewProjection)
    {
        ref readonly var m = ref viewProjection;
        var x = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var y = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var z = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var w = new Vector4(m.M14, m.M24, m.M34, m.M44);
        _left = w + x;
        _right = w - x;
        _bottom = w + y;
        _top = w - y;
        _near = w + z;
        _far = w - z;
    }

    public bool MayDraw(in Box3 bounds)
    {
        var c = new Vector4(bounds.Center, 1);
        var h = new Vector4(bounds.Size * 0.5f, 0);
        return !Outside(_left, c, h) && !Outside(_right, c, h) &&
               !Outside(_top, c, h) && !Outside(_bottom, c, h) &&
               !Outside(_near, c, h) && !Outside(_far, c, h);
    }

    private static bool Outside(Vector4 plane, Vector4 center, Vector4 halfSize)
    {
        // Keep touching boxes. Inflate for rounding when large terms nearly cancel.
        var normal = Vector4.Abs(plane);
        var margin = 1e-5f * (1 + Vector4.Dot(normal, Vector4.Abs(center) + halfSize));
        return Vector4.Dot(plane, center) + Vector4.Dot(normal, halfSize) < -margin;
    }
}
