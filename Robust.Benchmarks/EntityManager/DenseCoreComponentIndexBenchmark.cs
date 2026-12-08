using System;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using JetBrains.Annotations;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.SimulationEnhanced;
using Robust.UnitTesting.Server;

namespace Robust.Benchmarks.EntityManager;

/// <summary>
/// RuCM Simulation Enhanced, ECS storage prototype: the real <see cref="Robust.Shared.GameObjects.EntityManager"/>
/// with <see cref="SimCVars.DenseCoreComponentIndex"/> off and on, on a world with deleted-entity holes and nesting.
/// Goes through the real lookup APIs, including the
/// <c>Deleted</c> check, the cast and the query struct.
/// </summary>
/// <remarks>
/// "Dense = false" also pays the extra null check this prototype adds to the generic lookups. To see that cost,
/// compare against the same benchmark on the parent commit, which has no dense index at all.
/// </remarks>
[MemoryDiagnoser]
public partial class DenseCoreComponentIndexBenchmark
{
    private ISimulation _simulation = default!;
    private IEntityManager _ents = default!;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityUid[] _lookups = default!;
    private bool _previous;

    [UsedImplicitly]
    [Params(false, true)]
    public bool Dense;

    /// <summary>Live entities after setup; twice as many ids were allocated.</summary>
    [UsedImplicitly]
    [Params(5_000, 20_000)]
    public int N;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _previous = SimOptions.DenseCoreComponentIndex;
        SimOptions.DenseCoreComponentIndex = Dense;

        _simulation = RobustServerSimulation
            .NewSimulation()
            .RegisterComponents(f => f.RegisterClass<DciBenchComponent>())
            .InitializeInstance();

        _ents = _simulation.Resolve<IEntityManager>();
        var xforms = _ents.System<SharedTransformSystem>();
        var map = _simulation.CreateMap().MapId;
        var random = new Random(297);

        // Allocate 2N ids and delete half of them at random, as projectiles and effects do over a round.
        var all = new List<EntityUid>(2 * N);
        for (var i = 0; i < 2 * N; i++)
        {
            all.Add(_ents.Spawn(null, new MapCoordinates(random.NextSingle() * 200, random.NextSingle() * 200, map)));
        }

        random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(all));
        for (var i = 0; i < N; i++)
        {
            _ents.DeleteEntity(all[i]);
        }

        var live = all.GetRange(N, N);

        // Nest a quarter of the survivors (items in containers, mobs on grids) and mark another quarter.
        for (var i = 1; i < live.Count; i += 4)
        {
            xforms.SetParent(live[i], live[i - 1]);
        }

        for (var i = 0; i < live.Count; i += 4)
        {
            _ents.AddComponent<DciBenchComponent>(live[i]);
        }

        _lookups = live.ToArray();
        random.Shuffle(_lookups.AsSpan());

        _xformQuery = _ents.GetEntityQuery<TransformComponent>();
        _metaQuery = _ents.GetEntityQuery<MetaDataComponent>();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        SimOptions.DenseCoreComponentIndex = _previous;
    }

    [Benchmark]
    public int TransformQueryLookup()
    {
        var sum = 0;
        foreach (var uid in _lookups)
        {
            if (_xformQuery.TryGetComponent(uid, out var xform))
                sum += xform.ParentUid.Id;
        }

        return sum;
    }

    [Benchmark]
    public int MetaQueryLookup()
    {
        var sum = 0;
        foreach (var uid in _lookups)
        {
            if (_metaQuery.TryGetComponent(uid, out var meta))
                sum += (int) meta.EntityLifeStage;
        }

        return sum;
    }

    /// <summary><c>EntitySystem.TryComp&lt;T&gt;</c> and <c>Comp&lt;T&gt;</c> end here.</summary>
    [Benchmark]
    public int GenericTryGetTransform()
    {
        var sum = 0;
        foreach (var uid in _lookups)
        {
            if (_ents.TryGetComponent<TransformComponent>(uid, out var xform))
                sum += xform.ParentUid.Id;
        }

        return sum;
    }

    /// <summary>The access pattern of world-position and map lookups: walk the parent chain to the map.</summary>
    [Benchmark]
    public int ParentWalk()
    {
        var depth = 0;
        foreach (var uid in _lookups)
        {
            var xform = _xformQuery.GetComponent(uid);
            while (xform.ParentUid.IsValid())
            {
                xform = _xformQuery.GetComponent(xform.ParentUid);
                depth++;
            }
        }

        return depth;
    }

    /// <summary>
    /// Enumeration walks the dictionary in both modes; only the per-entity paused check reads the meta index.
    /// </summary>
    [Benchmark]
    public int EnumerateMarkerWithTransform()
    {
        var sum = 0;
        var query = _ents.EntityQueryEnumerator<DciBenchComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out _))
        {
            sum += uid.Id;
        }

        return sum;
    }

    [ComponentProtoName("DciBench")]
    public sealed partial class DciBenchComponent : Component;
}
