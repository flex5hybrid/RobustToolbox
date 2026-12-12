using NUnit.Framework;

namespace Robust.Server3D.Tests;

[TestFixture]
public sealed class OutboundQueue3DTests
{
    [Test]
    public async Task SaturationPreservesTheAcceptedPrefixAndFrameOrder()
    {
        var queue = new OutboundQueue3D();
        var expected = new byte[OutboundQueue3D.MaxFrames];
        for (byte i = 0; i < expected.Length; i++)
        {
            expected[i] = i;
            Assert.That(queue.TryPublish(new byte[] { i }, i * 6), Is.True);
        }
        Assert.That(queue.TryPublish(new byte[] { 200 }, 999), Is.False);
        queue.Complete();
        using var output = new MemoryStream();
        await queue.PumpAsync(output, 1, CancellationToken.None);
        Assert.That(output.ToArray(), Is.EqualTo(expected));
        Assert.That(queue.PendingBytes, Is.Zero);
        Assert.That(queue.TryPublish(new byte[] { 201 }, 1000), Is.False);
    }

    [Test]
    public void ByteLimitIncludesQueuedFrames()
    {
        var queue = new OutboundQueue3D();
        Assert.That(queue.TryPublish(new byte[OutboundQueue3D.MaxBytes], 0), Is.True);
        Assert.That(queue.TryPublish(new byte[1], 6), Is.False);
        Assert.That(queue.PendingBytes, Is.EqualTo(OutboundQueue3D.MaxBytes));
    }

    [Test]
    public async Task ABlockedWriteDoesNotBlockAnotherPeerAndHasADeadline()
    {
        var slow = new OutboundQueue3D();
        var fast = new OutboundQueue3D();
        using var stalled = new BlockedStream();
        using var healthy = new MemoryStream();
        var write = slow.PumpAsync(stalled, 1, CancellationToken.None, TimeSpan.FromMilliseconds(500));
        Assert.That(slow.TryPublish(new byte[2], 0), Is.True);
        await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(fast.TryPublish(new byte[4], 0), Is.True);
        fast.Complete();
        await fast.PumpAsync(healthy, 2, CancellationToken.None);
        Assert.That(healthy.Length, Is.EqualTo(4));
        Assert.CatchAsync<OperationCanceledException>(async () => await write.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(slow.PendingBytes, Is.Zero);
    }

    [Test]
    public void ExpiredFrameIsNeverWritten()
    {
        var queue = new OutboundQueue3D();
        using var output = new MemoryStream();
        Assert.That(queue.TryPublish(new byte[10], 0), Is.True);
        Assert.ThrowsAsync<TimeoutException>(() => queue.PumpAsync(output, 1, CancellationToken.None, TimeSpan.Zero));
        Assert.That(output.Length, Is.Zero);
    }

    private sealed class BlockedStream : MemoryStream
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        }
    }
}
