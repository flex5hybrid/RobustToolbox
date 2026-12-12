using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Robust.Shared3D;

namespace Robust.Server3D;

internal static class Program
{
    private const string DefaultWorldResource = "Worlds/bootstrap-world3d.json";

    public static async Task<int> Main(string[] args)
    {
        try
        {
            using var perf = Perf3D.Start("server");
            var port = ReadInteger(args, "--port=", NetworkProtocol3D.DefaultPort);
            var tickLimit = ReadInteger(args, "--ticks=", 0);
            var worldResource = WorldResourceIdentity3D.NormalizeResourcePath(
                ReadString(args, "--world=", DefaultWorldResource));
            var worldPath = WorldResourceIdentity3D.ResolveUnderRoot(
                AppContext.BaseDirectory,
                worldResource);
            var worldBytes = File.ReadAllBytes(worldPath);
            var worldIdentity = WorldResourceIdentity3D.Create(worldResource, worldBytes);
            var worldDefinition = WorldDefinition3DLoader.Load(worldBytes);

            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };

            var server = new AuthoritativeServer3D(port, worldDefinition, worldIdentity);
            await server.RunAsync(tickLimit > 0 ? tickLimit : null, cancellation.Token);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static int ReadInteger(string[] args, string prefix, int fallback)
    {
        foreach (var argument in args)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(argument[prefix.Length..], out var value))
            {
                return value;
            }
        }

        return fallback;
    }

    private static string ReadString(string[] args, string prefix, string fallback)
    {
        foreach (var argument in args)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(argument[prefix.Length..]))
            {
                return argument[prefix.Length..];
            }
        }

        return fallback;
    }
}

internal sealed class AuthoritativeServer3D
{
    private const int SnapshotIntervalTicks = 6;

    private readonly TcpListener _listener;
    private readonly ConcurrentQueue<ServerCommand3D> _commands = new();
    private readonly List<Task> _retired = new();
    private readonly Dictionary<int, ClientConnection3D> _clients = new();
    private readonly AuthoritativeWorld3D _world;
    private readonly WorldResourceIdentity3D _worldIdentity;
    private int _nextPlayerId;

    public AuthoritativeServer3D(
        int port,
        WorldDefinition3D worldDefinition,
        WorldResourceIdentity3D worldIdentity)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _world = new AuthoritativeWorld3D(worldDefinition);
        _worldIdentity = worldIdentity;
    }

    public async Task RunAsync(int? tickLimit, CancellationToken cancellationToken)
    {
        _listener.Start();
        var endpoint = (IPEndPoint) _listener.LocalEndpoint;
        Console.WriteLine($"Server3D listening on {endpoint.Address}:{endpoint.Port}");
        Console.WriteLine(
            $"World: {_world.Definition?.Name ?? "legacy demo"} " +
            $"({_worldIdentity.ResourcePath}, sha256={_worldIdentity.Sha256})");

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var acceptTask = AcceptLoopAsync(linkedCancellation.Token);
        using var timer = Robust.Shared.Timing.PrecisionSleep.Create();
        var stopwatch = Stopwatch.StartNew();
        var nextTick = stopwatch.Elapsed;

        try
        {
            while (!linkedCancellation.IsCancellationRequested &&
                   (tickLimit is null || _world.Tick < tickLimit.Value))
            {
                var start = Perf3D.Now;
                var late = stopwatch.Elapsed - nextTick;
                var tick = _world.Tick + 1;
                if (Perf3D.Enabled && _commands.TryPeek(out var oldest))
                    Perf3D.Mark("oldest", oldest.Enqueued, tick);
                var count = DrainCommands(linkedCancellation.Token);
                var drained = Perf3D.Now;
                _world.Step();
                var stepped = Perf3D.Now;

                if (_world.Tick % SnapshotIntervalTicks == 0)
                    BroadcastSnapshot();

                nextTick += TimeSpan.FromSeconds(AuthoritativeWorld3D.FixedDelta);
                var end = Perf3D.Now;
                if (Perf3D.Enabled)
                {
                    Perf3D.Mark("tick", start, tick, end: end, value: (long)late.TotalMicroseconds);
                    Perf3D.Mark("drain", start, tick, end: drained, value: count);
                    Perf3D.Mark("step", drained, tick, end: stepped, value: _clients.Count);
                    Perf3D.Mark("remaining_commands", 0, tick, value: _commands.Count);
                    var pending = 0;
                    foreach (var player in _world.Players)
                        pending = Math.Max(pending, player.PendingInputCount);
                    Perf3D.Mark("pending_max", 0, tick, value: pending);
                    if (tick % SnapshotIntervalTicks == 0)
                        Perf3D.Mark("broadcast", stepped, tick, end: end);
                    if (tick % 120 == 0)
                        Perf3D.Memory(tick, _clients.Count);
                }
                var remaining = nextTick - stopwatch.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    var sleep = Perf3D.Now;
                    // Wait at most one step before observing cancellation. Never spin or skip a step.
                    if (timer is Robust.Shared.Timing.PrecisionSleepUniversal && remaining < TimeSpan.FromMilliseconds(1))
                        remaining = TimeSpan.FromMilliseconds(1);
                    timer.Sleep(remaining);
                    Perf3D.Mark("sleep", sleep, tick, value: (long)remaining.TotalMicroseconds);
                }
            }
        }
        catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            linkedCancellation.Cancel();
            _listener.Stop();

            try
            {
                await acceptTask;
            }
            catch (OperationCanceledException)
            {
            }

            finally
            {
                // No more accepts. A last queued connection may not have been admitted yet.
                foreach (var client in _clients.Values)
                    _retired.Add(client.CloseAsync(drain: !cancellationToken.IsCancellationRequested));
                while (_commands.TryDequeue(out var pending))
                {
                    if (pending is ConnectCommand3D connect)
                        _retired.Add(connect.Connection.CloseAsync());
                }
                await Task.WhenAll(_retired);
                Perf3D.Mark("sessions_closed", 0, _world.Tick, value: _retired.Count);
            }

            Console.WriteLine($"Server3D stopped at tick {_world.Tick}; players={_world.Players.Count}");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient socket;
            try
            {
                socket = await _listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            socket.NoDelay = true;
            var playerId = Interlocked.Increment(ref _nextPlayerId);
            var connection = new ClientConnection3D(playerId, socket, _commands);
            _commands.Enqueue(new ConnectCommand3D(connection));
        }
    }

    private int DrainCommands(CancellationToken cancellationToken)
    {
        if (_retired.Count != 0)
            _retired.RemoveAll(static task => task.IsCompletedSuccessfully);
        var count = 0;
        while (_commands.TryDequeue(out var command))
        {
            count++;
            switch (command)
            {
                case ConnectCommand3D connect:
                    _clients.Add(connect.Connection.PlayerId, connect.Connection);
                    _world.AddPlayer(connect.Connection.PlayerId);
                    connect.Connection.Start(new HelloMessage3D
                    {
                        PlayerId = connect.Connection.PlayerId,
                        FixedDelta = AuthoritativeWorld3D.FixedDelta,
                        WorldResource = _worldIdentity.ResourcePath,
                        WorldSha256 = _worldIdentity.Sha256,
                    }, cancellationToken);
                    Console.WriteLine($"Player {connect.Connection.PlayerId} connected");
                    break;

                case InputCommand3D input:
                    if (!_world.ApplyInput(input.PlayerId, input.Input))
                        Perf3D.Mark("rejected", 0, _world.Tick + 1, player: input.PlayerId);
                    break;

                case DisconnectCommand3D disconnect:
                    if (_clients.Remove(disconnect.PlayerId, out var connection))
                    {
                        _retired.Add(connection.CloseAsync());
                        _world.RemovePlayer(disconnect.PlayerId);
                        Console.WriteLine($"Player {disconnect.PlayerId} disconnected");
                    }
                    break;
            }
        }
        return count;
    }

    private void BroadcastSnapshot()
    {
        if (_clients.Count == 0)
            return;

        var started = Perf3D.Now;
        var snapshot = _world.CreateSnapshot();
        Perf3D.Mark("snapshot", started, snapshot.ServerTick, value: snapshot.Players.Length);
        var encode = Perf3D.Now;
        var line = ClientConnection3D.Encode(snapshot);
        Perf3D.Mark("encode", encode, snapshot.ServerTick);
        foreach (var client in _clients.Values)
            client.Publish(line, snapshot.ServerTick);
    }
}

internal abstract record ServerCommand3D
{
    internal long Enqueued { get; } = Perf3D.Now;
}
internal sealed record ConnectCommand3D(ClientConnection3D Connection) : ServerCommand3D;
internal sealed record DisconnectCommand3D(int PlayerId) : ServerCommand3D;
internal sealed record InputCommand3D(int PlayerId, InputMessage3D Input) : ServerCommand3D;

internal sealed class ClientConnection3D
{
    private readonly TcpClient _socket;
    private readonly StreamReader _reader;
    private readonly NetworkStream _writer;
    private readonly OutboundQueue3D _outbound = new();
    private Task _sending = Task.CompletedTask;
    private int _disconnected;
    private readonly ConcurrentQueue<ServerCommand3D> _commands;
    private Task _session = Task.CompletedTask;
    private int _disposed;

    public int PlayerId { get; }

    public ClientConnection3D(
        int playerId,
        TcpClient socket,
        ConcurrentQueue<ServerCommand3D> commands)
    {
        PlayerId = playerId;
        _socket = socket;
        _commands = commands;
        _reader = new StreamReader(socket.GetStream());
        _writer = socket.GetStream();
    }

    public void Start(HelloMessage3D hello, CancellationToken cancellationToken)
    {
        _sending = WriteLoopAsync();
        Publish(Encode(hello), 0);
        _session = ReadLoopAsync(cancellationToken);
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield();
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(cancellationToken);
                if (line is null)
                    break;

                var received = Perf3D.Now;
                if (NetworkProtocol3D.ReadKind(line) != "input")
                    continue;

                var input = NetworkProtocol3D.Deserialize<InputMessage3D>(line);
                if (input is not null)
                {
                    if (Perf3D.Enabled)
                        Perf3D.Mark("input", received, player: PlayerId, value: (long)input.Sequence);
                    _commands.Enqueue(new InputCommand3D(PlayerId, input));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException
                                           or ObjectDisposedException or System.Text.Json.JsonException or InvalidOperationException)
        {
        }
        finally
        {
            Disconnect();
        }
    }

    // A frame owns its bytes until all outstanding writes complete. Never pool this array.
    public static ReadOnlyMemory<byte> Encode<T>(T message)
    {
        var json = NetworkProtocol3D.Serialize(message);
        var newline = Environment.NewLine;
        var data = new byte[Encoding.UTF8.GetByteCount(json) + newline.Length];
        var length = Encoding.UTF8.GetBytes(json, data);
        Encoding.UTF8.GetBytes(newline, data.AsSpan(length));
        return data;
    }

    public void Publish(ReadOnlyMemory<byte> line, long tick)
    {
        if (!_outbound.TryPublish(line, tick))
        {
            Perf3D.Mark("overloaded", 0, tick, player: PlayerId, value: _outbound.PendingBytes);
            Disconnect();
        }
    }

    private void Disconnect()
    {
        if (Interlocked.Exchange(ref _disconnected, 1) == 0)
            _commands.Enqueue(new DisconnectCommand3D(PlayerId));
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await _outbound.PumpAsync(_writer, PlayerId, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException
                                       or TimeoutException or OperationCanceledException)
        {
            Perf3D.Mark("send_failed", 0, player: PlayerId, value: _outbound.PendingBytes);
            Disconnect();
        }
    }

    public async Task CloseAsync(bool drain = false)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _outbound.Complete();
        if (!drain)
            _socket.Dispose();
        try
        {
            await _sending;
        }
        finally
        {
            _socket.Dispose();
            await _session;
            _reader.Dispose();
            _writer.Dispose();
        }
    }
}
