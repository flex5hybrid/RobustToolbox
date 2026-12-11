using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Client.Physics;
using Robust.Shared.Physics.Collision;
using Robust.Shared.Physics.Dynamics.Contacts;

namespace Robust.UnitTesting.Client.Physics;

public sealed class PredictionContactDeletionTest : RobustIntegrationTest
{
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
