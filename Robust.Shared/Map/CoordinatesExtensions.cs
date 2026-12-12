using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Robust.Shared.Map;

public static class CoordinatesExtensions
{
    public static EntityCoordinates AlignWithClosestGridTile(this EntityCoordinates coords, float searchBoxSize = 1.5f, IEntityManager? entityManager = null)
    {
        IoCManager.Resolve(ref entityManager);
        if (!coords.IsValid(entityManager))
            return coords;

        var transforms = entityManager.System<SharedTransformSystem>();
        var maps = entityManager.System<SharedMapSystem>();
        var plane = transforms.GetPhysicsPlane(coords.EntityId);
        if (!plane.IsValid())
            return coords;

        var frame = transforms.GetPhysicsPlaneFrame(plane);
        var world = transforms.ToMapCoordinates(coords);
        if (!frame.TryProjectPoint(world.Position, out var cursor))
            return coords;

        var parentGrid = transforms.GetGrid(coords);
        if (entityManager.TryGetComponent<MapGridComponent>(parentGrid, out var grid) &&
            transforms.GetPhysicsPlane(parentGrid.Value) == plane)
            return maps.GridTileToLocal(parentGrid.Value, grid, maps.CoordinatesToTile(parentGrid.Value, grid, coords));

        var bounds = Box2.UnitCentered.Scale(searchBoxSize).Translated(cursor);
        var search = new TileSearch(maps, transforms, cursor, bounds);
        maps.FindGridsOnPhysicsPlane(plane, bounds, ref search, ConsiderGrid);

        if (search.Occupied)
            return search.Result;

        // A map grid also accepts placement in its empty cells.
        if (maps.TryGetMap(world.MapId, out var map) && map == plane &&
            entityManager.TryGetComponent<MapGridComponent>(plane, out var mapGrid))
            return maps.GridTileToLocal(plane, mapGrid, maps.CoordinatesToTile(plane, mapGrid, coords));

        return search.Result.EntityId.IsValid() ? search.Result : coords;
    }

    private struct TileSearch(SharedMapSystem maps, SharedTransformSystem transforms, Vector2 cursor, Box2 bounds)
    {
        public readonly SharedMapSystem Maps = maps;
        public readonly SharedTransformSystem Transforms = transforms;
        public readonly Vector2 Cursor = cursor;
        public readonly Box2 Bounds = bounds;
        public float Distance = float.PositiveInfinity;
        public EntityCoordinates Result = EntityCoordinates.Invalid;
        public bool Occupied;
    }

    private static bool ConsiderGrid(EntityUid uid, MapGridComponent grid, ref TileSearch search)
    {
        var inverse = search.Transforms.GetInvPhysicsPlaneMatrix(uid);
        var localCursor = Vector2.Transform(search.Cursor, inverse);
        var tile = new Vector2i((int) System.MathF.Floor(localCursor.X / grid.TileSize),
            (int) System.MathF.Floor(localCursor.Y / grid.TileSize));
        if (search.Maps.TryGetTile(grid, tile, out var atCursor) && !atCursor.IsEmpty)
        {
            if (!search.Occupied || uid.CompareTo(search.Result.EntityId) < 0)
                search.Result = search.Maps.GridTileToLocal(uid, grid, tile);
            search.Occupied = true;
            return true;
        }

        if (search.Occupied || !search.Maps.GetLocalTilesIntersecting(uid, grid, inverse.TransformBox(search.Bounds)).MoveNext())
            return true;

        var forward = search.Transforms.GetPhysicsPlaneMatrix(uid);
        var gridBounds = forward.TransformBox(grid.LocalAABB);
        if (!gridBounds.Intersects(search.Bounds))
            return true;
        var center = gridBounds.Intersect(search.Bounds).Center;
        var offset = search.Cursor - center;
        var distance = offset.LengthSquared();
        if (distance > search.Distance || distance == search.Distance && uid.CompareTo(search.Result.EntityId) >= 0)
            return true;

        // Preserve the planar placement offset in the grid's local coordinates, including rotation and scale.
        var localCenter = Vector2.Transform(center, inverse);
        var cell = new Vector2i((int) System.MathF.Floor(localCenter.X / grid.TileSize),
            (int) System.MathF.Floor(localCenter.Y / grid.TileSize));
        var target = search.Maps.TileCenterToVector(uid, grid, cell) + Vector2.TransformNormal(offset * grid.TileSize, inverse);
        search.Distance = distance;
        search.Result = new EntityCoordinates(uid, target.WithZ());
        return true;
    }
}
