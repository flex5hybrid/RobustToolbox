using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared3D;

namespace Robust.Server3D.Tests;

[TestFixture]
public sealed class SlowReaderTests
{
    [Test]
    public async Task BlockedSocketKeepsLatestCompleteSnapshotAndShutsDown()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var slow = new TcpClient { ReceiveBufferSize = 1024 };
            var connect = slow.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
            using var sender = await listener.AcceptTcpClientAsync(limit.Token);
            await connect;
            sender.SendBufferSize = 4096;
            var stream = sender.GetStream();
            var outbox = new SnapshotOutbox3D();
            var hello = Encoding.UTF8.GetBytes("hello\n");

            // Fill the real TCP window and sender buffer before giving the socket to the writer.
            // A pending write proves transport backpressure without relying on fixed sleeps.
            var padding = new byte[16384];
            Array.Fill(padding, (byte)' ');
            var writes = 0;
            Task blocked;
            while (true)
            {
                blocked = stream.WriteAsync(padding, limit.Token).AsTask();
                writes++;
                try
                {
                    await blocked.WaitAsync(TimeSpan.FromMilliseconds(50), limit.Token);
                }
                catch (TimeoutException)
                {
                    break;
                }
            }

            async Task RunWriter()
            {
                // Model the existing in-flight frame. Never issue concurrent writes on a socket.
                await blocked;
                await outbox.WriteAsync(stream, hello, limit.Token);
            }

            var pump = RunWriter();
            for (var tick = 1; tick <= 120; tick++)
            {
                var full = new SnapshotMessage3D { ServerTick = tick, Players = [] };
                outbox.Publish(ClientConnection3D.EncodeLine(full));
            }

            var incoming = slow.GetStream();
            var discarded = new byte[padding.Length];
            for (var n = 0; n < writes; n++)
                await incoming.ReadExactlyAsync(discarded, limit.Token);
            using var reader = new StreamReader(incoming, leaveOpen: true);
            Assert.That(await reader.ReadLineAsync(limit.Token), Is.EqualTo("hello"));
            long seen = 0;
            while (seen < 120)
            {
                var frame = await reader.ReadLineAsync(limit.Token);
                var tick = NetworkProtocol3D.Deserialize<SnapshotMessage3D>(frame!)!.ServerTick;
                Assert.That(tick, Is.GreaterThan(seen));
                seen = tick;
            }

            await limit.CancelAsync();
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
            }
            TestContext.Out.WriteLine($"Non-reading TCP peer: {writes * padding.Length} bytes submitted before the first blocked write.");
        }
        finally
        {
            listener.Stop();
        }
    }
}
