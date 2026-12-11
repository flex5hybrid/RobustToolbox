using System.Threading.Channels;

namespace Robust.Server3D;

internal sealed class SnapshotOutbox3D
{
    // One in-flight frame and one replacement, both shared immutable snapshot buffers.
    private readonly Channel<ReadOnlyMemory<byte>> _pending = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest
        }, static _ => AuthoritativeServer3D.SnapshotsReplaced.Add(1));

    public void Publish(ReadOnlyMemory<byte> snapshot) => _pending.Writer.TryWrite(snapshot);

    public async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> hello, CancellationToken token)
    {
        await stream.WriteAsync(hello, token);
        await foreach (var snapshot in _pending.Reader.ReadAllAsync(token))
            await stream.WriteAsync(snapshot, token);
    }
}
