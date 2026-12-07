using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetSerializer;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Serialization;
using Robust.Shared.SimulationEnhanced;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

/// <summary>
/// RuCM Simulation Enhanced (N1, N2): the library readers with <see cref="EntityStatePool"/> factories
/// (<c>Settings.ObjectFactories</c>, <c>Settings.ArrayFactories</c>) against the same library without them.
/// Same type hash, same bytes, same decoded values with pooling off and on (including objects and arrays reused from
/// the pool with stale contents), and the same failures on corrupted input.
/// </summary>
[TestFixture, NonParallelizable]
internal sealed class EntityStatePoolingSerializerTest
{
    private Serializer _stock = default!;
    private Serializer _pooled = default!;

    [OneTimeSetUp]
    public void Setup()
    {
        var roots = new[] { typeof(EntityState), typeof(EntityState[]), typeof(N2TestComponentState) };
        _stock = new Serializer(roots, new Settings());
        _pooled = new Serializer(roots, new Settings
        {
            ObjectFactories = EntityStatePool.ObjectFactories(),
            ArrayFactories = EntityStatePool.ArrayFactories(),
        });
    }

    [TearDown]
    public void TearDown()
    {
        SimOptions.EntityStatePooling = false;
        EntityStatePool.Clear();
    }

    [Test]
    public void TypeSetIsUnchanged()
    {
        Assert.That(_pooled.GetSHA256(), Is.EqualTo(_stock.GetSHA256()));
        Assert.That(_pooled.GetTypeMap(), Is.EquivalentTo(_stock.GetTypeMap()));
    }

    [Test]
    public void BytesAndValuesMatchTheLibrary([Values(false, true)] bool pooling)
    {
        SimOptions.EntityStatePooling = pooling;
        var random = new Random(4242);

        // Several rounds so that later rounds decode into objects and arrays returned by earlier ones.
        for (var round = 0; round < 6; round++)
        {
            var states = Enumerable.Range(0, 200).Select(_ => RandomState(random)).ToArray();

            var stockBytes = Serialize(_stock, states);
            Assert.That(Serialize(_pooled, states), Is.EqualTo(stockBytes), "writer differs from the library");

            var expected = Describe((EntityState[]) Deserialize(_stock, stockBytes));
            var decoded = (EntityState[]) Deserialize(_pooled, stockBytes);
            Assert.That(Describe(decoded), Is.EqualTo(expected), $"round {round}: decoded values differ");

            foreach (var state in decoded)
            {
                EntityStatePool.Return(state);
            }

            if (pooling)
                Assert.That(EntityStatePool.StateCount, Is.GreaterThan(0));
        }
    }

    [Test]
    public void PooledObjectsAreReused()
    {
        SimOptions.EntityStatePooling = true;
        var random = new Random(7);
        var states = Enumerable.Range(0, 50).Select(_ => RandomState(random, maxChanges: 3)).ToArray();
        var bytes = Serialize(_stock, states);

        var first = (EntityState[]) Deserialize(_pooled, bytes);
        var firstArrays = first.Select(s => s.ComponentChanges.Value).OfType<ComponentChange[]>().Where(a => a.Length > 0).ToHashSet();
        foreach (var state in first)
        {
            Assert.That(EntityStatePool.Return(state), Is.True);
            Assert.That(EntityStatePool.Return(state), Is.False, "double return must be ignored");
        }

        var second = (EntityState[]) Deserialize(_pooled, bytes);
        Assert.That(second.Intersect(first, ReferenceEqualityComparer.Instance).Count(), Is.EqualTo(first.Length));
        Assert.That(second.Select(s => s.ComponentChanges.Value).OfType<ComponentChange[]>()
            .Count(a => firstArrays.Contains(a)), Is.EqualTo(firstArrays.Count));
        Assert.That(Describe(second), Is.EqualTo(Describe((EntityState[]) Deserialize(_stock, bytes))));
    }

    [Test]
    public void CorruptedInputFailsLikeTheLibrary([Values(false, true)] bool pooling)
    {
        SimOptions.EntityStatePooling = pooling;
        var random = new Random(99);
        var bytes = Serialize(_stock, Enumerable.Range(0, 20).Select(_ => RandomState(random)).ToArray());

        for (var cut = 1; cut < bytes.Length; cut += 7)
        {
            var truncated = bytes[..cut];
            Assert.That(Failure(_pooled, truncated), Is.EqualTo(Failure(_stock, truncated)), $"truncated at {cut}");
        }

        for (var i = 0; i < bytes.Length; i += 5)
        {
            var corrupted = (byte[]) bytes.Clone();
            corrupted[i] = 0xFF;
            Assert.That(Failure(_pooled, corrupted), Is.EqualTo(Failure(_stock, corrupted)), $"byte {i} set to 0xFF");
        }
    }

    [Test]
    public void FactorySignaturesAreChecked()
    {
        Assert.Throws<ArgumentException>(() => _ = new Serializer([typeof(EntityState)], new Settings
        {
            ObjectFactories = new() { [typeof(EntityState)] = typeof(N1Factories).GetMethod(nameof(N1Factories.WrongObject))! },
        }));
        Assert.Throws<ArgumentException>(() => _ = new Serializer([typeof(EntityState)], new Settings
        {
            ArrayFactories = new() { [typeof(ComponentChange)] = typeof(N1Factories).GetMethod(nameof(N1Factories.WrongArraySignature))! },
        }));
    }

    [Test]
    public void ArrayFactoryLengthIsChecked()
    {
        var serializer = new Serializer([typeof(EntityState), typeof(N2TestComponentState)], new Settings
        {
            ArrayFactories = new() { [typeof(ComponentChange)] = typeof(N1Factories).GetMethod(nameof(N1Factories.WrongLength))! },
        });
        var state = new EntityState(new NetEntity(1), new[] { new ComponentChange(1, null, GameTick.First) }, GameTick.First);
        var bytes = Serialize(_stock, [state]);
        Assert.Throws<InvalidOperationException>(() => Deserialize(serializer, bytes));
    }

    private static EntityState RandomState(Random random, int maxChanges = 12)
    {
        var count = random.Next(maxChanges + 1);
        var changes = new ComponentChange[count];
        for (var i = 0; i < count; i++)
        {
            var state = random.Next(4) == 0 ? null : new N2TestComponentState { Value = random.Next() };
            changes[i] = new ComponentChange((ushort) random.Next(200), state, new GameTick((uint) random.Next(1000)));
        }

        HashSet<ushort>? netComps = random.Next(3) == 0
            ? Enumerable.Range(0, random.Next(5)).Select(_ => (ushort) random.Next(200)).ToHashSet()
            : null;

        return new EntityState(new NetEntity(random.Next(1, 100000)), changes, new GameTick((uint) random.Next(1000)), netComps);
    }

    private static byte[] Serialize(Serializer serializer, EntityState[] states)
    {
        using var stream = new MemoryStream();
        serializer.Serialize(stream, states);
        return stream.ToArray();
    }

    private static object Deserialize(Serializer serializer, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return serializer.Deserialize(stream);
    }

    private static string Failure(Serializer serializer, byte[] bytes)
    {
        try
        {
            var result = Deserialize(serializer, bytes);
            return result is EntityState[] states ? "ok:" + string.Join("|", Describe(states)) : "ok:" + result?.GetType();
        }
        catch (Exception e)
        {
            return e.GetType().FullName!;
        }
    }

    private static List<string> Describe(EntityState[] states)
    {
        return states.Select(s =>
            $"{s.NetEntity}/{s.EntityLastModified}/"
            + (s.NetComponents == null ? "-" : string.Join(",", s.NetComponents.Order())) + "/"
            + (s.ComponentChanges.Value == null ? "null" : string.Join(",", s.ComponentChanges.Span.ToArray()
                .Select(c => $"{c.NetID}:{c.LastModifiedTick}:{(c.State as N2TestComponentState)?.Value.ToString() ?? "null"}"))))
            .ToList();
    }
}

[Serializable, NetSerializable]
public sealed class N2TestComponentState : IComponentState
{
    public int Value;
}

internal static class N1Factories
{
    public static object WrongObject() => new();
    public static ComponentChange[] WrongArraySignature(long length) => new ComponentChange[length];
    public static ComponentChange[] WrongLength(int length) => new ComponentChange[length + 1];
}
