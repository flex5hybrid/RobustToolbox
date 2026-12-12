using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Client.Physics;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.Benchmarks.SimBench;

// Synthetic "content" used by the client simulation benchmark (simbench).
// Everything here is deterministic: placement and per-tick work are driven by tick numbers and a fixed seed.

/// <summary>
/// Networked data component. The server mutates it ("state churn"), and the client mutates it during prediction
/// ("predicted dirtying"), which makes the client roll it back in ResetPredictedEntities.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class SimBenchDataComponent : Component
{
    public int Value;
    public float Phase;
}

[Serializable, NetSerializable]
public sealed class SimBenchDataState(int value, float phase) : ComponentState
{
    public readonly int Value = value;
    public readonly float Phase = phase;
}

/// <summary>
/// Networked tag component that the server adds and removes to exercise component-set changes on the client.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class SimBenchChurnComponent : Component
{
    public int Counter;
}

[Serializable, NetSerializable]
public sealed class SimBenchChurnState(int counter) : ComponentState
{
    public readonly int Counter = counter;
}

/// <summary>
/// Marks entities moved by the server mover.
/// </summary>
[RegisterComponent]
public sealed partial class SimBenchMoverComponent : Component
{
    public Vector2 Origin;
    public float Speed;
}

/// <summary>Directed event raised by the client workload.</summary>
[ByRefEvent]
public record struct SimBenchPokeEvent(int Amount)
{
    public int Total;
}

/// <summary>Broadcast event raised by the client workload.</summary>
public sealed class SimBenchBroadcastEvent : EntityEventArgs
{
    public int Value;
}

/// <summary>
/// Benchmark configuration. Shared by the in-process server and client (static, read-only during a run).
/// </summary>
public sealed class SimBenchConfig
{
    public static SimBenchConfig Current = new();

    // Population
    public int Entities;        // static networked entities (Transform + SimBenchData)
    public int Movers;          // entities moved by the server every tick (subset of Entities)
    public int HierRoots;       // number of hierarchy roots
    public int HierDepth;       // children chain length under each root
    public int HierFanout = 1;  // children per node
    public int Bodies;          // dynamic physics bodies (server simulated)
    public bool PredictBodies;  // client predicts the bodies (simulated during prediction)

    // Server workload per tick
    public int DataDirty;       // SimBenchData components dirtied by the server per tick
    public int CompChurn;       // SimBenchChurn add/remove operations per tick
    public int SpawnChurn;      // entities spawned and deleted per tick
    public bool MoveHierRoots = true;

    // Client workload per tick (runs in every predicted tick as well)
    public int PredDirty;       // SimBenchData components modified + dirtied by the client per tick
    public int Events;          // directed events raised per tick
    public int BroadcastEvents; // broadcast events raised per tick
    public int ClientScans;     // full EntityQuery scans per tick over SimBenchData + Transform

    public float Area = 100f;   // side of the placement square (meters)
}

public sealed class SimBenchSharedSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedTransformSystem _xform = default!;

    private EntityQuery<SimBenchDataComponent> _dataQuery;
    private readonly List<EntityUid> _scratch = new();
    private int _sink;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<SimBenchDataComponent, ComponentGetState>(OnDataGetState);
        SubscribeLocalEvent<SimBenchDataComponent, ComponentHandleState>(OnDataHandleState);
        SubscribeLocalEvent<SimBenchChurnComponent, ComponentGetState>(OnChurnGetState);
        SubscribeLocalEvent<SimBenchChurnComponent, ComponentHandleState>(OnChurnHandleState);
        SubscribeLocalEvent<SimBenchDataComponent, SimBenchPokeEvent>(OnPoke);
        SubscribeLocalEvent<SimBenchBroadcastEvent>(OnBroadcast);
        _dataQuery = GetEntityQuery<SimBenchDataComponent>();
    }

    private void OnDataGetState(Entity<SimBenchDataComponent> ent, ref ComponentGetState args)
        => args.State = new SimBenchDataState(ent.Comp.Value, ent.Comp.Phase);

    private void OnDataHandleState(Entity<SimBenchDataComponent> ent, ref ComponentHandleState args)
    {
        if (args.Current is not SimBenchDataState s)
            return;
        ent.Comp.Value = s.Value;
        ent.Comp.Phase = s.Phase;
    }

    private void OnChurnGetState(Entity<SimBenchChurnComponent> ent, ref ComponentGetState args)
        => args.State = new SimBenchChurnState(ent.Comp.Counter);

    private void OnChurnHandleState(Entity<SimBenchChurnComponent> ent, ref ComponentHandleState args)
    {
        if (args.Current is SimBenchChurnState s)
            ent.Comp.Counter = s.Counter;
    }

    private void OnPoke(Entity<SimBenchDataComponent> ent, ref SimBenchPokeEvent args)
        => args.Total += ent.Comp.Value + args.Amount;

    private void OnBroadcast(SimBenchBroadcastEvent ev) => _sink += ev.Value;

    public override void Update(float frameTime)
    {
        if (_net.IsServer)
            return;

        // Client workload. Runs in every client tick, including re-predicted ticks.
        var cfg = SimBenchConfig.Current;
        var tick = (int)_timing.CurTick.Value;

        if (cfg.ClientScans > 0)
        {
            for (var s = 0; s < cfg.ClientScans; s++)
            {
                var q = EntityQueryEnumerator<SimBenchDataComponent, TransformComponent>();
                var acc = 0f;
                while (q.MoveNext(out _, out var data, out var xform))
                {
                    acc += data.Phase + xform.LocalPosition.X;
                }
                _sink += (int)acc;
            }
        }

        if (cfg.PredDirty > 0 || cfg.Events > 0)
        {
            // Pick a deterministic, rotating window of entities.
            _scratch.Clear();
            var need = Math.Max(cfg.PredDirty, cfg.Events);
            var q = EntityQueryEnumerator<SimBenchDataComponent>();
            var skip = cfg.Entities > 0 ? (tick * 7) % Math.Max(1, cfg.Entities - need) : 0;
            while (q.MoveNext(out var uid, out _) && _scratch.Count < need)
            {
                if (skip-- > 0)
                    continue;
                _scratch.Add(uid);
            }

            for (var i = 0; i < _scratch.Count && i < cfg.PredDirty; i++)
            {
                var uid = _scratch[i];
                var data = _dataQuery.GetComponent(uid);
                data.Value += 1;
                data.Phase += 0.25f;
                Dirty(uid, data);
            }

            for (var i = 0; i < cfg.Events; i++)
            {
                var ev = new SimBenchPokeEvent(i);
                RaiseLocalEvent(_scratch[i % _scratch.Count], ref ev);
                _sink += ev.Total;
            }
        }

        for (var i = 0; i < cfg.BroadcastEvents; i++)
        {
            RaiseLocalEvent(new SimBenchBroadcastEvent { Value = i });
        }
    }
}

/// <summary>
/// Server side workload: moves entities, dirties data, churns components and entities.
/// </summary>
public sealed class SimBenchServerSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedTransformSystem _xform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private FixtureSystem _fixtures = default!;

    public readonly List<EntityUid> Statics = new();
    public readonly List<EntityUid> Movers = new();
    public readonly List<EntityUid> Roots = new();
    public readonly List<EntityUid> Bodies = new();
    private readonly Queue<EntityUid> _spawned = new();
    public MapId Map;
    public EntityUid MapUid;
    private int _rng = 1337;

    private int Next()
    {
        // xorshift32
        var x = _rng;
        x ^= x << 13;
        x ^= (int)((uint)x >> 17);
        x ^= x << 5;
        _rng = x;
        return x & 0x7FFFFFFF;
    }

    private Vector2 RandomPos(float area) => new(
        (Next() % 10000) / 10000f * area - area / 2,
        (Next() % 10000) / 10000f * area - area / 2);

    public void Populate(MapId map, EntityUid mapUid)
    {
        Map = map;
        MapUid = mapUid;
        var cfg = SimBenchConfig.Current;

        for (var i = 0; i < cfg.Entities; i++)
        {
            var uid = Spawn(null, new MapCoordinates(RandomPos(cfg.Area), map));
            var data = AddComp<SimBenchDataComponent>(uid);
            data.Value = i;
            Statics.Add(uid);
            if (i < cfg.Movers)
            {
                var mover = AddComp<SimBenchMoverComponent>(uid);
                mover.Origin = Transform(uid).LocalPosition;
                mover.Speed = 0.5f + (Next() % 100) / 100f;
                Movers.Add(uid);
            }
        }

        for (var r = 0; r < cfg.HierRoots; r++)
        {
            var root = Spawn(null, new MapCoordinates(RandomPos(cfg.Area), map));
            AddComp<SimBenchDataComponent>(root);
            Roots.Add(root);
            var layer = new List<EntityUid> { root };
            for (var d = 0; d < cfg.HierDepth; d++)
            {
                var next = new List<EntityUid>();
                foreach (var parent in layer)
                {
                    for (var f = 0; f < cfg.HierFanout; f++)
                    {
                        var child = Spawn(null, new EntityCoordinates(parent, new Vector2(0.1f * (f + 1), 0.1f)));
                        AddComp<SimBenchDataComponent>(child);
                        next.Add(child);
                    }
                }
                layer = next;
            }
        }

        if (cfg.Bodies > 0)
        {
            var shape = new PhysShapeCircle(0.2f);
            for (var i = 0; i < cfg.Bodies; i++)
            {
                var uid = Spawn(null, new MapCoordinates(RandomPos(cfg.Area), map));
                var body = AddComp<PhysicsComponent>(uid);
                AddComp<SimBenchDataComponent>(uid);
                _physics.SetBodyType(uid, BodyType.Dynamic, body: body);
                _fixtures.CreateFixture(uid, "a", new Fixture(shape, 1, 1, true), body: body);
                _physics.SetSleepingAllowed(uid, body, false);
                _physics.SetCanCollide(uid, true, body: body);
                _physics.SetLinearDamping(uid, body, 0f);
                _physics.SetLinearVelocity(uid, new Vector2((Next() % 200 - 100) / 100f, (Next() % 200 - 100) / 100f), body: body);
                _physics.SetAwake((uid, body), true);
                Bodies.Add(uid);
            }
        }
    }

    public override void Update(float frameTime)
    {
        if (!_net.IsServer || Map == MapId.Nullspace)
            return;

        var cfg = SimBenchConfig.Current;
        var tick = (int)_timing.CurTick.Value;
        var t = tick / 30f;

        // Movers: circular motion around their origin.
        foreach (var uid in Movers)
        {
            var mover = Comp<SimBenchMoverComponent>(uid);
            var a = t * mover.Speed;
            _xform.SetLocalPosition(uid, mover.Origin + new Vector2(MathF.Cos(a), MathF.Sin(a)));
        }

        if (cfg.MoveHierRoots)
        {
            foreach (var root in Roots)
            {
                var xform = Transform(root);
                _xform.SetLocalRotation(root, xform.LocalRotation + 0.05f, xform);
                _xform.SetLocalPosition(root, xform.LocalPosition + new Vector2(MathF.Sin(t) * 0.02f, 0), xform);
            }
        }

        // Data churn: dirty a rotating window of data components.
        if (cfg.DataDirty > 0 && Statics.Count > 0)
        {
            for (var i = 0; i < cfg.DataDirty; i++)
            {
                var uid = Statics[(tick * cfg.DataDirty + i) % Statics.Count];
                var data = Comp<SimBenchDataComponent>(uid);
                data.Value++;
                data.Phase = t;
                Dirty(uid, data);
            }
        }

        // Component churn: alternate adding and removing a networked component.
        if (cfg.CompChurn > 0 && Statics.Count > 0)
        {
            for (var i = 0; i < cfg.CompChurn; i++)
            {
                var uid = Statics[(tick * 31 + i * 17) % Statics.Count];
                if (HasComp<SimBenchChurnComponent>(uid))
                    RemComp<SimBenchChurnComponent>(uid);
                else
                    EnsureComp<SimBenchChurnComponent>(uid).Counter = tick;
            }
        }

        // Entity churn: spawn new entities and delete the oldest ones.
        if (cfg.SpawnChurn > 0)
        {
            for (var i = 0; i < cfg.SpawnChurn; i++)
            {
                var uid = Spawn(null, new MapCoordinates(RandomPos(cfg.Area), Map));
                AddComp<SimBenchDataComponent>(uid).Value = tick;
                _spawned.Enqueue(uid);
            }

            while (_spawned.Count > cfg.SpawnChurn * 10)
            {
                Del(_spawned.Dequeue());
            }
        }
    }
}

/// <summary>
/// Client side: optionally marks benchmark bodies as predicted so client physics simulates them in every predicted tick.
/// </summary>
public sealed class SimBenchClientPredictSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<SimBenchDataComponent, UpdateIsPredictedEvent>(OnUpdatePredicted);
    }

    private void OnUpdatePredicted(Entity<SimBenchDataComponent> ent, ref UpdateIsPredictedEvent args)
    {
        if (_net.IsClient && SimBenchConfig.Current.PredictBodies)
            args.IsPredicted = true;
    }
}
