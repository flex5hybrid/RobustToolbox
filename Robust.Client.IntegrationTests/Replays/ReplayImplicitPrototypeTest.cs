using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Client.Replays.Loading;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Reflection;

namespace Robust.UnitTesting.Client.Replays;

public sealed class ReplayImplicitPrototypeTest : RobustIntegrationTest
{
    [Test]
    public async Task GeneratingImplicitStateSkipsMapInit()
    {
        var client = StartClient(new ClientIntegrationOptions
        {
            Pool = false,
            ExtraPrototypes = """
                - type: entity
                  id: ReplayImplicitFixture
                """,
            BeforeRegisterComponents = () =>
                IoCManager.Resolve<IEntitySystemManager>().LoadExtraSystemType<MapInitObserver>(),
        });
        await client.WaitIdleAsync();
        await client.WaitPost(() => client.Resolve<IBaseClient>().StartSinglePlayer());
        await client.WaitIdleAsync();
        await client.WaitAssertion(() =>
        {
            var count = client.EntMan.EntityCount;
            var loader = (ReplayLoadManager) client.Resolve<IReplayLoadManager>();

            var (components, _) = loader.GetImplicitData("ReplayImplicitFixture");

            Assert.That(components, Is.Not.Empty);
            Assert.That(client.EntMan.EntityCount, Is.EqualTo(count));
            Assert.That(client.System<MapInitObserver>().MapInitCount, Is.Zero);
        });
    }

    [Reflect(false)]
    public sealed class MapInitObserver : EntitySystem
    {
        public int MapInitCount { get; private set; }

        public override void Initialize()
        {
            SubscribeLocalEvent<MetaDataComponent, MapInitEvent>(OnMapInit);
        }

        private void OnMapInit(EntityUid uid, MetaDataComponent metadata, MapInitEvent ev)
        {
            if (metadata.EntityPrototype?.ID == "ReplayImplicitFixture")
                MapInitCount++;
        }
    }
}
