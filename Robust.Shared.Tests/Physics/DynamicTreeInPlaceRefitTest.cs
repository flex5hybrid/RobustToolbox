using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.SimulationEnhanced;

namespace Robust.Shared.Tests.Physics;

/// <summary>
/// RuCM Simulation Enhanced: <see cref="B2DynamicTree{T}.TryMoveProxyInPlace"/> must keep query results identical to
/// a brute-force scan and to a tree that always reinserts moved leaves.
/// </summary>
[TestFixture, NonParallelizable]
[TestOf(typeof(DynamicTree<>))]
internal sealed class DynamicTreeInPlaceRefitTest
{
    private bool _saved;

    [SetUp]
    public void SetUp() => _saved = SimOptions.LookupInPlaceRefit;

    [TearDown]
    public void TearDown() => SimOptions.LookupInPlaceRefit = _saved;

    private static Box2 RandomBox(System.Random rng, float area, float maxSize)
    {
        var x = (float)rng.NextDouble() * area - area / 2;
        var y = (float)rng.NextDouble() * area - area / 2;
        var w = 0.05f + (float)rng.NextDouble() * maxSize;
        var h = 0.05f + (float)rng.NextDouble() * maxSize;
        return new Box2(x, y, x + w, y + h);
    }

    private static HashSet<int> Brute(Dictionary<int, Box2> boxes, Box2 query)
        => boxes.Where(p => p.Value.Intersects(query)).Select(p => p.Key).ToHashSet();

    private static HashSet<int> Query(DynamicTree<int> tree, Box2 query, bool approx)
    {
        var result = new HashSet<int>();
        tree.QueryAabb(ref result, static (ref HashSet<int> set, in int value) =>
        {
            Assert.That(set.Add(value), "Each leaf must be reported once");
            return true;
        }, query, approx);
        return result;
    }

    [Test]
    [TestCase(1, 0.02f)]    // small jitter: almost every move stays inside the parent bounds
    [TestCase(2, 0.5f)]     // medium moves: mixed in-place and reinsertion
    [TestCase(3, 20f)]      // teleports: mostly reinsertion
    public void QueriesMatchBruteForce(int seed, float step)
    {
        SimOptions.LookupInPlaceRefit = true;
        var rng = new System.Random(seed);
        var boxes = new Dictionary<int, Box2>();
        var tree = new DynamicTree<int>((in int i) => boxes[i]);
        var reference = new DynamicTree<int>((in int i) => boxes[i]);

        for (var i = 0; i < 600; i++)
        {
            boxes[i] = RandomBox(rng, 100f, 2f);
            tree.Add(i);
        }

        // Build the reference with stock behaviour.
        SimOptions.LookupInPlaceRefit = false;
        foreach (var i in boxes.Keys)
            reference.Add(i);
        SimOptions.LookupInPlaceRefit = true;

        for (var round = 0; round < 40; round++)
        {
            for (var m = 0; m < 300; m++)
            {
                var id = rng.Next(boxes.Count);
                var dx = ((float)rng.NextDouble() - 0.5f) * step;
                var dy = ((float)rng.NextDouble() - 0.5f) * step;
                var moved = boxes[id].Translated(new Vector2(dx, dy));
                boxes[id] = moved;

                // Alternate between the two update entry points.
                if (m % 2 == 0)
                    tree.AddOrUpdate(id, moved);
                else
                    tree.Update(id, moved);

                SimOptions.LookupInPlaceRefit = false;
                reference.AddOrUpdate(id, moved);
                SimOptions.LookupInPlaceRefit = true;
            }

            for (var q = 0; q < 25; q++)
            {
                var query = RandomBox(rng, 110f, 15f);
                var expected = Brute(boxes, query);
                Assert.That(Query(tree, query, false), Is.EquivalentTo(expected), "precise query");
                Assert.That(Query(tree, query, true), Is.EquivalentTo(expected), "approximate query");
                Assert.That(Query(reference, query, false), Is.EquivalentTo(expected), "reference tree");
            }

            foreach (var (id, box) in boxes)
                Assert.That(tree.GetNodeBounds(id), Is.EqualTo(box), "Leaf bounds must stay exact");
        }
    }

    [Test]
    public void SingleLeafMovesInPlace()
    {
        SimOptions.LookupInPlaceRefit = true;
        var tree = new B2DynamicTree<int>();
        var proxy = tree.CreateProxy(new Box2(0, 0, 1, 1), uint.MaxValue, 7);
        Assert.That(tree.TryMoveProxyInPlace(proxy, new Box2(50, 50, 51, 51)), Is.True,
            "The root leaf has no parent bounds to respect");
        Assert.That(tree.GetFatAabb(proxy), Is.EqualTo(new Box2(50, 50, 51, 51)));
    }

    [Test]
    public void LeafLeavingParentBoundsIsRejected()
    {
        var tree = new B2DynamicTree<int>();
        var a = tree.CreateProxy(new Box2(0, 0, 1, 1), uint.MaxValue, 1);
        tree.CreateProxy(new Box2(2, 0, 3, 1), uint.MaxValue, 2);

        // Inside the parent (0,0)-(3,1).
        Assert.That(tree.TryMoveProxyInPlace(a, new Box2(0.5f, 0, 1.5f, 1)), Is.True);
        // Outside the parent: must be reinserted by the caller.
        Assert.That(tree.TryMoveProxyInPlace(a, new Box2(0.5f, 0, 1.5f, 2)), Is.False);
        Assert.That(tree.GetFatAabb(a), Is.EqualTo(new Box2(0.5f, 0, 1.5f, 1)), "A rejected move must not change the leaf");
    }
}
