using NUnit.Framework;
using System.Numerics;
using Robust.Client.GameStates;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

public sealed class AppliedSnapshotAckTest : RobustIntegrationTest
{
    [Test]
    public async Task SlowObserverCoalescesMotionAndRecoversTheLatestPose()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        using var fast = StartClient(new ClientIntegrationOptions { Pool = false });
        using var slow = StartClient(new ClientIntegrationOptions { Pool = false });
        await ConnectClient(server, fast, "Fast");
        await ConnectClient(server, slow, "Slow");
        for (var i = 0; i < 10; i++)
            await TickBoth();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 180);
        });

        EntityUid actor = default;
        NetEntity netActor = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var coordinates = new EntityCoordinates(map, default);
            actor = server.EntMan.SpawnAttachedTo(null, coordinates);
            netActor = server.EntMan.GetNetEntity(actor);
            Assert.That(server.PlayerMan.Sessions, Has.Length.EqualTo(2));
            foreach (var user in server.PlayerMan.Sessions)
            {
                var viewer = server.EntMan.SpawnAttachedTo(null, coordinates);
                server.PlayerMan.SetAttachedEntity(user, viewer);
                server.PlayerMan.JoinGame(user);
            }
        });

        async Task TickBoth()
        {
            await server.WaitRunTicks(1);
            await Task.WhenAll(fast.WaitRunTicks(1), slow.WaitRunTicks(1));
        }
        for (var i = 0; i < 24; i++)
            await TickBoth();
        await slow.WaitPost(() => Assert.That(slow.EntMan.TryGetEntity(netActor, out _), Is.True));
        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPvsUnackedByteBudget, 512));

        var deferred = 0;
        var lastWasDeferred = false;
        const int steps = 80;
        for (var i = 1; i <= steps; i++)
        {
            var position = new Vector2(i / 128f, 0);
            await server.WaitPost(() => server.System<SharedTransformSystem>().SetLocalPosition(actor, position));
            await server.WaitRunTicks(1);
            await Task.WhenAll(fast.WaitRunTicks(1), slow.WaitPost(slow.NetMan.ProcessPackets));
            await server.WaitPost(() =>
            {
                var sessions = server.System<PvsSystem>().PlayerData.Values;
                var stalled = sessions.Single(s => s.Session.Name == "Slow");
                var healthy = sessions.Single(s => s.Session.Name == "Fast");
                Assert.That(stalled.SupportsAppliedAcks, Is.True);
                Assert.That(healthy.DeferredMovement, Is.False);
                Assert.That(lastWasDeferred && stalled.DeferredMovement, Is.False);
                if (stalled.DeferredMovement)
                    deferred++;
                lastWasDeferred = stalled.DeferredMovement;
            });
        }
        TestContext.Out.WriteLine($"Deferred {deferred} of {steps} movement updates for the stalled observer.");
        Assert.That(deferred, Is.GreaterThan(0));
        for (var i = 0; i < steps + 12; i++)
            await TickBoth();
        await slow.WaitPost(() =>
        {
            var uid = slow.EntMan.GetEntity(netActor);
            Assert.That(slow.EntMan.GetComponent<TransformComponent>(uid).LocalPosition,
                Is.EqualTo(new Vector2(steps / 128f, 0)));
        });
        await DisconnectClient(server, fast);
        await DisconnectClient(server, slow);
    }

    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task ReliableSendAndBufferAdmissionDoNotAdvanceBaseline(bool culling, bool asyncSend)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        using var client = StartClient(new ClientIntegrationOptions { Pool = false });
        await ConnectClient(server, client);
        await RunTicksSync(server, client, 8);

        PvsSession session = default!;
        NetEntity player = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, culling);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncSend);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 0);
            var user = server.PlayerMan.Sessions.Single();
            var map = server.System<SharedMapSystem>().CreateMap();
            var entity = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, default));
            player = server.EntMan.GetNetEntity(entity);
            server.PlayerMan.SetAttachedEntity(user, entity);
            server.PlayerMan.JoinGame(user);
        });

        // Drain the receive queue without advancing the simulation or applying a snapshot.
        for (var i = 0; i < 6; i++)
        {
            await server.WaitRunTicks(1);
            await client.WaitPost(client.NetMan.ProcessPackets);
        }
        await server.WaitRunTicks(1);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections(); // Join both asynchronous writers before inspecting session state.
            session = pvs.PlayerData.Values.Single();
            Assert.That(session.LastSubmittedTick, Is.GreaterThan(GameTick.Zero));
            Assert.That(session.LastReceivedAck, Is.EqualTo(GameTick.Zero));
        });

        await RunTicksSync(server, client, 16);
        GameTick ackBeforeReset = default;
        await server.WaitPost(() =>
        {
            ackBeforeReset = session.LastReceivedAck;
            Assert.That(ackBeforeReset, Is.GreaterThan(GameTick.Zero));
        });
        await client.WaitPost(() =>
        {
            Assert.That(client.EntMan.TryGetEntity(player, out _), Is.True);
            client.ResolveDependency<IClientGameStateManager>().RequestFullState();
            // A real, previously acknowledged tick arrives after the request on an unordered channel.
            client.NetMan.ClientSendMessage(new MsgStateAck { Sequence = ackBeforeReset });
        });
        await server.WaitRunTicks(3);
        await server.WaitPost(() =>
        {
            server.System<PvsSystem>().ProcessDisconnections();
            Assert.That(session.RequestedFull, Is.True);
            Assert.That(session.LastReceivedAck, Is.LessThan(session.MinimumAckTick));
            Assert.That(session.FromTick, Is.EqualTo(GameTick.Zero));
        });

        await RunTicksSync(server, client, 16);
        await server.WaitPost(() =>
        {
            Assert.That(session.RequestedFull, Is.False);
            Assert.That(session.LastReceivedAck, Is.GreaterThanOrEqualTo(session.MinimumAckTick));
        });
        await DisconnectClient(server, client);
        await server.WaitPost(() =>
        {
            Assert.That(((IServerNetManager) server.NetMan).TryServerSendMessage(new MsgState(), session.Channel),
                Is.EqualTo(ServerSendResult.Disconnected));
        });
    }
}
