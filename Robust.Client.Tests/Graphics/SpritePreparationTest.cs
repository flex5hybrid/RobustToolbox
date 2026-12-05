using NUnit.Framework;
using ClydeRenderer = Robust.Client.Graphics.Clyde.Clyde;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class SpritePreparationTest
{
    [TestCase(0, 8, 1)]
    [TestCase(50, 8, 1)]
    [TestCase(191, 8, 1)]
    [TestCase(192, 8, 2)]
    [TestCase(1498, 8, 8)]
    [TestCase(1498, 1, 1)]
    public void PartitionsCoverEverySpriteExactlyOnce(int count, int workers, int expectedJobs)
    {
        var jobs = ClydeRenderer.GetSpritePreparationJobCount(count, workers);
        Assert.That(jobs, Is.EqualTo(expectedJobs));

        var next = 0;
        for (var job = 0; job < jobs; job++)
        {
            var (offset, length) = ClydeRenderer.GetSpritePreparationRange(count, jobs, job);
            Assert.That(offset, Is.EqualTo(next));
            Assert.That(length, Is.InRange(count / jobs, (count + jobs - 1) / jobs));
            next += length;
        }

        Assert.That(next, Is.EqualTo(count));
    }
}
