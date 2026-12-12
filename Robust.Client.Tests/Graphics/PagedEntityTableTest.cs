using System.Collections.Generic;
using NUnit.Framework;
using Robust.Client.Infrastructure;
using Robust.Shared.GameObjects;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class PagedEntityTableTest
{
    [Test]
    public void RemovalRepairsTheMovedRowAcrossPages()
    {
        var table = new PagedEntityTable<int>(3, 2);
        var low = new EntityUid(1);
        var high = new EntityUid(int.MaxValue);
        var third = new EntityUid(4096);
        Assert.That(table.TrySet(low, 10), Is.True);
        Assert.That(table.TrySet(high, 20, out var previousRow), Is.True);
        Assert.That(table.TrySet(third, 30), Is.False);
        Assert.That(table.Remove(low), Is.True);
        Assert.That(table.TryWriteRow(high, previousRow, 99), Is.False);
        Assert.That(table.TryGet(high, out var value), Is.True);
        Assert.That(value, Is.EqualTo(20));
        Assert.That(table.TrySet(third, 30), Is.True);
        Assert.That(table.TrySet(high, 40), Is.True);
        Assert.That(table.TryGet(high, out value), Is.True);
        Assert.That(value, Is.EqualTo(40));
        Assert.That(table.TryGet(low, out _), Is.False);
        table.Clear();
        Assert.That(table.Count, Is.Zero);
        Assert.That(table.TryGet(third, out _), Is.False);
    }

    [Test]
    public void ChurnMatchesReferenceIndex()
    {
        var table = new PagedEntityTable<int>(512, 64);
        var expected = new Dictionary<EntityUid, int>();
        var random = new System.Random(21);
        for (var frame = 0; frame < 4000; frame++)
        {
            var uid = new EntityUid(1 + random.Next(256) * 33);
            if (frame % 3 == 0)
            {
                Assert.That(table.Remove(uid), Is.EqualTo(expected.Remove(uid)));
                continue;
            }

            expected[uid] = frame;
            Assert.That(table.TrySet(uid, frame), Is.True);
            Assert.That(table.Count, Is.EqualTo(expected.Count));
            foreach (var (key, value) in expected)
            {
                Assert.That(table.TryGet(key, out var actual), Is.True);
                Assert.That(actual, Is.EqualTo(value));
            }
        }
    }
}
