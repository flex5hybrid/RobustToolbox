using NUnit.Framework;
using Robust.Server.ServerStatus;
using Manifest = Robust.Server.ServerStatus.StatusHost.AczManifestInfo;

namespace Robust.UnitTesting.Server;

public sealed class AczBuildCacheTest
{
    private static Manifest Result(string hash) => new([], false, hash, [], [], false);

    [Test]
    public async Task InvalidationDuringWarmupServesOneFreshGenerationToAllWaiters()
    {
        var cache = new AczBuildCache();
        var gate = new TaskCompletionSource<Manifest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = Result("new");
        var builds = 0;
        Task<Manifest?> Build(bool bg) => ++builds == 1 ? gate.Task : Task.FromResult<Manifest?>(expected);

        var warm = cache.GetAsync(Build, true);
        Assert.That(cache.Prepared, Is.Null);
        var downloads = Enumerable.Range(0, 4).Select(_ => cache.GetAsync(Build, false)).ToArray();
        Assert.That(cache.Invalidate(), Is.True);
        Assert.That(cache.Prepared, Is.Null);
        gate.SetResult(Result("stale"));
        Assert.That(await warm, Is.SameAs(expected));
        Assert.That(await Task.WhenAll(downloads), Is.All.SameAs(expected));
        Assert.That(cache.Prepared, Is.SameAs(expected));
        Assert.That(builds, Is.EqualTo(2));
    }

    [Test]
    public async Task FailedWarmupCanRetryWhileFailedDownloadsWaitForInvalidation()
    {
        var cache = new AczBuildCache();
        var attempts = 0;
        var recovered = Result("fresh");
        Task<Manifest?> Build(bool _) => Task.FromResult(++attempts < 3 ? null : recovered);
        Assert.That(await cache.GetAsync(Build, true), Is.Null);
        Assert.That(await cache.GetAsync(Build, false), Is.Null);
        Assert.That(await cache.GetAsync(Build, false), Is.Null);
        Assert.That(attempts, Is.EqualTo(2));
        cache.Invalidate();
        Assert.That(await cache.GetAsync(Build, false), Is.SameAs(recovered));
    }
}
