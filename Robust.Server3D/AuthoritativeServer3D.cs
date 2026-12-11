using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Robust.Shared.Timing;
using Robust.Shared3D;

namespace Robust.Server3D;

internal sealed class AuthoritativeServer3D
{
    private const int SnapshotIntervalTicks = 6;
    private const int MaxPlayers = 128;
    private const int AdmissionsPerTick = 4;
    private const int MaxCatchUpSteps = 4;

    private static readonly Meter Meter = new("Robust.Server3D");
    private static readonly Histogram<double> TickWork = Meter.CreateHistogram<double>("server3d.tick.work", "ms");
    private static readonly Histogram<double> TickLate = Meter.CreateHistogram<double>("server3d.tick.lateness", "ms");
    private static readonly Counter<long> Rescheduled = Meter.CreateCounter<long>("server3d.tick.rescheduled");
    private static readonly Histogram<int> SnapshotBytes = Meter.CreateHistogram<int>("server3d.snapshot.bytes", "By");

    internal static readonly Counter<long> SnapshotsReplaced = Meter.CreateCounter<long>("server3d.snapshot.replaced");

    private readonly TcpListener _listener;
    private readonly Dictionary<int, ClientConnection3D> _clients = new();
    private readonly List<int> _disconnected = new();
    private readonly Channel<TcpClient> _accepted = Channel.CreateBounded<TcpClient>(
        new BoundedChannelOptions(AdmissionsPerTick * 2) { SingleReader = true, SingleWriter = true });
    private readonly AuthoritativeWorld3D _world;
    private readonly WorldDependencyManifest3D _manifest;
    private int _nextPlayerId;

    internal IPEndPoint LocalEndpoint => (IPEndPoint) _listener.LocalEndpoint;

    public AuthoritativeServer3D(int port, WorldPackage3D package)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _world = new AuthoritativeWorld3D(package.Definition);
        _manifest = package.Manifest;
    }

    public async Task RunAsync(int? tickLimit, CancellationToken cancellationToken)
    {
        _listener.Start();
        var endpoint = LocalEndpoint;
        Console.WriteLine($"Server3D listening on {endpoint.Address}:{endpoint.Port}");
        Console.WriteLine($"World: {_world.Definition?.Name} ({_manifest.World.Path}, contentSha256={_manifest.ContentSha256})");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var acceptTask = AcceptLoopAsync(lifetime.Token);
        try
        {
            await Task.Factory.StartNew(() => RunSimulation(tickLimit, acceptTask, lifetime.Token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            await lifetime.CancelAsync();
            _listener.Stop();
            try
            {
                await acceptTask;
            }
            finally
            {
                while (_accepted.Reader.TryRead(out var socket))
                    socket.Dispose();
                await Task.WhenAll(_clients.Values.Select(static c => c.Completion));
                Console.WriteLine($"Server3D stopped at tick {_world.Tick}; players={_world.Players.Count}");
            }
        }
    }

    private void RunSimulation(int? tickLimit, Task acceptTask, CancellationToken token)
    {
        using var sleeper = PrecisionSleep.Create();
        var timer = Stopwatch.StartNew();
        var deadline = timer.Elapsed;
        var step = TimeSpan.FromSeconds(AuthoritativeWorld3D.FixedDelta);
        while (!token.IsCancellationRequested && (tickLimit is null || _world.Tick < tickLimit))
        {
            var start = timer.Elapsed;
            TickLate.Record(Math.Max(0, (start - deadline).TotalMilliseconds));
            if (acceptTask.IsCompleted)
                acceptTask.GetAwaiter().GetResult();

            AdmitConnections(token);
            UpdateClients();
            _world.Step();
            if (_world.Tick % SnapshotIntervalTicks == 0 && _clients.Count > 0)
            {
                var snapshot = ClientConnection3D.EncodeLine(_world.CreateSnapshot());
                SnapshotBytes.Record(snapshot.Length);
                foreach (var client in _clients.Values)
                    client.PublishSnapshot(snapshot);
            }

            var end = timer.Elapsed;
            TickWork.Record((end - start).TotalMilliseconds);
            deadline = AdvanceDeadline(deadline, end, step, out var rescheduled);
            if (rescheduled)
                Rescheduled.Add(1);

            // Socket I/O uses the thread pool. The simulation owns its timer and waits at
            // most one step before observing cancellation, without occupying a pool worker.
            TimeSpan wait;
            while ((wait = deadline - timer.Elapsed) > TimeSpan.Zero && !token.IsCancellationRequested)
            {
                if (sleeper is PrecisionSleepUniversal && wait < TimeSpan.FromMilliseconds(1))
                    wait = TimeSpan.FromMilliseconds(1);
                sleeper.Sleep(wait);
            }
        }
    }

    internal static TimeSpan AdvanceDeadline(TimeSpan previous, TimeSpan end, TimeSpan step, out bool rescheduled)
    {
        var next = previous + step;
        // A deadline exactly at "end" is already due and counts towards the catch-up budget.
        var earliest = end - step * (MaxCatchUpSteps - 1);
        rescheduled = next < earliest;
        return rescheduled ? earliest : next;
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var socket = await _listener.AcceptTcpClientAsync(token);
                try
                {
                    socket.NoDelay = true;
                    await _accepted.Writer.WriteAsync(socket, token);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (SocketException) when (token.IsCancellationRequested)
        {
        }
    }

    private void AdmitConnections(CancellationToken token)
    {
        for (var i = 0; i < AdmissionsPerTick && _clients.Count < MaxPlayers && _accepted.Reader.TryRead(out var socket); i++)
        {
            var id = ++_nextPlayerId;
            var hello = new HelloMessage3D
            {
                PlayerId = id,
                FixedDelta = AuthoritativeWorld3D.FixedDelta,
                Manifest = _manifest,
            };
            _clients.Add(id, new ClientConnection3D(socket, hello, token));
            _world.AddPlayer(id);
            Console.WriteLine($"Player {id} connected");
        }
    }

    private void UpdateClients()
    {
        _disconnected.Clear();
        foreach (var (id, connection) in _clients)
        {
            if (connection.Completion.IsCompleted)
            {
                connection.Completion.GetAwaiter().GetResult();
                _disconnected.Add(id);
                continue;
            }

            // One accepted input per fixed step; a small budget lets us discard stale sequences fairly.
            for (var i = 0; i < 8 && connection.Inputs.TryRead(out var input); i++)
            {
                if (_world.ApplyInput(id, input))
                    break;
            }
        }

        foreach (var id in _disconnected)
        {
            _clients.Remove(id);
            _world.RemovePlayer(id);
            Console.WriteLine($"Player {id} disconnected");
        }
    }
}
