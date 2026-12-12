using NUnit.Framework;
using Robust.Client.Infrastructure;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class ClientScratchPoolTest
{
    private sealed class Scratch : IClientScratch
    {
        public object? Payload;
        public long Capacity;
        public long Reset()
        {
            Payload = null;
            return Capacity;
        }
    }

    [Test]
    public void NestedScopesHaveSeparateMemoryAndRespectTheRetentionBudget()
    {
        var pool = new ClientScratchPool<Scratch>(2, 100);
        var outer = pool.Rent();
        outer.Payload = new object();
        outer.Capacity = 60;
        var inner = pool.Rent();
        Assert.That(inner, Is.Not.SameAs(outer));
        Assert.That(pool.HighWaterScopes, Is.EqualTo(2));

        inner.Capacity = 1000;
        pool.Return(inner);
        Assert.That(outer.Payload, Is.Not.Null);
        Assert.That(pool.DiscardedScopes, Is.EqualTo(1));
        pool.Return(outer);

        Assert.That(pool.RetainedBytes, Is.EqualTo(60));
        var reused = pool.Rent();
        Assert.That(reused, Is.SameAs(outer));
        Assert.That(reused.Payload, Is.Null);
        Assert.That(pool.RetainedBytes, Is.Zero);
        pool.Return(reused);
    }
}
