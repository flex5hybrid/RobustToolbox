using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.GameObjects;

namespace Robust.UnitTesting.Shared.Toolshed;

public sealed class PrototypedCommandTest : ToolshedTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task FiltersOnlyLivingEntitiesFromTheInput(bool inverted)
    {
        await Server.WaitAssertion(() =>
        {
            var entities = Server.EntMan;
            var matching = entities.Spawn("debugRotation1");
            var nonMatching = entities.Spawn();
            var deleted = entities.Spawn("debugRotation1");
            try
            {
                IEnumerable<EntityUid> input = new[] { matching, deleted, nonMatching, matching };
                var cmd = inverted ? "not prototyped debugRotation1" : "prototyped debugRotation1";
                var filtered = InvokeCommand<IEnumerable<EntityUid>, IEnumerable<EntityUid>>(cmd, input);
                entities.DeleteEntity(deleted);

                var expected = inverted ? new[] { nonMatching } : new[] { matching, matching };
                Assert.That(filtered.ToArray(), Is.EqualTo(expected));
            }
            finally
            {
                entities.DeleteEntity(matching);
                entities.DeleteEntity(nonMatching);
                if (entities.EntityExists(deleted))
                    entities.DeleteEntity(deleted);
            }
        });
    }

    [Test]
    public async Task RespectsPreviouslyEnumeratedEntities()
    {
        await Server.WaitAssertion(() =>
        {
            var entities = Server.EntMan;
            var all = InvokeCommand<IEnumerable<EntityUid>>("entities");
            _ = all.ToArray();
            var later = entities.Spawn("debugRotation1");
            try
            {
                var filtered = InvokeCommand<IEnumerable<EntityUid>, IEnumerable<EntityUid>>(
                    "prototyped debugRotation1", all);
                Assert.That(filtered, Does.Not.Contain(later));
            }
            finally
            {
                entities.DeleteEntity(later);
            }
        });
    }
}
