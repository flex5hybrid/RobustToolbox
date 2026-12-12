using System.Collections.Generic;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.SimulationEnhanced;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced, ECS storage prototype (<see cref="SimCVars.DenseCoreComponentIndex"/>): with the dense
/// index on, every lookup of <see cref="TransformComponent"/> and <see cref="MetaDataComponent"/> must return what the
/// stock dictionary returns, and every enumeration must visit entities in the stock order.
/// </summary>
[TestFixture, NonParallelizable]
internal sealed partial class DenseComponentIndexTest
{
    // Above the index's initial capacity of 1024, so the array grows during the script.
    private const int FirstWave = 700;
    private const int SecondWave = 900;

    private bool _dense;

    [SetUp]
    public void SetUp() => _dense = SimOptions.DenseCoreComponentIndex;

    [TearDown]
    public void TearDown() => SimOptions.DenseCoreComponentIndex = _dense;

    private static (IEntityManager Ents, MapId Map) Setup(bool dense)
    {
        SimOptions.DenseCoreComponentIndex = dense;

        var sim = RobustServerSimulation
            .NewSimulation()
            .RegisterComponents(f => f.RegisterClass<DciMarkerComponent>())
            .InitializeInstance();

        var ents = sim.Resolve<IEntityManager>();
        ents.System<SharedMapSystem>().CreateMap(out var map);
        return (ents, map);
    }

    [Test]
    public void IndexExistsOnlyWhenEnabled([Values(false, true)] bool dense)
    {
        var (ents, _) = Setup(dense);
        Assert.That(((EntityManager) ents).DenseIndexMirrorsStorage(out var indexed));
        Assert.That(indexed, Is.EqualTo(dense ? 2 : 0));
    }

    /// <summary>
    /// After every step of the script the index mirrors its dictionaries, and every lookup API answers as the
    /// type-keyed lookup does. The type-keyed overloads read the dictionary only, so they are the stock answer.
    /// </summary>
    [Test]
    public void LookupsMatchStock([Values(false, true)] bool dense)
    {
        var (ents, map) = Setup(dense);
        RunScript(ents, map, step =>
        {
            Assert.That(((EntityManager) ents).DenseIndexMirrorsStorage(out _), $"index out of sync after {step}");
            AssertLookupsMatch<TransformComponent>(ents, step);
            AssertLookupsMatch<MetaDataComponent>(ents, step);
            AssertLookupsMatch<DciMarkerComponent>(ents, step);
        });
    }

    /// <summary>
    /// The same script with the index off and on produces the same entities and the same enumeration order for
    /// every enumerator kind that reads an indexed type.
    /// </summary>
    [Test]
    public void EnumerationOrderMatchesStock()
    {
        var stock = new List<string>();
        var (ents, map) = Setup(false);
        RunScript(ents, map, step => stock.Add(Snapshot(ents, step)));

        var indexed = new List<string>();
        (ents, map) = Setup(true);
        RunScript(ents, map, step => indexed.Add(Snapshot(ents, step)));

        Assert.That(indexed, Has.Count.EqualTo(stock.Count));
        for (var i = 0; i < stock.Count; i++)
        {
            Assert.That(indexed[i], Is.EqualTo(stock[i]));
        }
    }

    private static void RunScript(IEntityManager ents, MapId map, System.Action<string> check)
    {
        var xforms = ents.System<SharedTransformSystem>();
        var live = new List<EntityUid>();

        for (var i = 0; i < FirstWave; i++)
        {
            var uid = ents.Spawn(null, new MapCoordinates(i * 0.5f, i % 7, map));
            live.Add(uid);
            if (i % 5 == 0)
                ents.AddComponent<DciMarkerComponent>(uid);
        }

        check("spawn");

        // Nest every fourth entity under its predecessor.
        for (var i = 1; i < live.Count; i += 4)
        {
            xforms.SetParent(live[i], live[i - 1]);
        }

        check("parent");

        // Deleting a parent deletes its child too; skip children that are already gone.
        for (var i = live.Count - 1; i >= 0; i -= 3)
        {
            if (!ents.Deleted(live[i]))
                ents.DeleteEntity(live[i]);
        }

        live.RemoveAll(uid => ents.Deleted(uid));
        check("delete");

        // Remove and re-add a non-indexed component, which leaves the indexed ones alone.
        for (var i = 0; i < live.Count; i += 2)
        {
            if (ents.HasComponent<DciMarkerComponent>(live[i]))
                ents.RemoveComponent<DciMarkerComponent>(live[i]);
            else
                ents.AddComponent<DciMarkerComponent>(live[i]);
        }

        check("marker churn");

        // New ids continue past the old ones and past the initial capacity of the index.
        for (var i = 0; i < SecondWave; i++)
        {
            live.Add(ents.Spawn(null, new MapCoordinates(-i, i % 3, map)));
        }

        check("respawn");

        for (var i = 0; i < live.Count; i += 2)
        {
            if (!ents.Deleted(live[i]))
                ents.DeleteEntity(live[i]);
        }

        check("second delete");
    }

    private static void AssertLookupsMatch<T>(IEntityManager ents, string step) where T : IComponent
    {
        var query = ents.GetEntityQuery<T>();
        var maxId = 0;
        foreach (var ent in ents.GetEntities())
        {
            maxId = System.Math.Max(maxId, ent.Id);
        }

        // Includes the invalid id, a negative id and ids past every allocated one.
        for (var id = -1; id <= maxId + 16; id++)
        {
            var uid = new EntityUid(id);
            var stockFound = ents.TryGetComponent(uid, typeof(T), out var stock);

            Assert.That(ents.TryGetComponent(uid, CompIdx.Index<T>(), out var dynamicComponent), Is.EqualTo(stockFound));
            Assert.That(dynamicComponent, Is.SameAs(stock));
            Assert.That(ents.TryGetComponent<T>(uid, out var generic), Is.EqualTo(stockFound), $"{step}: TryGetComponent {uid}");
            Assert.That(ents.HasComponent<T>(uid), Is.EqualTo(stockFound), $"{step}: HasComponent {uid}");
            Assert.That(query.TryGetComponent(uid, out var queried), Is.EqualTo(stockFound), $"{step}: query {uid}");
            Assert.That(query.HasComp(uid), Is.EqualTo(stockFound), $"{step}: query HasComp {uid}");

            if (!stockFound)
            {
                Assert.That(query.CompOrNull(uid), Is.Null);
                continue;
            }

            Assert.That((object?) generic, Is.SameAs((object?) stock));
            Assert.That((object?) queried, Is.SameAs((object?) stock));
            Assert.That((object?) ents.GetComponent<T>(uid), Is.SameAs((object?) stock));
            Assert.That((object?) query.GetComponent(uid), Is.SameAs((object?) stock));
        }
    }

    private static string Snapshot(IEntityManager ents, string step)
    {
        var sb = new System.Text.StringBuilder(step);

        sb.Append("|xform");
        var xq = ents.EntityQueryEnumerator<TransformComponent>();
        while (xq.MoveNext(out var uid, out var xform))
        {
            sb.Append(' ').Append(uid.Id).Append(':').Append(xform.ParentUid.Id);
        }

        sb.Append("|all");
        var aq = ents.AllEntityQueryEnumerator<MetaDataComponent, TransformComponent>();
        while (aq.MoveNext(out var uid, out _, out _))
        {
            sb.Append(' ').Append(uid.Id);
        }

        sb.Append("|marker");
        var mq = ents.EntityQueryEnumerator<DciMarkerComponent, TransformComponent>();
        while (mq.MoveNext(out var uid, out _, out _))
        {
            sb.Append(' ').Append(uid.Id);
        }

        sb.Append("|count ").Append(ents.Count<TransformComponent>()).Append(' ').Append(ents.Count<MetaDataComponent>());
        return sb.ToString();
    }

    private sealed partial class DciMarkerComponent : Component;
}
