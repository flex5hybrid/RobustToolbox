using System.Numerics;

namespace Robust.Shared.Maths;

/// <summary>
/// A complete three-dimensional local transform.
/// </summary>
public readonly record struct SpatialTransform(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    public static readonly SpatialTransform Identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    public Matrix4x4 Matrix => SpatialMath.CreateTransform(Position, Rotation, Scale);

    public Matrix4x4 InverseMatrix => SpatialMath.CreateInverseTransform(Position, Rotation, Scale);

    /// <summary>
    /// Expresses an affine world transform in a new parent's local space while preserving orientation.
    /// A rotated, non-uniformly scaled hierarchy can require shear, which a local TRS cannot represent.
    /// </summary>
    public static bool TryRelativeTo(Matrix4x4 world, Quaternion worldRotation,
        Matrix4x4 newParentInverse, Quaternion newParentRotation, out SpatialTransform local)
    {
        local = default;
        var matrix = world * newParentInverse;
        var rotation = SpatialMath.RelativeTo(worldRotation, newParentRotation);
        var basis = matrix * Matrix4x4.CreateFromQuaternion(Quaternion.Conjugate(rotation));
        var scale = new Vector3(basis.M11, basis.M22, basis.M33);
        if (!IsValidScale(scale) ||
            !CloseToZero(basis.M12, basis.M13, scale.X) ||
            !CloseToZero(basis.M21, basis.M23, scale.Y) ||
            !CloseToZero(basis.M31, basis.M32, scale.Z) ||
            !float.IsFinite(matrix.M41) || !float.IsFinite(matrix.M42) || !float.IsFinite(matrix.M43))
            return false;

        local = new SpatialTransform(matrix.Translation, rotation, scale);
        return true;
    }

    private static bool CloseToZero(float a, float b, float axisScale)
    {
        var tolerance = 0.00001f * System.MathF.Abs(axisScale);
        return System.MathF.Abs(a) <= tolerance && System.MathF.Abs(b) <= tolerance;
    }

    public static bool IsValidScale(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) &&
        value.X != 0f && value.Y != 0f && value.Z != 0f;

    public Vector3 TransformPoint(Vector3 point)
    {
        return Vector3.Transform(point, Matrix);
    }

    public Vector3 InverseTransformPoint(Vector3 point)
    {
        return Vector3.Transform(point, InverseMatrix);
    }
}
