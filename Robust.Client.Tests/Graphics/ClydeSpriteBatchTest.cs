using NUnit.Framework;
using Robust.Client.Graphics.Clyde;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class ClydeSpriteBatchTest
{
    [TestCase(193, 2)]
    [TestCase(384, 4)]
    [TestCase(1025, 8)]
    [TestCase(100000, 1023)]
    public void BalancedRangesCoverEverySpriteExactlyOnce(int count, int batches)
    {
        var end = 0;
        for (var i = 0; i < batches; i++)
        {
            var (offset, size) = Clyde.GetBalancedSpriteRange(count, batches, i);
            Assert.That(offset, Is.EqualTo(end));
            Assert.That(size, Is.GreaterThanOrEqualTo(count / batches));
            Assert.That(size, Is.LessThanOrEqualTo((count + batches - 1) / batches));
            end += size;
        }

        Assert.That(end, Is.EqualTo(count));
    }
}
