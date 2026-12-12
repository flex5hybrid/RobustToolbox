using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.UnitTesting.Server;

namespace Robust.Server.Spatial.Tests;

[TestFixture]
public sealed class PlaneLookupTests
{
    [Test]
    public void QueriesOnlyReturnEntitiesOnTheirOwnPlane()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var (map, _) = sim.CreateMap();
        var lookup = entities.System<EntityLookupSystem>();
        var transforms = entities.System<SharedTransformSystem>();

        var plane = entities.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector3(0, 0, 4)),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4));
        entities.EnsureComponent<PhysicsPlaneComponent>(plane);
        var position = new EntityCoordinates(plane, new Vector3(2, 1, 0));
        var onPlane = entities.SpawnAttachedTo(null, position);
        var world = transforms.ToMapCoordinates(position);
        var ground = new MapCoordinates(new Vector3(world.Position.X, world.Position.Y, 0), world.MapId);
        var onGround = entities.Spawn(null, ground);

        Assert.That(lookup.GetEntitiesInRange(position, .2f), Does.Contain(onPlane));
        Assert.That(lookup.GetEntitiesInRange(position, .2f), Does.Not.Contain(onGround));
        Assert.That(lookup.GetEntitiesInRange(ground, .2f), Does.Contain(onGround));
        Assert.That(lookup.GetEntitiesInRange(ground, .2f), Does.Not.Contain(onPlane));
        Assert.That(lookup.GetEntitiesInRange(world, .2f), Is.Empty);

        foreach (var range in new[] { .2f, 20f })
        {
            var components = lookup.GetEntitiesInRange<TransformComponent>(position, range);
            Assert.That(components.Select(e => e.Owner), Does.Contain(onPlane));
            Assert.That(components.Select(e => e.Owner), Does.Not.Contain(onGround));
        }

        entities.RemoveComponent<PhysicsPlaneComponent>(plane);
        Assert.That(lookup.GetEntitiesInRange(position, .2f), Is.Empty);
        entities.EnsureComponent<PhysicsPlaneComponent>(plane);
        Assert.That(lookup.GetEntitiesInRange(position, .2f), Does.Contain(onPlane));
    }
}
