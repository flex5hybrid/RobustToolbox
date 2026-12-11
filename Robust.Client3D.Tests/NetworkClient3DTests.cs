using System.Net;
using System.Net.Sockets;
using System.Text;
using NUnit.Framework;
using Robust.Shared3D;

namespace Robust.Client3D.Tests;

[TestFixture]
public sealed class NetworkClient3DTests
{
    [Test]
    public async Task RenderPauseKeepsLatestInterpolationWindowInOrder()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connect = NetworkClient3D.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, limit.Token);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        var frame = new StringBuilder().AppendLine(NetworkProtocol3D.Serialize(new HelloMessage3D
        {
            Manifest = WorldPackage3D.Load("world", _ => """{"version":1,"spawns":[[0,0,1]]}"""u8.ToArray()).Manifest,
            PlayerId = 7
        }));
        for (var tick = 1; tick <= 120; tick++)
            frame.AppendLine(NetworkProtocol3D.Serialize(new SnapshotMessage3D { ServerTick = tick, Players = [] }));
        await stream.WriteAsync(Encoding.UTF8.GetBytes(frame.ToString()), limit.Token);
        peer.Client.Shutdown(SocketShutdown.Send);
        using var client = await connect;
        while (client.Connected)
            await Task.Delay(1, limit.Token);
        var received = new List<long>();
        while (client.TryReadSnapshot(out var snapshot))
            received.Add(snapshot.ServerTick);
        Assert.That(received, Is.EqualTo(Enumerable.Range(121 - RemoteSnapshotBuffer3D.Capacity, RemoteSnapshotBuffer3D.Capacity)));
    }

    [Test]
    public async Task ClosingBeforeHelloCompletesTheHandshakeWithEof()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connect = NetworkClient3D.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, limit.Token);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        peer.Client.Shutdown(SocketShutdown.Send);
        Assert.That(async () => await connect, Throws.TypeOf<EndOfStreamException>());
    }
}

