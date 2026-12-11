using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared3D;

namespace Robust.Client3D.Tests;

[TestFixture]
public sealed class StaticCollisionIndex3DTests
{
    [TestCase(100)]
    [TestCase(1000)]
    [TestCase(10000)]
    public void QueriesAndMovementMatchWorldOrder(int count)
    {
        var boxes = new Box3[count];
        boxes[0] = Box3.FromDimensions(new Vector3(-5, -5, -1), new Vector3(12, 12, 1));
        boxes[1] = Box3.FromDimensions(new Vector3(1, -3, 0), new Vector3(0.1f, 6, 8));
        boxes[2] = Box3.FromDimensions(new Vector3(-3, 1, 0), new Vector3(6, 0.1f, 8));
        boxes[3] = Box3.FromDimensions(new Vector3(-4, -4, 3), new Vector3(8, 8, 0.05f));
        boxes[4] = boxes[1];
        for (var i = 5; i < count; i++)
            boxes[i] = Box3.FromDimensions(new Vector3(i % 40 * 3, i / 40 * 3 + 15, i % 7), Vector3.One);

        var tree = new StaticCollisionIndex3D(boxes);
        var query = new Box3(new Vector3(-3), new Vector3(3));
        var candidates = new List<int>();
        tree.Query(query, candidates);
        Assert.That(candidates, Is.EqualTo(Enumerable.Range(0, count).Where(i => boxes[i].Intersects(query))));
        Assert.That(candidates.Count, Is.EqualTo(5));

        var random = new Random(610);
        for (var i = 0; i < 48; i++)
        {
            var ray = new Ray3(new Vector3(0, 0, 2),
                new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));
            var expected = boxes.Select(box => ray.TryIntersect(box, out var dist) ? dist : float.PositiveInfinity).Min();
            var hit = tree.TryRayCast(ray, 20f, out var actual);
            Assert.That(hit, Is.EqualTo(expected <= 20f));
            if (hit)
                Assert.That(actual, Is.EqualTo(expected));
        }

        // Spawn inside the corner to exercise penetration resolution beyond the initial swept box.
        var start = new Vector3(1.05f, 1.05f, 1.1f);
        var linear = new KinematicCharacter3D(start, boxes);
        var indexed = new KinematicCharacter3D(start, tree);
        for (var tick = 0; tick < 240; tick++)
        {
            if (tick == 120)
            {
                var velocity = new Vector3(3f, -2f, -18f);
                linear.ApplyAuthoritativeState(start, velocity, false);
                indexed.ApplyAuthoritativeState(start, velocity, false);
            }
            var input = new CharacterInput3D(new Vector2(0.8f, 0.6f), tick % 32 == 0);
            linear.Step(input, AuthoritativeWorld3D.FixedDelta);
            indexed.Step(input, AuthoritativeWorld3D.FixedDelta);
            Assert.That(indexed.Position, Is.EqualTo(linear.Position));
            Assert.That(indexed.Velocity, Is.EqualTo(linear.Velocity));
            Assert.That(indexed.IsGrounded, Is.EqualTo(linear.IsGrounded));
        }
    }

    [Test]
    public void EmptyWorldHasNoHits()
    {
        var tree = new StaticCollisionIndex3D([]);
        var results = new List<int> { 2 };
        tree.Query(new Box3(Vector3.Zero, Vector3.One), results);
        Assert.That(results, Is.Empty);
        Assert.That(tree.TryRayCast(new Ray3(Vector3.Zero, Vector3.UnitZ), 2f, out _), Is.False);
    }
}
