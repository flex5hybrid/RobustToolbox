using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Sockets;
using System.Text;
using System.Diagnostics.Metrics;
using NUnit.Framework;
using Robust.Shared3D;

namespace Robust.Server3D.Tests;

[TestFixture]
public sealed class NetworkLoopTests
{
    [TestCase(1, 0)]
    [TestCase(16, 0)]
    [TestCase(64, 0)]
    [TestCase(1, 7200, Explicit = true)]
    [TestCase(16, 7200, Explicit = true)]
    [TestCase(64, 7200, Explicit = true)]
    public async Task ServerPublishesAppliedInputsWhileOtherClientsAreIdle(int count, int minimumTicks)
    {
        var world = Encoding.UTF8.GetBytes("""{"version":1,"name":"fixture","spawns":[[0,0,1]],"objects":[]}""");
        var identity = WorldResourceIdentity3D.Create("Worlds/fixture.json", world);
        var server = new AuthoritativeServer3D(0, WorldDefinition3DLoader.Load(world), identity);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(minimumTicks > 0 ? 180 : 15));
        var token = lifetime.Token;
        var samples = new List<double>();
        var lateness = new List<double>();
        var replaced = 0L;
        var payloads = new List<int>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Robust.Server3D")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == "server3d.tick.work")
                samples.Add(value);
            else if (instrument.Name == "server3d.tick.lateness")
                lateness.Add(value);
        });
        meter.SetMeasurementEventCallback<int>((_, value, _, _) => payloads.Add(value));
        meter.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "server3d.snapshot.replaced")
                Interlocked.Add(ref replaced, value);
        });
        meter.Start();

        var running = server.RunAsync(null, token);
        var sockets = new List<TcpClient>();
        try
        {
            for (var i = 0; i < count; i++)
            {
                var client = new TcpClient { ReceiveBufferSize = 1024 };
                sockets.Add(client);
                await client.ConnectAsync(server.LocalEndpoint.Address, server.LocalEndpoint.Port, token);
            }

            // The first clients do not consume snapshots. The last client must still join, send, and get ACKs.
            var stream = sockets[^1].GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            var first = await reader.ReadLineAsync(token);
            Assert.That(NetworkProtocol3D.ReadKind(first!), Is.EqualTo("hello"));
            var hello = NetworkProtocol3D.Deserialize<HelloMessage3D>(first!)!;
            Assert.That(hello.WorldSha256, Is.EqualTo(identity.Sha256));
            Assert.That(hello.ProtocolVersion, Is.EqualTo(NetworkProtocol3D.Version));

            // Split the first UTF-8 frame and coalesce the remaining frames in the next socket write.
            var lines = string.Join("\n", Enumerable.Range(1, 15).Select(seq =>
                NetworkProtocol3D.Serialize(new InputMessage3D { Sequence = (ulong)seq, MovementX = 0.1f, Jump = seq == 5 })));
            var bytes = Encoding.UTF8.GetBytes("\uFEFF" + lines + "\n");
            await stream.WriteAsync(bytes.AsMemory(0, 9), token);
            await stream.WriteAsync(bytes.AsMemory(9), token);

            long previousTick = -1;
            ulong previousAck = 0;
            ulong latestSent = 15;
            var nextInputTick = 120L;
            while (previousAck != latestSent || previousTick < minimumTicks)
            {
                var line = await reader.ReadLineAsync(token);
                Assert.That(NetworkProtocol3D.ReadKind(line!), Is.EqualTo("snapshot"));
                var snapshot = NetworkProtocol3D.Deserialize<SnapshotMessage3D>(line!)!;
                var player = snapshot.Players.Single(p => p.PlayerId == hello.PlayerId);
                Assert.That(snapshot.ServerTick, Is.GreaterThan(previousTick));
                Assert.That(player.AcknowledgedInput, Is.GreaterThanOrEqualTo(previousAck).And.LessThanOrEqualTo(latestSent));
                if (previousTick >= 0)
                    Assert.That(player.AcknowledgedInput - previousAck, Is.LessThanOrEqualTo((ulong)(snapshot.ServerTick - previousTick)));
                previousTick = snapshot.ServerTick;
                previousAck = player.AcknowledgedInput;
                if (previousTick >= nextInputTick && previousTick < minimumTicks)
                {
                    latestSent++;
                    var lineToSend = NetworkProtocol3D.Serialize(new InputMessage3D { Sequence = latestSent, Jump = true });
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(lineToSend + "\n"), token);
                    nextInputTick = previousTick + 120;
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            try
            {
                await running.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                foreach (var socket in sockets)
                    socket.Dispose();
            }
        }

        Assert.That(samples, Is.Not.Empty);
        Assert.That(payloads, Is.Not.Empty);
        if (minimumTicks > 0 && count > 1)
            Assert.That(replaced, Is.Positive, "Non-reading sessions must accumulate actual transport backpressure.");
        samples.Sort();
        lateness.Sort();
        TestContext.Out.WriteLine($"sessions={count}, ticks={samples.Count}, tickWorkP99={samples[(int)Math.Ceiling(samples.Count * 0.99) - 1]:F3}ms, latenessP99={lateness[(int)Math.Ceiling(lateness.Count * 0.99) - 1]:F3}ms, replacedFrames={replaced}, maxSnapshotBytes={payloads.Max()}");
    }
}
