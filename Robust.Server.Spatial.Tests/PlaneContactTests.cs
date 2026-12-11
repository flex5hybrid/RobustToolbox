using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting.Server;

namespace Robust.Server.Spatial.Tests;

[TestFixture]
public sealed class PlaneContactTests
{
    [TestCase(0f)]
    [TestCase(0.7f)]
    [TestCase(MathF.PI / 2)]
    public void CoincidentFixturesOnlyContactWithinTheSamePlane(float tilt)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var physics = em.System<SharedPhysicsSystem>();
        var fixtures = em.System<FixtureSystem>();
        var (map, _) = sim.CreateMap();

        EntityUid Plane()
        {
            var origin = new EntityCoordinates(map, Vector3.Zero);
            var plane = em.SpawnAttachedTo(null, origin, Quaternion.CreateFromAxisAngle(Vector3.UnitX, tilt));
            em.EnsureComponent<PhysicsPlaneComponent>(plane);
            return plane;
        }

        Entity<PhysicsComponent> Body(EntityUid plane, BodyType type)
        {
            var body = em.SpawnAttachedTo(null, new EntityCoordinates(plane, Vector3.Zero));
            var component = em.AddComponent<PhysicsComponent>(body);
            physics.SetBodyType(body, type, body: component);
            fixtures.TryCreateFixture(body, new PhysShapeCircle(1f), "circle", collisionMask: 1, collisionLayer: 1);
            physics.SetCanCollide(body, true);
            if (type == BodyType.Dynamic)
                physics.WakeBody(body, body: component);
            return (body, component);
        }

        var first = Plane();
        var second = Plane();
        var moving = Body(first, BodyType.Dynamic);
        var onSecond = Body(second, BodyType.Static);
        var onMap = Body(map, BodyType.Static);
        var onFirst = Body(first, BodyType.Static);
        var broadphase = em.System<SharedBroadphaseSystem>();
        broadphase.FindNewContacts();
        physics.CollideContacts();
        Assert.That(onMap.Comp.ContactCount, Is.Zero);
        Assert.That(onSecond.Comp.ContactCount, Is.Zero);
        Assert.That(onFirst.Comp.ContactCount, Is.EqualTo(1));
        Assert.That(moving.Comp.ContactCount, Is.EqualTo(1));
        Assert.That(moving.Comp.Contacts.First!.Value.IsTouching, Is.True);

        var transform = em.System<SharedTransformSystem>();
        transform.SetCoordinates(moving.Owner, em.GetComponent<TransformComponent>(moving.Owner),
            new EntityCoordinates(second, Vector3.Zero), rotation: Quaternion.Identity);
        broadphase.FindNewContacts();
        physics.CollideContacts();
        Assert.That(onMap.Comp.ContactCount, Is.Zero);
        Assert.That(onFirst.Comp.ContactCount, Is.Zero);
        Assert.That(onSecond.Comp.ContactCount, Is.EqualTo(1));
        Assert.That(moving.Comp.Contacts.First!.Value.IsTouching, Is.True);
    }
}
