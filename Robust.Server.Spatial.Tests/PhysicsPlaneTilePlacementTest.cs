using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;

using Robust.UnitTesting.Server;

namespace Robust.Server.Spatial.Tests;

public sealed class PhysicsPlaneTilePlacementTest
{
    [TestCase(0f, 0f)]
    [TestCase(4f, 0f)]
    [TestCase(4f, 0.6f)]
    [TestCase(4f, MathF.PI / 2)]
    public void PlacementUsesTheSelectedPlaneForOverlappingGrids(float height, float pitch)
    {
        var simulation = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = simulation.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = maps.CreateMap(out var id);
        var ground = maps.CreateGridEntity(id);
        maps.SetTile(ground, Vector2i.Zero, new Tile(1));

        var plane = entities.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector3(0, 0, height)));
        entities.EnsureComponent<PhysicsPlaneComponent>(plane);
        transforms.SetLocalRotation(plane, Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch));

        var cursor = new EntityCoordinates(plane, new Vector3(0.25f, 0.25f, 0));
        Assert.That(cursor.AlignWithClosestGridTile(entityManager: entities), Is.EqualTo(cursor),
            "A tile on another plane cannot capture this cursor, even when both surfaces coincide.");

        var upper = maps.CreateGridEntity(id);
        transforms.SetCoordinates(upper.Owner, entities.GetComponent<TransformComponent>(upper.Owner),
            new EntityCoordinates(plane, Vector3.Zero), rotation: Quaternion.Identity);
        maps.SetTile(upper, Vector2i.Zero, new Tile(1));
        var snapped = cursor.AlignWithClosestGridTile(entityManager: entities);
        Assert.That(snapped.EntityId, Is.EqualTo(upper.Owner));
        Assert.That(Vector3.Distance(snapped.Position, new Vector3(0.5f, 0.5f, 0)), Is.LessThan(0.0001f));

        var edge = new EntityCoordinates(plane, new Vector3(1.05f, 0.25f, 0));
        var near = edge.AlignWithClosestGridTile(entityManager: entities);
        Assert.That(near.EntityId, Is.EqualTo(upper.Owner));
        Assert.That(near.Position.Z, Is.EqualTo(0f));

        var above = new EntityCoordinates(upper.Owner, new Vector3(0.25f, 0.25f, 0.2f));
        Assert.That(above.AlignWithClosestGridTile(entityManager: entities), Is.EqualTo(above));
    }
}
