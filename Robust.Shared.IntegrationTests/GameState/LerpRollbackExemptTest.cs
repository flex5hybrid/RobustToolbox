using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.GameObjects;
using Robust.Client.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.SimulationEnhanced;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

/// <summary>
/// RuCM Simulation Enhanced (R1, <see cref="SimCVars.LerpRollbackExempt"/>): interpolation writes no longer put an
/// entity into the prediction rollback set; only its transform is restored. The same server-driven movement is run
/// with the switch off and on, and everything the client simulation observes after each tick must be identical:
/// positions, rotations, spatial queries and the move events raised while applying states.
/// </summary>
[TestFixture, NonParallelizable]
internal sealed class LerpRollbackExemptTest : RobustIntegrationTest
{
    private const int Movers = 4;
    private const int Ticks = 30;

    [TearDown]
    public void TearDown()
    {
        SimOptions.LerpRollbackExempt = false;
    }

    private sealed class Trace
    {
        /// <summary>Per tick, per mover: local position, rotation and whether a spatial query at the authoritative
        /// position finds it.</summary>
        public readonly List<string> States = new();

        /// <summary>Per tick: move events raised during the client tick (rollback + state application + prediction).
        /// </summary>
        public readonly List<string> TickMoves = new();

        public int PredictedMoves;
        public int LerpWrites;
        public int MoversDirtyAfterFrame;
        public int PredictedMoverDirtyAfterFrame;
        public int MoversLerpWrittenAfterFrame;
    }

    [Test]
    public async Task ClientObservesTheSameSimulationWithAndWithoutTheSwitch()
    {
        var stock = await Run(exempt: false);
        var r1 = await Run(exempt: true);

        Assert.Multiple(() =>
        {
            // The scenario must actually exercise interpolation during prediction.
            Assert.That(stock.LerpWrites, Is.GreaterThan(Ticks), "interpolation did not run");
            Assert.That(r1.LerpWrites, Is.EqualTo(stock.LerpWrites));

            // Stock: interpolation puts every mover into the rollback set. R1: movers only interpolated are recorded
            // for the transform-only restore instead; the mover that prediction really moved stays in the set.
            Assert.That(stock.MoversDirtyAfterFrame, Is.GreaterThan(0));
            Assert.That(r1.MoversDirtyAfterFrame, Is.Zero);
            Assert.That(r1.PredictedMoverDirtyAfterFrame, Is.EqualTo(stock.PredictedMoverDirtyAfterFrame));
            Assert.That(r1.PredictedMoverDirtyAfterFrame, Is.GreaterThan(0));
            Assert.That(r1.MoversLerpWrittenAfterFrame, Is.GreaterThanOrEqualTo(stock.MoversDirtyAfterFrame));

            Assert.That(stock.TickMoves.Count(m => !m.EndsWith('|')), Is.GreaterThan(Ticks / 2), "no move events");
            Assert.That(stock.PredictedMoves, Is.GreaterThan(0), "prediction did not run");
            Assert.That(r1.PredictedMoves, Is.EqualTo(stock.PredictedMoves));

            Assert.That(r1.States, Is.EqualTo(stock.States));
            Assert.That(r1.TickMoves, Is.EqualTo(stock.TickMoves));
        });
    }

    [Test]
    public async Task ModificationTriggeredByAnInterpolationWriteIsStillRolledBack()
    {
        await using var pair = await StartConnectedPair();
        var (server, client) = (pair.Server, pair.Client);
        await SetSwitch(client, true);
        var (serverMovers, clientMovers) = await Setup(server, client);

        var xformSys = client.System<TransformSystem>();
        var dirty = client.System<ClientDirtySystem>();
        var timing = client.ResolveDependency<IGameTiming>();
        var target = clientMovers[0];
        var reacted = false;

        // A move event handler that changes a networked component of the moved entity is a real predicted
        // modification and must keep the entity in the rollback set.
        void OnMove(ref MoveEvent ev)
        {
            if (ev.Sender != target || !timing.InPrediction)
                return;

            reacted = true;
            client.EntMan.Dirty(target, client.EntMan.GetComponent<MetaDataComponent>(target));
        }

        var found = false;
        for (var tick = 0; tick < Ticks && !found; tick++)
        {
            await MoveOnServer(server, serverMovers, tick);
            await RunTicksSync(server, client, 1);

            await client.WaitPost(() =>
            {
                reacted = false;
                xformSys.OnGlobalMoveEvent += OnMove;
                try
                {
                    timing.TickRemainder = timing.TickPeriod / 2;
                    xformSys.FrameUpdate(0);
                }
                finally
                {
                    xformSys.OnGlobalMoveEvent -= OnMove;
                    // The integration loop runs its own frame after each tick; keep that one a no-op.
                    timing.TickRemainder = default;
                }

                if (!reacted)
                    return;

                found = true;
                Assert.That(dirty.DirtyEntities, Does.Contain(target));
                Assert.That(dirty.LerpWritten, Does.Contain(target));
            });
        }

        Assert.That(found, Is.True, "interpolation never moved the target during prediction");
    }

    private async Task<Trace> Run(bool exempt)
    {
        var trace = new Trace();

        await using var pair = await StartConnectedPair();
        var (server, client) = (pair.Server, pair.Client);
        await SetSwitch(client, exempt);
        var (serverMovers, clientMovers) = await Setup(server, client);

        var xformSys = client.System<TransformSystem>();
        var lookup = client.System<EntityLookupSystem>();
        var dirty = client.System<ClientDirtySystem>();
        var timing = client.ResolveDependency<IGameTiming>();
        var index = clientMovers.Select((uid, i) => (uid, i)).ToDictionary(x => x.uid, x => x.i);

        // The last mover is also moved by client prediction (deliberately mispredicted), so it is a real predicted
        // modification that must go through the stock rollback in both modes.
        var predictor = client.System<LerpRollbackPredictionTestSystem>();
        await client.WaitPost(() => predictor.Target = clientMovers[^1]);

        var moves = new List<string>();
        void OnMove(ref MoveEvent ev)
        {
            if (index.TryGetValue(ev.Sender, out var i))
                moves.Add($"{i}:{ev.NewPosition.Position}:{ev.NewRotation.Theta}");
        }

        for (var tick = 0; tick < Ticks; tick++)
        {
            await MoveOnServer(server, serverMovers, tick);

            await server.WaitRunTicks(1);
            await client.WaitPost(() => xformSys.OnGlobalMoveEvent += OnMove);
            await client.WaitRunTicks(1);

            await client.WaitPost(() =>
            {
                xformSys.OnGlobalMoveEvent -= OnMove;
                trace.TickMoves.Add($"{tick}|{string.Join(";", moves.Order())}");
                moves.Clear();

                foreach (var uid in clientMovers)
                {
                    var xform = client.EntMan.GetComponent<TransformComponent>(uid);
                    var world = xformSys.GetWorldPosition(xform);
                    var hit = lookup.GetEntitiesIntersecting(xform.MapID, Box2.CenteredAround(world, new Vector2(0.01f)))
                        .Contains(uid);
                    trace.States.Add($"{tick}|{index[uid]}|{xform.LocalPosition}|{xform.LocalRotation.Theta}|{hit}");
                }

                // One interpolation frame halfway through the tick, as the render loop would run it.
                var before = clientMovers.Select(u => client.EntMan.GetComponent<TransformComponent>(u).LocalPosition)
                    .ToArray();
                timing.TickRemainder = timing.TickPeriod / 2;
                xformSys.FrameUpdate(0);
                timing.TickRemainder = default;

                for (var i = 0; i < clientMovers.Length; i++)
                {
                    if (client.EntMan.GetComponent<TransformComponent>(clientMovers[i]).LocalPosition != before[i])
                        trace.LerpWrites++;

                    if (dirty.DirtyEntities.Contains(clientMovers[i]))
                    {
                        if (i == clientMovers.Length - 1)
                            trace.PredictedMoverDirtyAfterFrame++;
                        else
                            trace.MoversDirtyAfterFrame++;
                    }

                    if (dirty.LerpWritten.Contains(clientMovers[i]))
                        trace.MoversLerpWrittenAfterFrame++;
                }
            });
        }

        trace.PredictedMoves = predictor.Moves;
        return trace;
    }

    /// <summary>
    /// The client applies <see cref="SimCVars"/> at startup, so the switch is set through its CVar afterwards.
    /// </summary>
    private static async Task SetSwitch(ClientIntegrationInstance client, bool value)
    {
        await client.WaitPost(() =>
        {
            client.CfgMan.SetCVar(SimCVars.LerpRollbackExempt, value);
            SimOptions.LerpRollbackExempt = value;
        });
    }

    private static async Task MoveOnServer(ServerIntegrationInstance server, EntityUid[] movers, int tick)
    {
        await server.WaitPost(() =>
        {
            var xformSys = server.System<SharedTransformSystem>();
            for (var i = 0; i < movers.Length; i++)
            {
                var xform = server.EntMan.GetComponent<TransformComponent>(movers[i]);
                xformSys.SetLocalPosition(movers[i], xform.LocalPosition + new Vector2(0.05f * (i + 1), 0.02f), xform);

                // Every other mover also turns, so rotation interpolation is covered as well.
                if (i % 2 == 0)
                    xformSys.SetLocalRotation(movers[i], xform.LocalRotation + Angle.FromDegrees(3 + tick % 5), xform);
            }
        });
    }

    private async Task<(EntityUid[] Server, EntityUid[] Client)> Setup(
        ServerIntegrationInstance server,
        ClientIntegrationInstance client)
    {
        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPVS, true));
        await client.WaitPost(() => Assert.That(client.CfgMan.GetCVar(CVars.NetPredict), Is.True));

        EntityUid map = default;
        await server.WaitPost(() => map = server.System<SharedMapSystem>().CreateMap());
        await RunTicksSync(server, client, 10);

        var movers = new EntityUid[Movers];
        var nets = new NetEntity[Movers];
        await server.WaitPost(() =>
        {
            var player = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);

            for (var i = 0; i < Movers; i++)
            {
                movers[i] = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(i * 2, 1)));
                nets[i] = server.EntMan.GetNetEntity(movers[i]);
            }
        });

        await RunTicksSync(server, client, 10);

        var clientMovers = nets.Select(n => client.EntMan.GetEntity(n)).ToArray();
        await client.WaitPost(() =>
        {
            foreach (var uid in clientMovers)
                Assert.That(client.EntMan.EntityExists(uid), Is.True);
        });

        return (movers, clientMovers);
    }

    /// <summary>
    /// Client-side predicted movement for <see cref="Run"/>: every predicted tick nudges the target off its server
    /// path.
    /// </summary>
    public sealed class LerpRollbackPredictionTestSystem : EntitySystem
    {
        [Dependency] private INetManager _net = default!;
        [Dependency] private IGameTiming _timing = default!;
        [Dependency] private SharedTransformSystem _xform = default!;

        public EntityUid? Target;
        public int Moves;

        public override void Update(float frameTime)
        {
            if (!_net.IsClient || !_timing.InPrediction || Target is not { } target || !Exists(target))
                return;

            var xform = Transform(target);
            _xform.SetLocalPosition(target, xform.LocalPosition + new Vector2(0, 0.01f), xform);
            Moves++;
        }
    }
}
