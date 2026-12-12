using System;
using System.Numerics;
using Robust.Client.GameStates;
using Robust.Client.Timing;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Timing;
using Robust.UnitTesting;

namespace Robust.Benchmarks.ClientCache;

internal sealed class NetworkWorkload
{
    private const int ComponentCount = 8;
    private readonly int _entities;
    private readonly GameStateProcessor _processor;
    private readonly GameState _full;
    private readonly GameState[] _updates;

    public NetworkWorkload(int entities)
    {
        _entities = entities;
        _processor = new GameStateProcessor(null!, new ClientGameTiming(), new DummySawmill());
        _full = MakeState(0, 1, full: true);
        _updates = new GameState[8];
        for (var i = 0; i < _updates.Length; i++)
            _updates[i] = MakeState(1, (uint) i + 2, full: false);

        _processor.UpdateFullRep(_full);
    }

    public Func<int, (long Work, long Checksum)> GetStep(string scenario) => scenario switch
    {
        "network" => Update,
        "resync" => Resync,
        "rollback-lookup" => RollbackLookup,
        "state-history" => PrepareHistory(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    private Func<int, (long Work, long Checksum)> PrepareHistory()
    {
        var timing = new ClientGameTiming { LastRealTick = new GameTick(1) };
        var processor = new GameStateProcessor(null!, timing, new DummySawmill())
        {
            SkipCoveredStateTicks = Environment.GetEnvironmentVariable("RTCOA_BENCH_STATE_RANGES") == "true",
            CompactStateHistory = Environment.GetEnvironmentVariable("RTINFRA_BENCH_COMPACT_HISTORY") == "true"
        };
        var count = Math.Min(_entities, 512);
        for (var i = 0; i < count; i++)
        {
            var from = 1 + i * 17 % count;
            var to = from + 32 + i % 7;
            processor.AddNewState(new GameState(new GameTick((uint) from), new GameTick((uint) to), 0, default, default, default));
        }
        return _ => (processor.StateCount, processor.GetApplicableStateCount());
    }

    private GameState MakeState(uint from, uint to, bool full)
    {
        var tick = new GameTick(to);
        var entities = new EntityState[_entities];
        for (var i = 0; i < entities.Length; i++)
        {
            var changes = new ComponentChange[full ? ComponentCount : 2];
            for (var j = 0; j < changes.Length; j++)
            {
                var id = (ushort) ((full ? j : (to + j) % ComponentCount) * 3 + 1);
                var state = new PointLightComponentState { Offset = new Vector2(i, to) };
                changes[j] = new(id, state, tick);
            }

            entities[i] = new(new NetEntity(i + 1), changes, tick);
        }

        return new(new GameTick(from), tick, 0, entities, default, default);
    }

    private (long, long) Update(int iteration)
    {
        _processor.UpdateFullRep(_updates[iteration % _updates.Length]);
        return (_entities * 2L, _processor.GetFullRep().Count);
    }

    private (long, long) Resync(int iteration)
    {
        _processor.UpdateFullRep(_full);
        return (_entities * (long) ComponentCount, _processor.GetFullRep().Count);
    }

    private (long, long) RollbackLookup(int iteration)
    {
        long checksum = 0;
        for (var i = 0; i < _entities; i++)
        {
            var entity = new NetEntity(_entities - i);
            var states = _processor.GetLastServerStates(entity);
            foreach (var state in states.Values)
            {
                if (state is PointLightComponentState light)
                    checksum += (long) light.Offset.X;
            }
        }

        return (_entities * (long) ComponentCount, checksum);
    }
}
