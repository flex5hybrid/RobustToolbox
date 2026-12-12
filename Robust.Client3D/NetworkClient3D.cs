using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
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
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        }, static input => Perf3D.Mark("input_dropped", 0, value: (long)input.Sequence));
    private readonly ConcurrentQueue<SnapshotMessage3D> _snapshots = new();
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
            client?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    public bool QueueInput(InputMessage3D input)
    {
        return Volatile.Read(ref _disposed) == 0 && _outgoing.Writer.TryWrite(input);
    }

    public bool TryReadSnapshot(out SnapshotMessage3D snapshot)
    {
        if (_snapshots.TryDequeue(out var next))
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
                var line = await _reader.ReadLineAsync(cancellationToken);
                if (line is null)
                    break;

                var received = Perf3D.Now;
                switch (NetworkProtocol3D.ReadKind(line))
                {
                    case "hello":
                        var hello = NetworkProtocol3D.Deserialize<HelloMessage3D>(line);
                        if (hello is not null)
                            _hello.TrySetResult(hello);
                        break;

                    case "snapshot":
                        var snapshot = NetworkProtocol3D.Deserialize<SnapshotMessage3D>(line);
                        if (snapshot is not null)
                        {
                            _snapshots.Enqueue(snapshot);
                            if (Perf3D.Enabled)
                                Perf3D.Mark("snapshot_read", received, snapshot.ServerTick, value: _snapshots.Count);
                        }
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or
                                                 SocketException or
                                                 OperationCanceledException or
                                                 ObjectDisposedException or
                                                 System.Text.Json.JsonException or InvalidOperationException)
        {
            _hello.TrySetException(exception);
        }
        finally
        {
            _hello.TrySetException(new EndOfStreamException("Server closed before hello."));
            _cancellation.Cancel();
        }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var input in _outgoing.Reader.ReadAllAsync(cancellationToken))
            {
                await _writer.WriteLineAsync(
                    NetworkProtocol3D.Serialize(input).AsMemory(),
                    cancellationToken);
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
        // The socket interrupts pending I/O. Do not release the CTS under either loop.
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
                // A failed send can leave buffered data on the already closed transport.
            }
            _cancellation.Dispose();
        }
    }
}
