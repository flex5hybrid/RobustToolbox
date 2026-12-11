using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using NUnit.Framework;
using Robust.Shared3D;

namespace Robust.Server3D.Tests;

[TestFixture]
public sealed class SessionLifecycleTests
{
    [Test]
    public void PauseSchedulesAtMostFourAlreadyDueSteps()
    {
        var step = TimeSpan.FromTicks(83333);
        var now = step * 30;
        var next = AuthoritativeServer3D.AdvanceDeadline(TimeSpan.Zero, now, step, out var rescheduled);
        Assert.That(rescheduled, Is.True);
        var due = 0;
        while (next <= now)
        {
            due++;
            next = AuthoritativeServer3D.AdvanceDeadline(next, now, step, out rescheduled);
            Assert.That(rescheduled, Is.False);
        }
        Assert.That(due, Is.EqualTo(4));
        Assert.That(next, Is.EqualTo(now + step));
    }

    [Test]
    public async Task ReconnectedPlayerStartsWithFreshInputsAfterServerPause()
    {
        var world = Encoding.UTF8.GetBytes("""{"version":1,"name":"fixture","spawns":[[0,0,1]],"objects":[]}""");
        var identity = WorldResourceIdentity3D.Create("Worlds/fixture.json", world);
        var server = new AuthoritativeServer3D(0, WorldDefinition3DLoader.Load(world), identity);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var injected = 0;
        var rescheduled = 0L;
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Robust.Server3D")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<int>((instrument, _, _, _) =>
        {
            if (instrument.Name == "server3d.snapshot.bytes" && Interlocked.Exchange(ref injected, 1) == 0)
                Thread.Sleep(125);
        });
        meter.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "server3d.tick.rescheduled")
                Interlocked.Add(ref rescheduled, value);
        });
        meter.Start();
        var run = server.RunAsync(null, token);
        var previousId = 0;
        long lastTick = 0;
        try
        {
            for (var index = 0; index < 8; index++)
            {
                using var socket = new TcpClient();
                await socket.ConnectAsync(server.LocalEndpoint, token);
                var stream = socket.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var hello = NetworkProtocol3D.Deserialize<HelloMessage3D>((await reader.ReadLineAsync(token))!)!;
                Assert.That(hello.PlayerId, Is.GreaterThan(previousId));
                var sawFreshAck = false;
                do
                {
                    var full = NetworkProtocol3D.Deserialize<SnapshotMessage3D>((await reader.ReadLineAsync(token))!)!;
                    Assert.That(full.ServerTick, Is.GreaterThan(lastTick));
                    lastTick = full.ServerTick;
                    var player = full.Players.Single(p => p.PlayerId == hello.PlayerId);
                    if (!sawFreshAck)
                    {
                        Assert.That(player.AcknowledgedInput, Is.Zero);
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(NetworkProtocol3D.Serialize(new InputMessage3D { Sequence = 1, Jump = true }) + "\n"), token);
                        sawFreshAck = true;
                    }
                    else if (player.AcknowledgedInput == 1 && full.Players.Length == 1)
                        break;
                } while (true);
                previousId = hello.PlayerId;
            }
        }
        finally
        {
            await limit.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.That(rescheduled, Is.Positive);
    }

    [Test]
    public async Task DisconnectedSocketAndUnsentFrameAreCollectible()
    {
        var (session, frame) = await CloseSessionWithQueuedFrame();
        // Socket completions can resume this test inline before the I/O stack releases its locals.
        for (var attempt = 0; attempt < 20 && (session.IsAlive || frame.IsAlive); attempt++)
        {
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.That(session.IsAlive, Is.False);
        Assert.That(frame.IsAlive, Is.False);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference, WeakReference)> CloseSessionWithQueuedFrame()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var slowPeer = new TcpClient { ReceiveBufferSize = 1024 };
        var connect = slowPeer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
        var accepted = await listener.AcceptTcpClientAsync(limit.Token);
        await connect;
        accepted.SendBufferSize = 4096;
        var session = new ClientConnection3D(accepted, new HelloMessage3D { WorldResource = "world", WorldSha256 = "sha" }, limit.Token);
        var payload = new byte[512 * 1024];
        var refs = (new WeakReference(session), new WeakReference(payload));
        session.PublishSnapshot(payload);
        slowPeer.Dispose();
        await session.Completion.WaitAsync(limit.Token);
        return refs;
    }
}

