using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;

namespace Robust.Shared.GameObjects;

public abstract partial class SharedMapSystem
{
    /// <summary>Enumerates grids whose bounds overlap a Box2 in the specified Box2D plane.</summary>
    public void FindGridsOnPhysicsPlane<TState>(EntityUid plane, Box2 planeBounds, ref TState state,
        GridCallback<TState> callback, bool includeMap = false)
    {
        if (!_xformQuery.TryGetComponent(plane, out var planeXform) || planeXform.MapUid is not {} map)
            return;
        if (includeMap && _gridQuery.TryGetComponent(plane, out var mapGrid) &&
            !callback(plane, mapGrid, ref state))
            return;
        if (!_gridTreeQuery.TryGetComponent(map, out var tree))
            return;

        var footprint = SpatialMath.MapFootprint(_transform.GetPhysicsPlaneFrame(plane).WorldFromPlane, planeBounds).Enlarged(0.0001f);
        var query = (tree, plane, planeBounds, _transform, state, callback);
        tree.Tree.Query(ref query, static (ref (GridTreeComponent tree, EntityUid plane, Box2 bounds, SharedTransformSystem transforms,
            TState state, GridCallback<TState> callback) q, DynamicTree.Proxy proxy) =>
        {
            var data = q.tree.Tree.GetUserData(proxy);
            if (data.Uid == q.plane || q.transforms.GetPhysicsPlane(data.Uid) != q.plane)
                return true;
            if (!q.transforms.TryGetPhysicsPlaneMatrix(data.Uid, out var matrix) ||
                !matrix.TransformBox(data.Grid.LocalAABB).Intersects(q.bounds))
                return true;
            return q.callback(data.Uid, data.Grid, ref q.state);
        }, footprint);
        state = query.state;
    }
}

