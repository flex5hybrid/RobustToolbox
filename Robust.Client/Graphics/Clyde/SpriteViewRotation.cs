using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Robust.Shared.Maths;

namespace Robust.Client.Graphics.Clyde;

/// <summary>
/// Holds the rotation of one viewport preparation pass. The arithmetic matches <see cref="Angle.RotateVec"/>.
/// </summary>
internal readonly struct SpriteViewRotation
{
    private readonly bool _identity;
    private readonly double _sin;
    private readonly double _cos;

    public SpriteViewRotation(Angle angle)
    {
        _identity = angle.Theta == 0;
        _sin = _identity ? 0 : Math.Sin(angle.Theta);
        _cos = _identity ? 1 : Math.Cos(angle.Theta);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector2 Rotate(in Vector2 vector)
    {
        if (_identity)
            return vector;

        return new Vector2(
            (float) (_cos * vector.X - _sin * vector.Y),
            (float) (_sin * vector.X + _cos * vector.Y));
    }
}
