using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.SimulationEnhanced;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

/// <summary>
/// RuCM Simulation Enhanced (R2, <see cref="SimCVars.RollbackDirtyComponents"/>): the rollback of a dirty entity
/// visits only the components recorded as modified or added. The same server simulation and the same client
/// prediction (component modifications, predicted additions and removals, movement) run with the switch off and on;
/// after every tick the client must hold the same components with the same values and the same modification ticks.
/// In Debug builds the rollback additionally checks every dirty entity for a modification that was not recorded.
/// </summary>
[TestFixture, NonParallelizable]
internal sealed class RollbackDirtyComponentsTest : RobustIntegrationTest
{
    private const int Entities = 4;
    private const int Ticks = 30;

    private sealed class Trace
    {
        public readonly List<string> States = new();
        public int FirstPredictions;
        public int RecordedEntities;
        public int Predictions;
        public int MaxPooledEntityStates;
    }

    [TearDown]
    public void TearDown()
    {
        SimOptions.EntityStatePooling = false;
    }

    /// <summary>
    /// N2 (<see cref="SimCVars.EntityStatePooling"/>): the same simulation with received entity states and component
    /// change arrays reused. The client must observe exactly the same, and the pool must actually be fed.
    /// </summary>
    [Test]
    public async Task PooledEntityStatesMatchStock()
    {
        var stock = await Run(r2: false);
        var n2 = await Run(r2: false, n2: true);
        var both = await Run(r2: true, n2: true);

        Assert.Multiple(() =>
        {
            Assert.That(stock.MaxPooledEntityStates, Is.Zero);
            Assert.That(n2.MaxPooledEntityStates, Is.GreaterThan(0), "nothing was returned to the pool");
            Assert.That(n2.States, Is.EqualTo(stock.States));
            Assert.That(both.States, Is.EqualTo(stock.States));
        });
    }

    [Test]
    public async Task RollbackOfRecordedComponentsMatchesStock()
    {
        var stock = await Run(r2: false);
        var r2 = await Run(r2: true);

        Assert.Multiple(() =>
        {
            Assert.That(stock.Predictions, Is.GreaterThan(Ticks), "prediction did not run");
            Assert.That(r2.Predictions, Is.EqualTo(stock.Predictions));
            Assert.That(stock.FirstPredictions, Is.LessThan(stock.Predictions), "no tick was predicted twice, so nothing was rolled back");
            Assert.That(stock.RecordedEntities, Is.Zero);
            Assert.That(r2.RecordedEntities, Is.GreaterThan(0), "R2 recorded nothing");
            // Server changes reach the client: entity 3 is moved only by the server.
            Assert.That(stock.States.Where(x => x.Split('|')[1] == "3").Select(x => x.Split('|')[2]).Distinct().Count(),
                Is.GreaterThan(Ticks / 2), "server state never reached the client");
            Assert.That(stock.States.Any(x => System.Text.RegularExpressions.Regex.IsMatch(x, @"=-?\d{3}")), Is.True,
                "server component changes never reached the client");
            Assert.That(r2.States, Is.EqualTo(stock.States));
        });
    }

    [Test]
    public async Task SwitchTrackingWhilePredictionIsOutstanding()
    {
        var stock = await Run(false);
        var toggled = await Run(false, toggle: true);
        Assert.That(toggled.RecordedEntities, Is.GreaterThan(0));
        Assert.That(toggled.States, Is.EqualTo(stock.States));
    }

    private async Task<Trace> Run(bool r2, bool n2 = false, bool toggle = false)
    {
        var trace = new Trace();

        await using var pair = await StartConnectedPair();
        var (server, client) = (pair.Server, pair.Client);
        await client.WaitPost(() =>
        {
            client.CfgMan.SetCVar(SimCVars.RollbackDirtyComponents, r2);
            client.CfgMan.SetCVar(SimCVars.EntityStatePooling, n2);
            SimOptions.EntityStatePooling = n2;
            EntityStatePool.Clear();
        });
        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPVS, true));

        EntityUid map = default;
        await server.WaitPost(() => map = server.System<SharedMapSystem>().CreateMap());
        await RunTicksSync(server, client, 10);

        var serverEnts = new EntityUid[Entities];
        var nets = new NetEntity[Entities];
        await server.WaitPost(() =>
        {
            var player = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);

            for (var i = 0; i < Entities; i++)
            {
                serverEnts[i] = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(i * 2, 1)));
                server.EntMan.AddComponent<RollbackR2TestComponent>(serverEnts[i]);
                nets[i] = server.EntMan.GetNetEntity(serverEnts[i]);
            }
        });
        await RunTicksSync(server, client, 10);

        var ents = nets.Select(n => client.EntMan.GetEntity(n)).ToArray();
        var predictor = client.System<RollbackR2PredictionTestSystem>();
        var dirty = client.System<ClientDirtySystem>();
        await client.WaitPost(() =>
        {
            foreach (var uid in ents)
                Assert.That(client.EntMan.EntityExists(uid), Is.True);
            predictor.Targets = ents;
        });

        for (var tick = 0; tick < Ticks; tick++)
        {
            var t = tick;
            if (toggle && t is 3 or 13 or 18)
                await client.WaitPost(() => client.CfgMan.SetCVar(SimCVars.RollbackDirtyComponents, t != 13));
            await server.WaitPost(() =>
            {
                var xformSys = server.System<SharedTransformSystem>();
                for (var i = 0; i < Entities; i++)
                {
                    // Server changes: every entity moves, every other one also changes its test component.
                    var xform = server.EntMan.GetComponent<TransformComponent>(serverEnts[i]);
                    xformSys.SetLocalPosition(serverEnts[i], xform.LocalPosition + new Vector2(0.05f, 0.01f * i), xform);
                    if ((i + t) % 2 == 0 && server.EntMan.TryGetComponent(serverEnts[i], out RollbackR2TestComponent? comp))
                    {
                        comp.Value += 100;
                        server.EntMan.Dirty(serverEnts[i], comp);
                    }
                }
            });

            await server.WaitRunTicks(1);
            await client.WaitRunTicks(1);

            await client.WaitPost(() =>
            {
                trace.RecordedEntities += dirty.ModifiedComponents.Count;
                trace.MaxPooledEntityStates = System.Math.Max(trace.MaxPooledEntityStates, EntityStatePool.StateCount);
                for (var i = 0; i < Entities; i++)
                {
                    var uid = ents[i];
                    var xform = client.EntMan.GetComponent<TransformComponent>(uid);
                    var meta = client.EntMan.GetComponent<MetaDataComponent>(uid);
                    var comps = string.Join(",", meta.NetComponents
                        .OrderBy(kv => kv.Key)
                        .Select(kv => $"{kv.Key}@{kv.Value.LastModifiedTick}"
                                      + (kv.Value is RollbackR2TestComponent c ? $"={c.Value}" : "")
                                      + (kv.Value is RollbackR2AddedTestComponent a ? $"={a.Value}" : "")));
                    trace.States.Add($"{t}|{i}|{xform.LocalPosition}|{comps}");
                }
            });
        }

        trace.Predictions = predictor.Predictions;
        trace.FirstPredictions = predictor.FirstPredictions;
        await client.WaitPost(() =>
        {
            client.CfgMan.SetCVar(SimCVars.RollbackDirtyComponents, false);
            client.CfgMan.SetCVar(SimCVars.EntityStatePooling, false);
            SimOptions.EntityStatePooling = false;
            EntityStatePool.Clear();
        });
        return trace;
    }

    /// <summary>
    /// Client prediction for <see cref="Run"/>: deliberately mispredicts, so every predicted change is rolled back.
    /// </summary>
    public sealed class RollbackR2PredictionTestSystem : EntitySystem
    {
        [Dependency] private INetManager _net = default!;
        [Dependency] private IGameTiming _timing = default!;
        [Dependency] private SharedTransformSystem _xform = default!;

        public EntityUid[]? Targets;
        public int Predictions;
        public int FirstPredictions;

        public override void Update(float frameTime)
        {
            if (!_net.IsClient || !_timing.InPrediction || Targets is not { } targets)
                return;

            Predictions++;
            var tick = (int) _timing.CurTick.Value;

            // 0: test component modified and the entity moved.
            if (TryComp(targets[0], out RollbackR2TestComponent? comp0))
            {
                comp0.Value += 1;
                Dirty(targets[0], comp0);
            }

            var xform = Transform(targets[0]);
            _xform.SetLocalPosition(targets[0], xform.LocalPosition + new Vector2(0, 0.01f), xform);

            // 1: a networked component the server never added appears during prediction, sometimes modified again.
            var added = EnsureComp<RollbackR2AddedTestComponent>(targets[1]);
            if (tick % 2 == 0)
            {
                added.Value += 1;
                Dirty(targets[1], added);
            }

            // 2: predicted removal of a server component.
            if (tick % 3 == 0)
                RemComp<RollbackR2TestComponent>(targets[2]);

            // 3: modified on alternate ticks only, so it is sometimes dirty and sometimes not.
            if (tick % 2 == 1 && TryComp(targets[3], out RollbackR2TestComponent? comp3))
            {
                comp3.Value -= 1;
                Dirty(targets[3], comp3);
            }

            if (_timing.IsFirstTimePredicted)
                FirstPredictions++;
        }
    }
}

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class RollbackR2TestComponent : Component
{
    [DataField, AutoNetworkedField]
    public int Value;
}

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class RollbackR2AddedTestComponent : Component
{
    [DataField, AutoNetworkedField]
    public int Value;
}
