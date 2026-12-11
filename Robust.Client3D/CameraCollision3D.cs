using System;
using System.Numerics;
using Robust.Shared.Maths;
using Robust.Shared3D;

namespace Robust.Client3D;

internal static class CameraCollision3D
{
    internal static float ResolveDistance(Vector3 target, Vector3 direction, float desiredDistance,
        StaticCollisionIndex3D collisionBounds)
    {
        return collisionBounds.TryRayCast(new Ray3(target, direction), desiredDistance, out var hit)
            ? MathF.Min(desiredDistance, MathF.Max(0.4f, hit - 0.08f))
            : desiredDistance;
    }
}
