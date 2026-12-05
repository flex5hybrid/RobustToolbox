using NUnit.Framework;
using Robust.Client.Infrastructure;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class ClientRangePlanTest
{
    [TestCase(0, 8)]
    [TestCase(200, 8)]
    [TestCase(17337, 1)]
    [TestCase(17337, 8)]
    public void CoversEveryInputWithoutOverlaps(int count, int workers)
    {
        var plan = ClientRangePlan.Create(count, workers, 256);
        if (count < 512 || workers == 1)
            Assert.That(plan.Ranges, Is.EqualTo(1));

        var seen = 0;
        for (var i = 0; i < plan.Ranges; i++)
        {
            var (offset, size) = plan.GetRange(i);
            Assert.That(offset, Is.EqualTo(seen));
            seen += size;
        }

        Assert.That(seen, Is.EqualTo(count));
    }
}
