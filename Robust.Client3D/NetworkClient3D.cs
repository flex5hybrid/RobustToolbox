using System;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Robust.Shared3D;

namespace Robust.Client3D;

internal sealed class NetworkClient3D : IDisposable
{
    private readonly TcpClient _socket;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Channel<InputMessage3D> _outgoing = Channel.CreateBounded<InputMessage3D>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
    private readonly Channel<SnapshotMessage3D> _snapshots = Channel.CreateBounded<SnapshotMessage3D>(
        new BoundedChannelOptions(RemoteSnapshotBuffer3D.Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
    private readonly TaskCompletionSource<HelloMessage3D> _hello = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _readerTask;
    private readonly Task _writerTask;
    private int _disposed;

    public int PlayerId { get; private set; }
    public float FixedDelta { get; private set; } = AuthoritativeWorld3D.FixedDelta;
    public string WorldResource { get; private set; } = string.Empty;
    public string WorldSha256 { get; private set; } = string.Empty;
    public bool Connected => Volatile.Read(ref _disposed) == 0 &&
                             _socket.Connected &&
                             !_cancellation.IsCancellationRequested;

    private NetworkClient3D(TcpClient socket)
    {
        _socket = socket;
        _reader = new StreamReader(socket.GetStream());
        _writer = new StreamWriter(socket.GetStream()) { AutoFlush = true };
        _readerTask = ReadLoopAsync(_cancellation.Token);
        _writerTask = WriteLoopAsync(_cancellation.Token);
    }

    public static async Task<NetworkClient3D> ConnectAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        var socket = new TcpClient { NoDelay = true };
        NetworkClient3D? client = null;

        try
        {
            await socket.ConnectAsync(host, port, cancellationToken);
            client = new NetworkClient3D(socket);
            var hello = await client._hello.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            if (hello.ProtocolVersion != NetworkProtocol3D.Version)
            {
                throw new InvalidOperationException(
                    $"3D protocol mismatch: server={hello.ProtocolVersion}, client={NetworkProtocol3D.Version}");
            }
            if (string.IsNullOrWhiteSpace(hello.WorldResource) || string.IsNullOrWhiteSpace(hello.WorldSha256))
                throw new InvalidOperationException("Server3D did not identify its authoritative world resource.");

            client.PlayerId = hello.PlayerId;
            client.FixedDelta = hello.FixedDelta > 0f ? hello.FixedDelta : AuthoritativeWorld3D.FixedDelta;
            client.WorldResource = hello.WorldResource;
            client.WorldSha256 = hello.WorldSha256;
            return client;
        }
        catch
        {
            if (client is null)
                socket.Dispose();
            else
                client.Dispose();
            throw;
        }
    }

    public bool QueueInput(InputMessage3D input)
    {
        return Volatile.Read(ref _disposed) == 0 && _outgoing.Writer.TryWrite(input);
    }

    public bool TryReadSnapshot(out SnapshotMessage3D snapshot)
    {
        if (_snapshots.Reader.TryRead(out var next))
        {
            snapshot = next;
            return true;
        }

        snapshot = null!;
        return false;
    }

    public bool TryReadLatestSnapshot(out SnapshotMessage3D snapshot)
    {
        snapshot = null!;
        while (TryReadSnapshot(out var next))
            snapshot = next;

        return snapshot is not null;
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                    throw new EndOfStreamException("Server3D closed the connection.");

                using var document = JsonDocument.Parse(line);
                var frame = document.RootElement;
                if (frame.ValueKind != JsonValueKind.Object ||
                    !frame.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
                    throw new JsonException("Invalid 3D protocol message kind.");
                switch (kind.GetString())
                {
                    case "hello":
                        var hello = frame.Deserialize<HelloMessage3D>(NetworkProtocol3D.JsonOptions);
                        if (hello is not null)
                            _hello.TrySetResult(hello);
                        break;

                    case "snapshot":
                        var snapshot = frame.Deserialize<SnapshotMessage3D>(NetworkProtocol3D.JsonOptions);
                        if (snapshot is not null)
                            _snapshots.Writer.TryWrite(snapshot);
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or
                                                 JsonException or
                                                 SocketException or
                                                 OperationCanceledException or
                                                 ObjectDisposedException)
        {
            if (!_hello.Task.IsCompleted)
                _hello.TrySetException(exception);
        }
        finally
        {
            _cancellation.Cancel();
        }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var input in _outgoing.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await _writer.WriteLineAsync(
                    NetworkProtocol3D.Serialize(input).AsMemory(),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or
                                                 SocketException or
                                                 OperationCanceledException or
                                                 ObjectDisposedException)
        {
        }
        finally
        {
            _cancellation.Cancel();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cancellation.Cancel();
        _outgoing.Writer.TryComplete();
        _socket.Dispose();
        try
        {
            Task.WhenAll(_readerTask, _writerTask).GetAwaiter().GetResult();
        }
        finally
        {
            _reader.Dispose();
            try
            {
                _writer.Dispose();
            }
            catch (IOException)
            {
                // An interrupted frame may still be buffered when the peer disconnects.
            }
            _cancellation.Dispose();
        }
    }
}
