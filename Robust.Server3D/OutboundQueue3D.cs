using System.Diagnostics;
using System.Threading.Channels;
using Robust.Shared3D;

namespace Robust.Server3D;

/// <summary>One simulation producer and one transport consumer. Never evict a queued frame.</summary>
internal sealed class OutboundQueue3D
{
    internal const int MaxFrames = 64;
    internal const int MaxBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);
    private readonly record struct Frame(ReadOnlyMemory<byte> Data, long Tick, long Enqueued);
    private readonly Channel<Frame> _frames = Channel.CreateBounded<Frame>(new BoundedChannelOptions(MaxFrames)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false,
    });
    private int _bytes;
    internal int PendingBytes => Volatile.Read(ref _bytes);

    public bool TryPublish(ReadOnlyMemory<byte> data, long tick)
    {
        if (data.Length > MaxBytes)
            return false;
        var pending = Interlocked.Add(ref _bytes, data.Length);
        if (pending <= MaxBytes &&
            _frames.Writer.TryWrite(new Frame(data, tick, Stopwatch.GetTimestamp())))
            return true;
        Interlocked.Add(ref _bytes, -data.Length);
        return false;
    }

    public void Complete() => _frames.Writer.TryComplete();

    public async Task PumpAsync(Stream transport, int player, CancellationToken stop, TimeSpan? age = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        await foreach (var frame in _frames.Reader.ReadAllAsync(stop))
        {
            try
            {
                var remaining = (age ?? MaxAge) - Stopwatch.GetElapsedTime(frame.Enqueued);
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("v2 send queue exceeded its time budget");
                deadline.CancelAfter(remaining);
                var write = Perf3D.Now;
                await transport.WriteAsync(frame.Data, deadline.Token);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (Perf3D.Enabled)
                {
                    Perf3D.Mark("send_queue", frame.Enqueued, frame.Tick, player: player, end: write);
                    Perf3D.Mark("write_bytes", write, frame.Tick, player: player,
                        value: frame.Data.Length - Environment.NewLine.Length);
                }
            }
            finally
            {
                Interlocked.Add(ref _bytes, -frame.Data.Length);
            }
        }
    }
}
