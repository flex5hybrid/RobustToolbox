using System;
using System.Numerics;

namespace Robust.Shared.Maths;

/// <summary>A rigid, embedded 2D coordinate frame. Box2D distances are measured in world units.</summary>
public readonly record struct PhysicsPlaneFrame(Vector3 Origin, Quaternion Orientation)
{
    public static PhysicsPlaneFrame Identity => new(Vector3.Zero, Quaternion.Identity);

    public Matrix4x4 WorldFromPlane => SpatialMath.CreateTransform(Origin, Orientation, Vector3.One);
    public Matrix4x4 PlaneFromWorld => SpatialMath.CreateInverseTransform(Origin, Orientation, Vector3.One);

    public bool TryProjectPoint(Vector3 world, out Vector2 point)
        => SpatialMath.TryGetTileSurfacePoint(PlaneFromWorld, world, out point);

    public Vector2 ProjectPoint(Vector3 world)
        => TryProjectPoint(world, out var point) ? point : throw new ArgumentException("Point lies outside the Box2D plane.", nameof(world));

    public Vector3 LiftPoint(Vector2 local) => Origin + LiftVector(local);

    public Vector2 ProjectVector(Vector3 world)
    {
        var local = Vector3.Transform(world, Quaternion.Conjugate(SpatialMath.Normalize(Orientation)));
        if (MathF.Abs(local.Z) > 0.00001f * MathF.Max(1f, world.Length()))
            throw new ArgumentException("Vector has a nonzero component normal to the Box2D plane.", nameof(world));
        return local.XY();
    }

    public Vector3 LiftVector(Vector2 local) => Orientation.Rotate(local.WithZ());

    public Matrix3x2 GetPlanarMatrix(Matrix4x4 entityWorld)
        => SpatialMath.RequireMapPlane(entityWorld * PlaneFromWorld);

    /// <summary>Box2D fixture sizes belong to their shapes. Its transforms support translations and rotations.</summary>
    public static Angle GetRigidAngle(Matrix3x2 pose)
    {
        var x = new Vector2(pose.M11, pose.M12);
        var y = new Vector2(pose.M21, pose.M22);
        if (MathF.Abs(x.LengthSquared() - 1f) > 0.0001f || MathF.Abs(y.LengthSquared() - 1f) > 0.0001f ||
            MathF.Abs(Vector2.Dot(x, y)) > 0.0001f || pose.GetDeterminant() <= 0f)
            throw new NotSupportedException("Box2D requires a rigid pose. Specify dimensions on the fixture shape.");
        return new Angle(MathF.Atan2(x.Y, x.X));
    }
}

