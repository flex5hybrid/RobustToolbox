using System.Buffers;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Robust.Shared3D;

namespace Robust.Server3D;

internal sealed class ClientConnection3D
{
    private const int MaxInputLineBytes = 4096;
    private readonly Channel<InputMessage3D> _inputs = Channel.CreateBounded<InputMessage3D>(
        new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true });

    // Snapshots contain the complete world and applied input ACKs. Keep only the newest unsent one.
    private readonly Channel<ReadOnlyMemory<byte>> _snapshots = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });

    public ChannelReader<InputMessage3D> Inputs => _inputs.Reader;
    public Task Completion { get; }

    public ClientConnection3D(TcpClient socket, HelloMessage3D hello, CancellationToken token)
    {
        Completion = RunAsync(socket, hello, token);
    }

    internal static ReadOnlyMemory<byte> EncodeLine<T>(T message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            JsonSerializer.Serialize(writer, message, NetworkProtocol3D.JsonOptions);
        buffer.GetSpan(1)[0] = (byte) '\n';
        buffer.Advance(1);
        return buffer.WrittenMemory;
    }

    public void PublishSnapshot(ReadOnlyMemory<byte> snapshot) => _snapshots.Writer.TryWrite(snapshot);

    private async Task RunAsync(TcpClient socket, HelloMessage3D hello, CancellationToken token)
    {
        using (socket)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            // Admission runs on the tick loop. A buffered client may read synchronously until its quota fills.
            await Task.Yield();
            var stream = socket.GetStream();
            var write = WriteAsync(stream, hello, lifetime.Token);
            var read = ReadAsync(stream, lifetime.Token);
            await Task.WhenAny(read, write);
            await lifetime.CancelAsync();
            try
            {
                await Task.WhenAll(read, write);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or JsonException or InvalidDataException)
            {
                // Both I/O tasks have stopped. The simulation removes the player on its next step.
            }
        }
    }

    private async Task WriteAsync(NetworkStream stream, HelloMessage3D hello, CancellationToken token)
    {
        await stream.WriteAsync(EncodeLine(hello), token);
        await foreach (var snapshot in _snapshots.Reader.ReadAllAsync(token))
            await stream.WriteAsync(snapshot, token);
    }

    private async Task ReadAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[MaxInputLineBytes + 1]; // includes the newline
        var used = 0;
        var firstLine = true;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(used), token);
            if (read == 0)
                return;

            used += read;
            var start = 0;
            while (start < used)
            {
                var end = Array.IndexOf(buffer, (byte) '\n', start, used - start);
                if (end < 0)
                    break;
                if (firstLine)
                {
                    if (buffer.AsSpan(start, end - start).StartsWith(System.Text.Encoding.UTF8.Preamble))
                        start += System.Text.Encoding.UTF8.Preamble.Length;
                    firstLine = false;
                }
                using var json = JsonDocument.Parse(buffer.AsMemory(start, end - start));
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    kind.ValueEquals("input") &&
                    json.RootElement.Deserialize<InputMessage3D>(NetworkProtocol3D.JsonOptions) is { } input)
                {
                    await _inputs.Writer.WriteAsync(input, token);
                }
                start = end + 1;
            }

            used -= start;
            if (used == buffer.Length)
                throw new InvalidDataException("Input exceeds the 3D protocol frame limit");
            if (used > 0 && start > 0)
                Buffer.BlockCopy(buffer, start, buffer, 0, used);
        }
    }
}
