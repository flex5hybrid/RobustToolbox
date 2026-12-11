using NUnit.Framework;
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
