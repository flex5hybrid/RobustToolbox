using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.Physics;

public sealed partial class GridFixtureSystem
{
    /*
     * Something to keep in mind is that they rotate around the origin of a tile (e.g. 0,0), so a rotation of -90 degrees
     * moves the origin to 0, -1.
     */

    /// <summary>
    /// Merges GridB into GridA.
    /// </summary>
    /// <param name="offset">Origin of GridB relative to GridA</param>
    /// <param name="rotation">Rotation to apply to GridB when being merged.
    /// Note that the rotation is applied before the offset so the offset itself will be rotated.</param>
    public void Merge(
        EntityUid gridAUid,
        EntityUid gridBUid,
        Vector2i offset,
        Angle rotation,
        MapGridComponent? gridA = null,
        MapGridComponent? gridB = null,
        TransformComponent? xformA = null,
        TransformComponent? xformB = null)
    {
        var matrix = Matrix3Helpers.CreateTransform(offset, rotation);
        Merge(gridAUid, gridBUid, matrix, gridA, gridB, xformA, xformB);
    }

    /// <summary>
    /// Merges GridB into GridA.
    /// </summary>
    /// <param name="offset">Origin of GridB relative to GridA</param>
    /// <param name="matrix">Matrix to apply to gridB when being merged.
    /// Note that rotation is applied first and then offset so the offset itself will be rotated.</param>
    public void Merge(
        EntityUid gridAUid,
        EntityUid gridBUid,
        Matrix3x2 matrix,
        MapGridComponent? gridA = null,
        MapGridComponent? gridB = null,
        TransformComponent? xformA = null,
        TransformComponent? xformB = null)
    {
        if (!Resolve(gridAUid, ref gridA, ref xformA))
            return;

        if (!Resolve(gridBUid, ref gridB, ref xformB))
            return;

        if (_xformSystem.GetPhysicsPlane(gridAUid) != _xformSystem.GetPhysicsPlane(gridBUid))
            throw new System.InvalidOperationException("Cannot merge grids across distinct Box2D planes.");
        var rotationDiff = SpatialMath.FromYaw(PhysicsPlaneFrame.GetRigidAngle(matrix));
        var sw = new Stopwatch();
        var tiles = new List<(Vector2i Indices, Tile Tile)>();
        foreach (var tileRef in _maps.GetAllTiles(gridBUid, gridB))
        {
            var offsetTile = Vector2.Transform(new Vector2(tileRef.GridIndices.X, tileRef.GridIndices.Y) + gridA.TileSizeHalfVector, matrix);
            tiles.Add((offsetTile.Floored(), tileRef.Tile));
        }

        _maps.SetTiles(gridAUid, gridA, tiles);

        foreach (var tileRef in _maps.GetAllTiles(gridBUid, gridB))
        {
            var chunkOrigin = SharedMapSystem.GetChunkIndices(tileRef.GridIndices, gridB.ChunkSize);

            if (!_maps.TryGetChunk(gridBUid, gridB, chunkOrigin, out var chunk))
            {
                continue;
            }

            var chunkLocalTile = SharedMapSystem.GetChunkRelative(tileRef.GridIndices, gridB.ChunkSize);
            var snapgrid = chunk.GetSnapGrid((ushort) chunkLocalTile.X, (ushort) chunkLocalTile.Y);

            if (snapgrid == null || snapgrid.Count == 0)
                continue;

            var offsetTile = Vector2.Transform(new Vector2(tileRef.GridIndices.X, tileRef.GridIndices.Y) + gridA.TileSizeHalfVector, matrix);
            var tileIndex = offsetTile.Floored();

            for (var j = snapgrid.Count - 1; j >= 0; j--)
            {
                var ent = snapgrid[j];
                var xform = _xformQuery.GetComponent(ent);
                _xformSystem.ReAnchor(ent, xform,
                    gridB, gridA,
                    tileRef.GridIndices, tileIndex,
                    gridBUid, gridAUid,
                    xformB, xformA,
                    rotationDiff);

                DebugTools.Assert(xform.ParentUid == gridAUid);
            }

            DebugTools.Assert(snapgrid.Count == 0);
        }

        // A grid owns all its remaining children, including non-colliding and elevated entities.
        // SetCoordinates mutates the child collection, so first capture their IDs once.
        _entSet.Clear();
        var children = xformB.ChildEnumerator;
        while (children.MoveNext(out var child))
            _entSet.Add(child);
        var transform = new Matrix4x4(matrix);
        foreach (var child in _entSet)
        {
            var xform = _xformQuery.GetComponent(child);
            var position = Vector3.Transform(xform.LocalPosition, transform);
            var rotation = SpatialMath.Compose(xform.LocalRotation, rotationDiff);
            _xformSystem.SetCoordinates(child, xform, new EntityCoordinates(gridAUid, position), rotation, oldParent: xformB, newParent: xformA);
        }

        DebugTools.Assert(xformB.ChildCount == 0);
        Del(gridBUid);

        Log.Debug($"Merged grids in {sw.Elapsed.TotalMilliseconds}ms");
    }
}
