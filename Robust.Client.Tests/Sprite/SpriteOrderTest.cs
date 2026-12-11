using NUnit.Framework;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.GameObjects;

namespace Robust.Client.Tests.Sprite;

public sealed class SpriteOrderTest
{
    [TestCase(20)]
    [TestCase(2000)]
    public void OrderPreservesDepthRenderOrderScreenTopAndUid(int count)
    {
        var random = new Random(217);
        var inputs = Enumerable.Range(0, count)
            .Select(i => (Index: i, Depth: random.Next(-2, 3), Order: (uint)random.Next(3), Top: random.Next(-4, 5) * 0.5f, Uid: new EntityUid(count - i)))
            .ToArray();
        var items = inputs.Select(x => new Clyde.SpriteSortItem(x.Index, x.Depth, x.Order, x.Top, x.Uid)).ToArray();
        items.AsSpan().Sort();
        var expected = inputs.OrderBy(x => x.Depth).ThenBy(x => x.Order).ThenBy(x => x.Top).ThenBy(x => x.Uid).Select(x => x.Index);
        Assert.That(items.Select(item => item.Index), Is.EqualTo(expected));
    }
}
