using System.Numerics;
using JetBrains.Annotations;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedPhysicsSystem
{
    [Dependency] private IGameTiming _gameTiming = default!;

    /// <summary>
    /// Gets the linear velocity of a particular body at the specified point.
    /// </summary>
    [Pure]
    [PublicAPI]
    public Vector2 GetLinearVelocity(
        EntityUid uid,
        Vector2 point,
        PhysicsComponent? component = null,
        TransformComponent? xform = null)
    {
        if (!PhysicsQuery.Resolve(uid, ref component))
            return Vector2.Zero;

        if (!XformQuery.Resolve(uid, ref xform))
            return Vector2.Zero;

        var velocity = component.LinearVelocity;
        var matrix = _transform.GetPhysicsPlaneMatrix(uid);
        var angVelocity = Vector2.TransformNormal(Vector2Helpers.Cross(component.AngularVelocity, point - component.LocalCenter), matrix);
        return velocity + angVelocity;
    }

    /// <summary>
    ///     This is the total rate of change of the coordinate's map position.
    /// </summary>
    [Pure]
    [PublicAPI]
    public Vector2 GetMapLinearVelocity(EntityCoordinates coordinates)
    {
        if (!coordinates.IsValid(EntityManager))
            return Vector2.Zero;

        var plane = _transform.GetPhysicsPlane(coordinates.EntityId);
        var world = _transform.ToMapCoordinates(coordinates).Position;
        return GetAncestorVelocities(coordinates.EntityId, plane,
            _transform.GetPhysicsPlaneFrame(plane).ProjectPoint(world)).Linear;
    }

    /// <summary>
    ///     This is the total rate of change of the entity's map-position, resulting from the linear and angular
    ///     velocities of this entity and any parents.
    /// </summary>
    /// <remarks>
    ///     Use <see cref="GetMapVelocities"/> if you need linear and angular at the same time.
    /// </remarks>
    [Pure]
    [PublicAPI]
    public Vector2 GetMapLinearVelocity(
        EntityUid uid,
        PhysicsComponent? component = null,
        TransformComponent? xform = null)
    {
        return GetMapVelocities(uid, component, xform).Item1;
    }

    /// <summary>
    /// Get the body's total angular velocity. This is the rate of change of the entity's world rotation.
    /// </summary>
    /// <remarks>
    /// Consider using <see cref="GetMapVelocities"/> if you need linear and angular at the same time.
    /// </remarks>
    [Pure]
    [PublicAPI]
    public float GetMapAngularVelocity(
        EntityUid uid,
        PhysicsComponent? component = null,
        TransformComponent? xform = null)
    {
        if (!XformQuery.Resolve(uid, ref xform))
            return 0f;

        PhysicsQuery.Resolve(uid, ref component, false);

        var angularVelocity = component?.AngularVelocity ?? 0;

        var plane = _transform.GetPhysicsPlane(uid);
        while (uid != plane && xform.ParentUid != plane && xform.ParentUid.IsValid())
        {
            if (PhysicsQuery.TryGetComponent(xform.ParentUid, out var body))
                angularVelocity += body.AngularVelocity;

            xform = XformQuery.GetComponent(xform.ParentUid);
        }

        return angularVelocity;
    }

    /// <summary>
    /// Gets the linear and angular velocity for this entity in map terms.
    /// </summary>
    [Pure]
    [PublicAPI]
    public (Vector2, float) GetMapVelocities(
        EntityUid uid,
        PhysicsComponent? component = null,
        TransformComponent? xform = null)
    {
        if (!XformQuery.Resolve(uid, ref xform))
            return (Vector2.Zero, 0);

        PhysicsQuery.Resolve(uid, ref component, false);

        var plane = _transform.GetPhysicsPlane(uid);
        var parents = uid == plane ? default : GetAncestorVelocities(xform.ParentUid, plane, _transform.GetPhysicsPlaneMatrix(uid).Translation);
        return (parents.Linear + (component?.LinearVelocity ?? Vector2.Zero), parents.Angular + (component?.AngularVelocity ?? 0));
    }

    private (Vector2 Linear, float Angular) GetAncestorVelocities(EntityUid parent, EntityUid plane, Vector2 point)
    {
        var linear = Vector2.Zero;
        var angular = 0f;
        while (parent.IsValid() && parent != plane && XformQuery.TryGetComponent(parent, out var xform))
        {
            if (PhysicsQuery.TryGetComponent(parent, out var body))
            {
                var center = Vector2.Transform(body.LocalCenter, _transform.GetPhysicsPlaneMatrix(parent));
                linear += body.LinearVelocity + Vector2Helpers.Cross(body.AngularVelocity, point - center);
                angular += body.AngularVelocity;
            }
            parent = xform.ParentUid;
        }
        return (linear, angular);
    }

    private void HandleParentChangeVelocity(EntityUid uid, PhysicsComponent physics, EntityUid oldParent, TransformComponent xform)
    {
        // If parent changed due to state handling, don't modify velocities. The physics comp state will take care of itself..
        if (_gameTiming.ApplyingState)
            return;

        if (physics.LifeStage != ComponentLifeStage.Running)
            return;

        if (physics.BodyType == BodyType.Static || xform.MapID == MapId.Nullspace || !physics.CanCollide)
            return;

        // When transferring bodies, we will preserve map angular and linear velocities. For this purpose, we simply
        // modify the velocities so that the map value remains unchanged.

        // TODO currently this causes issues when the parent changes due to teleportation or something like that. Though
        // I guess the question becomes, what do you do with conservation of momentum in that case. I guess its the job
        // of the teleporter to select a velocity at the after the parent has changed.

        FixturesComponent? manager = null;

        // for the new velocities (that need to be updated), we can just use the existing function:
        var (newLinear, newAngular) = GetMapVelocities(uid, physics, xform);

        // for the old velocities, we need to re-implement this function while using the old parent and old local position:
        if (oldParent == EntityUid.Invalid)
        {
            // no previous parent --> simple
            // Old velocity + (old velocity - new velocity)
            SetLinearVelocity(uid, physics.LinearVelocity * 2 - newLinear, manager: manager, body: physics);
            SetAngularVelocity(uid, physics.AngularVelocity * 2 - newAngular, manager: manager, body: physics);
            return;
        }

        var oldPlane = _transform.GetPhysicsPlane(oldParent);
        var newPlane = _transform.GetPhysicsPlane(uid);
        if (oldPlane != newPlane)
        {
            // A transfer starts an independent simulation. Normal momentum cannot be represented in the destination.
            SetLinearVelocity(uid, Vector2.Zero, manager: manager, body: physics);
            SetAngularVelocity(uid, 0, manager: manager, body: physics);
            return;
        }

        var point = _transform.GetPhysicsPlaneMatrix(uid).Translation;
        var parents = GetAncestorVelocities(oldParent, oldPlane, point);
        var oldLinear = physics.LinearVelocity + parents.Linear;
        var oldAngular = physics.AngularVelocity + parents.Angular;
        // Finally we can update the Velocities. linear velocity is already in terms of map-coordinates, so no
        // world-rotation is required
        SetLinearVelocity(uid, physics.LinearVelocity + oldLinear - newLinear, manager: manager, body: physics);
        SetAngularVelocity(uid, physics.AngularVelocity + oldAngular - newAngular, manager: manager, body: physics);
    }
}
