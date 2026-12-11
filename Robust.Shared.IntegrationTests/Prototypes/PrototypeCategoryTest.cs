using System.Linq;
using NUnit.Framework;
using Robust.Shared.Prototypes;
using Robust.UnitTesting.Server;

namespace Robust.Shared.IntegrationTests.Prototypes;

[TestFixture]
internal sealed class PrototypeCategoryTest
{
    [Test]
    public void InheritCategoriesThroughAbstractDiamond()
    {
        const string yaml = """
            - type: entityCategory
              id: Shared
              hideSpawnMenu: true
            - type: entityCategory
              id: Local
              inheritable: false
            - type: entityCategory
              id: Side
            - type: entity
              id: Base
              abstract: true
              categories: [Shared]
            - type: entity
              id: Left
              parent: Base
              categories: [Local]
            - type: entity
              id: Right
              abstract: true
              parent: Base
              categories: [Side]
            - type: entity
              id: Child
              parent: [Left, Right]
            """;

        var sim = RobustServerSimulation.NewSimulation().RegisterPrototypes(pm => pm.LoadString(yaml)).InitializeInstance();
        var manager = sim.Resolve<IPrototypeManager>();
        var child = manager.Index<EntityPrototype>("Child");

        Assert.That(child.Categories.Select(c => c.ID), Is.EquivalentTo(new[] { "Shared", "Side" }));
        Assert.That(child.HideSpawnMenu, Is.True);
        Assert.That(manager.Categories["Shared"].Select(p => p.ID), Is.EqualTo(new[] { "Child", "Left" }));
        Assert.That(manager.Categories["Local"].Select(p => p.ID), Is.EqualTo(new[] { "Left" }));
    }
}
