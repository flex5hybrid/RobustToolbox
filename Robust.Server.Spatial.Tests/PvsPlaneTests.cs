using System.Numerics;
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.UnitTesting.Server;

namespace Robust.Server.Spatial.Tests;

[TestFixture]
public sealed class PvsPlaneTests
{
    [Test]
    public void CoincidentPlanesHaveIndependentVisibilityAndExplicitViewSubscriptions()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var (map, _) = sim.CreateMap();
        var pvs = entities.System<PvsSystem>();
        var origin = new EntityCoordinates(map, new Vector3(3, 5, 2));
        var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4);
        var planeA = entities.SpawnAttachedTo(null, origin, orientation);
        var planeB = entities.SpawnAttachedTo(null, origin, orientation);
        entities.EnsureComponent<PhysicsPlaneComponent>(planeA);
        entities.EnsureComponent<PhysicsPlaneComponent>(planeB);
        var a = entities.SpawnAttachedTo(null, new EntityCoordinates(planeA, Vector3.Zero));
        var b = entities.SpawnAttachedTo(null, new EntityCoordinates(planeB, Vector3.Zero));
        var subscriptions = new HashSet<EntityUid>();
        var viewer = new Mock<ICommonSession>();
        viewer.SetupGet(s => s.Status).Returns(SessionStatus.InGame);
        viewer.SetupGet(s => s.AttachedEntity).Returns(a);
        viewer.SetupGet(s => s.ViewSubscriptions).Returns(subscriptions);
        pvs.CacheSessionData([viewer.Object]);

        HashSet<EntityUid> Visible()
        {
            pvs.GetVisibleChunks();
            pvs.ProcessVisibleChunksSequential();
            return pvs.PlayerData[viewer.Object].ChunkSet.SelectMany(chunk => chunk.Contents)
                .Select(entry => entry.Uid).ToHashSet();
        }

        Assert.That(Visible(), Does.Contain(a).And.Not.Contain(b));
        subscriptions.Add(b);
        Assert.That(Visible(), Does.Contain(a).And.Contain(b));
        subscriptions.Clear();
        viewer.SetupGet(s => s.AttachedEntity).Returns(b);
        Assert.That(Visible(), Does.Contain(b).And.Not.Contain(a));
    }
}
