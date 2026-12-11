using System.Numerics;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;

namespace Robust.Shared.GameObjects;

public abstract partial class SharedTransformSystem
{
    /// <summary>Identity of the nearest Box2D plane ancestor, falling back to the owning map.</summary>
    public EntityUid GetPhysicsPlane(EntityUid uid)
    {
        if (!XformQuery.TryGetComponent(uid, out var xform))
            return EntityUid.Invalid;
        var map = xform.MapUid ?? EntityUid.Invalid;
        while (uid.IsValid())
        {
            if (uid == map || HasComp<PhysicsPlaneComponent>(uid))
                return uid;
            uid = xform.ParentUid;
            if (!XformQuery.TryGetComponent(uid, out xform))
                break;
        }
        return map;
    }

    public PhysicsPlaneFrame GetPhysicsPlaneFrame(EntityUid plane)
    {
        var (origin, orientation) = GetWorldPositionRotation(plane);
        return new PhysicsPlaneFrame(origin, orientation);
    }

    public Matrix3x2 GetPhysicsPlaneMatrix(EntityUid uid)
    {
        var plane = GetPhysicsPlane(uid);
        var frame = plane.IsValid() ? GetPhysicsPlaneFrame(plane) : PhysicsPlaneFrame.Identity;
        return frame.GetPlanarMatrix(GetWorldMatrix(uid));
    }

    public (Vector2 Position, Angle Rotation) GetPhysicsPlanePose(EntityUid uid)
    {
        var matrix = GetPhysicsPlaneMatrix(uid);
        return (matrix.Translation, matrix.Rotation());
    }

    public bool TryGetPhysicsPlaneMatrix(EntityUid uid, out Matrix3x2 matrix)
    {
        matrix = default;
        var plane = GetPhysicsPlane(uid);
        return plane.IsValid() && SpatialMath.TryGetMapPlane(GetWorldMatrix(uid) * GetPhysicsPlaneFrame(plane).PlaneFromWorld, out matrix);
    }

    public Matrix3x2 GetInvPhysicsPlaneMatrix(EntityUid uid)
    {
        var matrix = GetPhysicsPlaneMatrix(uid);
        if (!Matrix3x2.Invert(matrix, out var inverse))
            throw new System.InvalidOperationException("The Box2D plane transform is non-invertible.");
        return inverse;
    }
}

