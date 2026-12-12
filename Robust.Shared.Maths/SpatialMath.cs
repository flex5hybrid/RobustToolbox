using System;
using System.Numerics;

namespace Robust.Shared.Maths;

/// <summary>
/// Shared conventions and operations for the engine's three-dimensional coordinate system.
/// </summary>
/// <remarks>
/// Robust uses a right-handed coordinate system: +X is east, +Y is north, and +Z is up.
/// Rotations are unit quaternions and transforms use the row-vector convention used by
/// <see cref="System.Numerics"/>.
/// </remarks>
public static class SpatialMath
{
    public const float QuaternionEqualityTolerance = 0.000001f;

    public static Quaternion Normalize(Quaternion rotation)
    {
        if (rotation.LengthSquared() < float.Epsilon)
            return Quaternion.Identity;

        return Quaternion.Normalize(rotation);
    }

    public static Quaternion FromYaw(Angle yaw)
    {
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float) yaw.Theta);
    }

    public static Angle Yaw(this Quaternion rotation)
    {
        rotation = Normalize(rotation);

        var sin = 2f * (rotation.W * rotation.Z + rotation.X * rotation.Y);
        var cos = 1f - 2f * (rotation.Y * rotation.Y + rotation.Z * rotation.Z);
        return new Angle(MathF.Atan2(sin, cos));
    }

    public static bool EqualsApprox(this Quaternion left, Quaternion right, float tolerance = QuaternionEqualityTolerance)
    {
        left = Normalize(left);
        right = Normalize(right);
        return 1f - MathF.Abs(Quaternion.Dot(left, right)) <= tolerance;
    }

    public static bool EqualsApprox(this Vector3 left, Vector3 right, float tolerance = 0.00001f)
    {
        return Vector3.DistanceSquared(left, right) <= tolerance * tolerance;
    }

    public static Vector3 Rotate(this Quaternion rotation, Vector3 vector)
    {
        return Vector3.Transform(vector, Normalize(rotation));
    }

    public static Vector2 XY(this Vector3 vector)
    {
        return new Vector2(vector.X, vector.Y);
    }

    public static Vector3 WithZ(this Vector2 vector, float z = 0f)
    {
        return new Vector3(vector.X, vector.Y, z);
    }

    /// <summary>
    /// Composes a local orientation with its parent orientation.
    /// </summary>
    public static Quaternion Compose(Quaternion local, Quaternion parent)
    {
        return Normalize(Quaternion.Concatenate(local, parent));
    }

    /// <summary>
    /// Converts a world orientation into the local space of a parent orientation.
    /// </summary>
    public static Quaternion RelativeTo(Quaternion world, Quaternion parent)
    {
        return Normalize(Quaternion.Concatenate(world, Quaternion.Inverse(Normalize(parent))));
    }

    /// <summary>
    /// Restricts an affine transform to the XY plane when the whole plane maps back onto Z = 0.
    /// Used by legacy planar queries whose result type cannot represent a tilted or elevated surface.
    /// </summary>
    public static Matrix3x2 RequireMapPlane(in Matrix4x4 matrix)
    {
        if (!TryGetMapPlane(matrix, out var planar))
            throw new NotSupportedException("A planar map query requires its grid to lie in the map XY plane.");
        return planar;
    }

    public static bool TryGetMapPlane(in Matrix4x4 matrix, out Matrix3x2 planar)
    {
        const float epsilon = 0.000001f;
        var xAxisLength = new Vector2(matrix.M11, matrix.M12).Length();
        var yAxisLength = new Vector2(matrix.M21, matrix.M22).Length();
        planar = new Matrix3x2(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M41, matrix.M42);
        return float.IsFinite(xAxisLength) && float.IsFinite(yAxisLength) && planar.GetDeterminant() != 0 &&
               MathF.Abs(matrix.M13) <= epsilon * xAxisLength &&
               MathF.Abs(matrix.M23) <= epsilon * yAxisLength && MathF.Abs(matrix.M43) <= epsilon;
    }

    /// <summary>Finds a point on a transformed tile surface using a tolerance in world units.</summary>
    public static bool TryGetTileSurfacePoint(in Matrix4x4 inverse, Vector3 world, out Vector2 tilePoint)
    {
        const float planeTolerance = 0.0001f;
        var local = Vector3.Transform(world, inverse);
        var normalLength = new Vector3(inverse.M13, inverse.M23, inverse.M33).Length();
        tilePoint = new Vector2(local.X, local.Y);
        return float.IsFinite(normalLength) && normalLength > 0 &&
               MathF.Abs(local.Z) <= planeTolerance * normalLength;
    }

    /// <summary>The conservative footprint of a zero-thickness local rectangle in the map's XY broadphase.</summary>
    public static Box2 MapFootprint(in Matrix4x4 matrix, in Box2 local)
    {
        var projected = new Matrix3x2(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M41, matrix.M42);
        return projected.TransformBox(local);
    }

    private static Matrix4x4 RotationMatrix(Quaternion rotation)
    {
        var q = Normalize(rotation);
        // Equal magnitudes encode an exact quarter turn. Construct exact basis vectors
        // before composing parent/child matrices so shared tile edges stay coincident.
        if (q.X == 0 && q.Y == 0 && q.Z != 0 && MathF.Abs(q.Z) == MathF.Abs(q.W))
        {
            var direction = q.Z * q.W > 0 ? 1f : -1f;
            return new Matrix4x4(0, direction, 0, 0, -direction, 0, 0, 0,
                0, 0, 1, 0, 0, 0, 0, 1);
        }

        return Matrix4x4.CreateFromQuaternion(q);
    }

    public static Matrix4x4 CreateTransform(Vector3 position, Quaternion rotation, Vector3 scale)
    {
        return Matrix4x4.CreateScale(scale)
               * RotationMatrix(rotation)
               * Matrix4x4.CreateTranslation(position);
    }

    public static Matrix4x4 CreateInverseTransform(Vector3 position, Quaternion rotation, Vector3 scale)
    {
        var inverseScale = new Vector3(1f / scale.X, 1f / scale.Y, 1f / scale.Z);
        return Matrix4x4.CreateTranslation(-position)
               * Matrix4x4.Transpose(RotationMatrix(rotation))
               * Matrix4x4.CreateScale(inverseScale);
    }
}
