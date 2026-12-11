using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Client.Physics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;

namespace Robust.UnitTesting.Client.Physics;

public sealed class PredictionContactDeletionTest : RobustIntegrationTest
{
    [Test]
    public async Task SharedContactsAreEvaluatedOncePerPredictionReset()
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() => client.Resolve<IBaseClient>().StartSinglePlayer());
        await client.WaitAssertion(() =>
        {
            client.System<SharedMapSystem>().CreateMap(out var map);
            var physics = client.System<PhysicsSystem>();
            var events = client.System<PredictionContactProbeSystem>();

            EntityUid Body(float x)
            {
                var uid = client.EntMan.Spawn(null, new MapCoordinates(new Vector2(x, 0), map));
                var body = client.EntMan.EnsureComponent<PhysicsComponent>(uid);
                physics.SetBodyType(uid, BodyType.Dynamic, body: body);
                client.System<FixtureSystem>().CreateFixture(uid, "circle", new Fixture(new PhysShapeCircle(1), 1, 1, false));
                physics.SetCanCollide(uid, true);
                physics.SetAwake((uid, body), true);
                client.EntMan.EnsureComponent<PredictionContactProbeComponent>(uid);
                physics.UpdateIsPredicted(uid);
                return uid;
            }

            var left = Body(0);
            var right = Body(1);
            var distant = Body(10);
            Body(11);
            physics.Update(1f / 60f);
            var first = client.EntMan.GetComponent<PhysicsComponent>(left).Contacts.Single();
            var second = client.EntMan.GetComponent<PhysicsComponent>(distant).Contacts.Single();
            Assert.That(client.EntMan.GetComponent<PhysicsComponent>(right).Contacts.Single(), Is.SameAs(first));

            first.Flags |= ContactFlags.Filter;
            second.Flags |= ContactFlags.Filter;
            for (var reset = 0; reset < 2; reset++)
            {
                events.FilterCount = 0;
                physics.ResetContacts();
                Assert.That(events.FilterCount, Is.EqualTo(4));
            }

            // A collision callback for the first contact can remove another already accepted contact.
            events.RetireOnStart = second;
            first.IsTouching = false;
            physics.UpdateIsTouching([first, second]);
            Assert.That(events.RetireOnStart, Is.Null);
            Assert.That(second.Flags.HasFlag(ContactFlags.Deleted), Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ResetSkipsRetiredContact(bool returnedToPool)
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() => client.Resolve<IBaseClient>().StartSinglePlayer());
        await client.WaitIdleAsync();
        await client.WaitAssertion(() =>
        {
            var contact = new Contact(client.Resolve<IManifoldManager>())
            {
                Flags = returnedToPool ? ContactFlags.Deleted : ContactFlags.Deleting,
                IsTouching = true
            };

            client.System<PhysicsSystem>().UpdateIsTouching([contact]);
            Assert.That(contact.IsTouching, Is.False);
        });
    }
}

internal sealed partial class PredictionContactProbeSystem : EntitySystem
{
    public int FilterCount;
    public Contact? RetireOnStart;

    public override void Initialize()
    {
        SubscribeLocalEvent<PredictionContactProbeComponent, UpdateIsPredictedEvent>(OnPredict);
        SubscribeLocalEvent<PredictionContactProbeComponent, PreventCollideEvent>(OnFilter);
        SubscribeLocalEvent<PredictionContactProbeComponent, StartCollideEvent>(OnStart);
    }

    private void OnPredict(Entity<PredictionContactProbeComponent> ent, ref UpdateIsPredictedEvent args)
    {
        args.IsPredicted = true;
    }

    private void OnFilter(Entity<PredictionContactProbeComponent> ent, ref PreventCollideEvent args)
    {
        FilterCount++;
    }

    private void OnStart(Entity<PredictionContactProbeComponent> ent, ref StartCollideEvent args)
    {
        if (RetireOnStart is not { } contact)
            return;

        RetireOnStart = null;
        EntityManager.System<PhysicsSystem>().DestroyContact(contact);
    }
}

[RegisterComponent]
internal sealed partial class PredictionContactProbeComponent : Component;
