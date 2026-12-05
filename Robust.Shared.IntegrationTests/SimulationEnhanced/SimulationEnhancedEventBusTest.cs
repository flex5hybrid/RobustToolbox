using System.Collections.Generic;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Profiling;
using Robust.Shared.Reflection;
using Robust.Shared.SimulationEnhanced;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced: directed event dispatch must behave identically for every combination of the event bus
/// switches, including the slow path where handlers add or remove components during dispatch.
/// </summary>
[TestFixture, NonParallelizable]
internal sealed partial class SimulationEnhancedEventBusTest
{
    private bool _keys, _cached;

    [SetUp]
    public void SetUp()
    {
        _keys = SimOptions.EventTypeHandleKeys;
        _cached = SimOptions.EventCachedHandlers;
    }

    [TearDown]
    public void TearDown()
    {
        SimOptions.EventTypeHandleKeys = _keys;
        SimOptions.EventCachedHandlers = _cached;
    }

    private static (IEntityManager, EntityUid) Setup(bool keys, bool cached)
    {
        SimOptions.EventTypeHandleKeys = keys;
        SimOptions.EventCachedHandlers = cached;

        var sim = RobustServerSimulation
            .NewSimulation()
            .RegisterComponents(f =>
            {
                f.RegisterClass<SeAComponent>();
                f.RegisterClass<SeBComponent>();
                f.RegisterClass<SeCComponent>();
            })
            .RegisterEntitySystems(f => f.LoadExtraSystemType<SeSystem>())
            .InitializeInstance();

        var ents = sim.Resolve<IEntityManager>();
        ents.System<SharedMapSystem>().CreateMap(out var map);
        var uid = ents.Spawn(null, new MapCoordinates(0, 0, map));
        return (ents, uid);
    }

    private static IEnumerable<TestCaseData> Combos()
    {
        foreach (var keys in new[] { false, true })
        foreach (var cached in new[] { false, true })
            yield return new TestCaseData(keys, cached);
    }

    [TestCaseSource(nameof(Combos))]
    public void SingleSubscriber(bool keys, bool cached)
    {
        var (ents, uid) = Setup(keys, cached);
        ents.AddComponent<SeAComponent>(uid);
        var ev = new SeEvent();
        ents.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Log, Is.EqualTo(new[] { "A" }));
    }

    [TestCaseSource(nameof(Combos))]
    public void MultipleSubscribersAndRemoval(bool keys, bool cached)
    {
        var (ents, uid) = Setup(keys, cached);
        ents.AddComponent<SeAComponent>(uid);
        ents.AddComponent<SeBComponent>(uid);
        ents.AddComponent<SeCComponent>(uid);

        var ev = new SeEvent();
        ents.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Log, Is.EquivalentTo(new[] { "A", "B", "C" }));

        ents.RemoveComponent<SeBComponent>(uid);
        ev = new SeEvent();
        ents.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Log, Is.EquivalentTo(new[] { "A", "C" }));

        // Re-adding reuses a freed table entry; its cached handler must be the new component's.
        ents.AddComponent<SeBComponent>(uid);
        ev = new SeEvent();
        ents.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Log, Is.EquivalentTo(new[] { "A", "B", "C" }));
    }

    [TestCaseSource(nameof(Combos))]
    public void ComponentRemovedDuringDispatch(bool keys, bool cached)
    {
        var (ents, uid) = Setup(keys, cached);
        ents.AddComponent<SeAComponent>(uid);
        ents.AddComponent<SeBComponent>(uid);
        ents.AddComponent<SeCComponent>(uid);

        // A handler that removes the other components forces the version-changed fallback path.
        var ev = new SeEvent { RemoveOthers = true };
        ents.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Log, Has.Count.GreaterThanOrEqualTo(1));
        Assert.That(ents.HasComponent<SeAComponent>(uid) || ents.HasComponent<SeBComponent>(uid) || ents.HasComponent<SeCComponent>(uid));
    }

    [Test]
    public void ProfilerGuardsAreInertWhenDisabled()
    {
        var prof = new ProfManager { ZeroCostGuards = true };
        // Neither the profiler nor Tracy is enabled on a fresh manager.
        Assert.That(prof.GuardsInactive);
        using (prof.Group("x")) { }
        using (prof.Value("y")) { }
        Assert.That(prof.Value("z"), Is.EqualTo(default(ProfManager.ValueGuard)));

        prof.ZeroCostGuards = false;
        Assert.That(prof.GuardsInactive, Is.False);
    }

    [ByRefEvent]
    private struct SeEvent()
    {
        public List<string> Log = new();
        public bool RemoveOthers;
    }

    [Reflect(false)]
    private sealed class SeSystem : EntitySystem
    {
        public override void Initialize()
        {
            SubscribeLocalEvent<SeAComponent, SeEvent>((uid, _, ref ev) => Handle(uid, "A", ref ev));
            SubscribeLocalEvent<SeBComponent, SeEvent>((uid, _, ref ev) => Handle(uid, "B", ref ev));
            SubscribeLocalEvent<SeCComponent, SeEvent>((uid, _, ref ev) => Handle(uid, "C", ref ev));
        }

        private void Handle(EntityUid uid, string name, ref SeEvent ev)
        {
            ev.Log.Add(name);
            if (!ev.RemoveOthers)
                return;

            ev.RemoveOthers = false;
            if (name != "A") RemComp<SeAComponent>(uid);
            if (name != "B") RemComp<SeBComponent>(uid);
            if (name != "C") RemComp<SeCComponent>(uid);
        }
    }

    private sealed partial class SeAComponent : Component;
    private sealed partial class SeBComponent : Component;
    private sealed partial class SeCComponent : Component;
}
