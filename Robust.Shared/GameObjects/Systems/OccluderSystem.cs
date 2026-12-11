using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.ComponentTrees;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Shapes;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Utility;

namespace Robust.Shared.GameObjects;
public abstract partial class OccluderSystem : ComponentTreeSystem<OccluderTreeComponent, OccluderComponent>
{
    public const float MaxRaycastRange = 100f;

    [Dependency] private FixtureSystem _fixtureSystem = default!;

    [Dependency] private EntityQuery<OccluderComponent> _occluderQuery;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery;

    private readonly List<RayCastResults> _raycastResults = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<OccluderComponent, ComponentInit>(OnCompInit);
        SubscribeLocalEvent<OccluderComponent, AfterAutoHandleStateEvent>(OnAfterAutoHandleState);
    }

    private void OnCompInit(EntityUid uid, OccluderComponent comp, ComponentInit args)
    {
        UpdatePolygonCache(comp);
    }

    private void OnAfterAutoHandleState(EntityUid uid, OccluderComponent comp, ref AfterAutoHandleStateEvent args)
    {
        UpdatePolygonCache(comp);
        QueueTreeUpdate(uid, comp);
        OnOccluderAfterAutoHandleState(uid, comp, ref args);
    }

    protected virtual void OnOccluderAfterAutoHandleState(EntityUid uid, OccluderComponent comp, ref AfterAutoHandleStateEvent args)
    {
    }

    #region Component Tree Overrides
    protected override bool DoFrameUpdate => true;
    protected override bool DoTickUpdate => true;

    // this system relies on the assumption that all occluders are parented directly to a grid or map.
    // if this ever changes, this will make server move events very expensive.
    protected override bool Recursive => false;

    protected override Box2 ExtractAabb(in ComponentTreeEntry<OccluderComponent> entry, in Matrix3x2 pose, in Matrix3x2 planeToTree)
        => pose.TransformBox(entry.Component.LocalBounds);

    protected override Box2 ExtractAabb(in ComponentTreeEntry<OccluderComponent> entry, Vector2 pos, Angle rot)
        => new Box2Rotated(entry.Component.LocalBounds.Translated(pos), rot, pos).CalcBoundingBox();
    #endregion

    #region Setters
    public virtual void SetPolygon(EntityUid uid, Vector2[]? polygon, OccluderComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return;

        comp.PolygonArray = polygon ??
        [
            new(-0.5f, 0.5f),
            new(0.5f, 0.5f),
            new(0.5f, -0.5f),
            new(-0.5f, -0.5f),
        ];
        UpdatePolygonCache(comp);
        Dirty(uid, comp);

        if (comp.TreeUid != null)
            QueueTreeUpdate(uid, comp);
    }

    public virtual void SetEnabled(EntityUid uid, bool enabled, OccluderComponent? comp = null, MetaDataComponent? meta = null)
    {
        if (!Resolve(uid, ref comp, false) || enabled == comp.Enabled)
            return;

        comp.Enabled = enabled;
        Dirty(uid, comp, meta);
        QueueTreeUpdate(uid, comp);
    }
    #endregion

    protected override void OnCompStartup(EntityUid uid, OccluderComponent component, ComponentStartup args)
    {
        UpdatePolygonCache(component);
        base.OnCompStartup(uid, component, args);
    }

    private static void UpdatePolygonCache(OccluderComponent occluder)
    {
        occluder.LocalBounds = CalculateLocalBounds(occluder.Polygon);
        occluder.CachedShape = occluder.Polygon.Length >= 3 ? new Polygon(occluder.PolygonArray) : default;
    }

    #region InRangeUnoccluded

    /// <summary>
    /// Returns true if two points are within the specified range and there are no occluders between them that aren't
    /// ignored by the predicate.
    /// </summary>
    public bool InRangeUnoccluded<TState>(
        MapCoordinates origin,
        MapCoordinates other,
        float range,
        TState state,
        Func<Entity<OccluderComponent, TransformComponent>, TState, bool> ignore)
        => MapSystem.TryGetMap(origin.MapId, out var map) &&
            InRangeUnoccluded(map.Value, origin, other, range, state, ignore);

    public bool InRangeUnoccluded<TState>(EntityUid plane, MapCoordinates origin, MapCoordinates other, float range,
        TState state, Func<Entity<OccluderComponent, TransformComponent>, TState, bool> ignore)
    {
        if (!GetRay(plane, origin, other, range, out var length, out var ray, out var result))
            return result;

        IntersectRay(_raycastResults, origin.MapId, plane, ray, length);
        foreach (var rayResult in _raycastResults)
        {
            if (!_occluderQuery.TryComp(rayResult.HitEntity, out var occluder) ||
                !_xformQuery.TryComp(rayResult.HitEntity, out var xform))
            {
                return false;
            }

            if (!ignore(new Entity<OccluderComponent, TransformComponent>(rayResult.HitEntity, occluder, xform), state))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true if two points are within the specified range and there are no occluders between them.
    /// </summary>
    /// <param name="ignoreTouching">If true, this will ignore occluders that contain the start or end point.</param>
    public bool InRangeUnoccluded(MapCoordinates origin, MapCoordinates other, float range, bool ignoreTouching)
        => MapSystem.TryGetMap(origin.MapId, out var map) && InRangeUnoccluded(map.Value, origin, other, range, ignoreTouching);

    /// <summary>Checks two entity-relative points only when they belong to the same planar world.</summary>
    public bool InRangeUnoccluded(EntityCoordinates origin, EntityCoordinates other, float range, bool ignoreTouching)
    {
        var plane = XformSystem.GetPhysicsPlane(origin.EntityId);
        return plane.IsValid() && plane == XformSystem.GetPhysicsPlane(other.EntityId) &&
               InRangeUnoccluded(plane, XformSystem.ToMapCoordinates(origin), XformSystem.ToMapCoordinates(other), range, ignoreTouching);
    }

    public bool InRangeUnoccluded(EntityUid plane, MapCoordinates origin, MapCoordinates other, float range, bool ignoreTouching)
    {
        if (!GetRay(plane, origin, other, range, out var length, out var ray, out var result))
            return result;

        IntersectRay(_raycastResults, origin.MapId, plane, ray, length);
        foreach (var rayResult in _raycastResults)
        {
            if (!ignoreTouching)
                return false;

            if (!_occluderQuery.TryComp(rayResult.HitEntity, out var occluder) ||
                !_xformQuery.TryComp(rayResult.HitEntity, out var xform))
            {
                return false;
            }

            if (ContainsPoint(occluder, xform, origin.Position) ||
                ContainsPoint(occluder, xform, other.Position))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private bool GetRay(EntityUid plane, MapCoordinates origin, MapCoordinates other, float range, out float length, out Ray ray, out bool result)
    {
        ray = default;
        length = default;
        result = false;
        if (other.MapId != origin.MapId || other.MapId == MapId.Nullspace ||
            !_xformQuery.TryComp(plane, out var planeTransform) || planeTransform.MapID != origin.MapId ||
            XformSystem.GetPhysicsPlane(plane) != plane)
            return false;

        var frame = XformSystem.GetPhysicsPlaneFrame(plane);
        if (!frame.TryProjectPoint(origin.Position, out var start) || !frame.TryProjectPoint(other.Position, out var end))
            return false;

        var dir = end - start;
        length = dir.Length();
        if (MathHelper.CloseTo(length, 0))
        {
            result = true;
            return false;
        }

        var normalized = dir / length;

        if (range > 0f && length > range + 0.01f)
            return false;

        if (length > MaxRaycastRange)
        {
            Log.Warning($"{nameof(InRangeUnoccluded)} check performed over extreme range. Limiting range.");
            length = MaxRaycastRange;
        }

        ray = new Ray(start, normalized);
        return true;
    }

    public bool ContainsPoint(OccluderComponent occluder, TransformComponent xform, Vector2 point)
    {
        var local = Vector2.Transform(point, XformSystem.GetInvPhysicsPlaneMatrix(xform.Owner));
        return ContainsLocalPoint(occluder, local);
    }

    public bool ContainsPoint(OccluderComponent occluder, TransformComponent xform, Vector3 world)
    {
        return SpatialMath.TryGetTileSurfacePoint(XformSystem.GetInvWorldMatrix(xform), world, out var local) &&
               ContainsLocalPoint(occluder, local);
    }

    private bool ContainsLocalPoint(OccluderComponent occluder, Vector2 point)
    {
        ref readonly var polygon = ref occluder.CachedShape;
        return occluder.LocalBounds.Contains(point) && polygon.VertexCount >= 3 &&
               _fixtureSystem.TestPoint(polygon, Physics.Transform.Empty, point);
    }

    private static Box2 CalculateLocalBounds(ReadOnlySpan<Vector2> polygon)
    {
        var bounds = new Box2(polygon[0], polygon[0]);
        for (var i = 1; i < polygon.Length; i++)
        {
            bounds = bounds.ExtendToContain(polygon[i]);
        }

        return bounds;
    }
    #endregion
}
