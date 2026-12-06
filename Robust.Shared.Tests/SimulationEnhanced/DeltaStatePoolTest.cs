using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading;
using NetSerializer;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Serialization;
using Robust.Shared.SimulationEnhanced;

namespace Robust.Shared.Tests.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced (B3): pooled delta states must be indistinguishable from freshly deserialized ones, the
/// pool must not change what goes over the wire, and ownership rules (no double return, per-thread pools, disabled
/// pool) must hold for every pooled type.
/// </summary>
[TestFixture, NonParallelizable]
[TestOf(typeof(DeltaStatePool<>))]
internal sealed class DeltaStatePoolTest
{
    private const BindingFlags InstanceFields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    [SetUp]
    public void Enable()
    {
        DeltaStatePools.Clear();
        SimOptions.StateDeltaPooling = true;
    }

    [TearDown]
    public void Disable()
    {
        SimOptions.StateDeltaPooling = false;
        DeltaStatePools.Clear();
    }

    private static Serializer CreateSerializer() => new(
        [typeof(TransformComponentDeltaState), typeof(PhysicsComponentDeltaState), typeof(Vector2), typeof(BodyStatus), typeof(BodyType)],
        new Settings { CustomTypeSerializers = [new NetMathSerializer(), new NetComponentDeltaStateSerializer()] });

    /// <summary>Instance fields that carry state data; <c>Pooled</c> is pool bookkeeping and never serialized.</summary>
    private static IEnumerable<FieldInfo> DataFields(System.Type type) => type.GetFields(InstanceFields)
        .Where(f => f.Name != "Pooled");

    private static TransformComponentDeltaState DirtyTransform() => new()
    {
        ChangedFields = ulong.MaxValue,
        LocalPosition = new Vector2(3.5f, -7.25f),
        Rotation = new Angle(1.25),
        ParentID = new NetEntity(4242),
        NoLocalRotation = true,
        Anchored = true,
    };

    private static PhysicsComponentDeltaState DirtyPhysics() => new()
    {
        ChangedFields = ulong.MaxValue,
        CanCollide = true,
        Status = BodyStatus.InAir,
        BodyType = BodyType.Dynamic,
        SleepingAllowed = true,
        FixedRotation = true,
        Friction = 0.5f,
        Force = new Vector2(1, 2),
        Torque = 3,
        LinearDamping = 4,
        AngularDamping = 5,
        AngularVelocity = 6,
        LinearVelocity = new Vector2(7, 8),
    };

    private static IEnumerable<IPooledDeltaState> Dirty()
    {
        yield return DirtyTransform();
        yield return DirtyPhysics();
    }

    /// <summary>Guards against a field added to a pooled delta state but not cleared when it is pooled.</summary>
    [Test]
    [TestCaseSource(nameof(Dirty))]
    public void ResetClearsEveryDataField(IPooledDeltaState state)
    {
        foreach (var field in DataFields(state.GetType()))
            Assert.That(field.GetValue(state), Is.Not.EqualTo(Default(field.FieldType)), $"test does not dirty {field.Name}");

        state.ResetForPool();

        foreach (var field in DataFields(state.GetType()))
            Assert.That(field.GetValue(state), Is.EqualTo(Default(field.FieldType)), field.Name);
    }

    [Test]
    public void PooledTransformRoundTripsLikeAFreshOne()
    {
        var sent = new TransformComponentDeltaState { LocalPosition = new Vector2(1, 2) };
        sent.ChangedFields = 1UL << SharedTransformSystem.TransformLocalPositionIndex;
        RoundTrip(sent, DirtyTransform());
    }

    [Test]
    public void PooledPhysicsRoundTripsLikeAFreshOne()
    {
        var sent = new PhysicsComponentDeltaState { LinearVelocity = new Vector2(1, 2), AngularVelocity = 3 };
        sent.ChangedFields = (1UL << PhysicsComponentDeltaState.LinearVelocityIndex)
                             | (1UL << PhysicsComponentDeltaState.AngularVelocityIndex);
        RoundTrip(sent, DirtyPhysics());
    }

    /// <summary>
    /// Only some fields are on the wire; the others must read back as zero although the pooled object had them set.
    /// </summary>
    private static void RoundTrip<T>(T sent, T used) where T : class, IPooledDeltaState
    {
        var serializer = CreateSerializer();
        var bytes = Serialize(serializer, sent);
        var fresh = Deserialize<T>(serializer, bytes);

        Assert.That(DeltaStatePool<T>.Return(used), Is.True);
        var pooled = Deserialize<T>(serializer, bytes);
        Assert.That(pooled, Is.SameAs(used));
        Assert.That(DeltaStatePool<T>.Count, Is.Zero);

        foreach (var field in typeof(T).GetFields(InstanceFields))
            Assert.That(field.GetValue(pooled), Is.EqualTo(field.GetValue(fresh)), field.Name);
        Assert.That(pooled.Pooled, Is.False);

        Assert.That(Serialize(serializer, pooled), Is.EqualTo(bytes));
    }

    [Test]
    public void PoolIsBounded()
    {
        for (var i = 0; i < DeltaStatePool<TransformComponentDeltaState>.MaxPooled + 10; i++)
            DeltaStatePool<TransformComponentDeltaState>.Return(new TransformComponentDeltaState());

        Assert.That(DeltaStatePool<TransformComponentDeltaState>.Count, Is.EqualTo(DeltaStatePool<TransformComponentDeltaState>.MaxPooled));
    }

    [Test]
    public void DoubleReturnIsIgnored()
    {
        IPooledDeltaState state = DirtyPhysics();
        Assert.That(state.ReturnToPool(), Is.True);
        Assert.That(state.ReturnToPool(), Is.False);
        Assert.That(DeltaStatePool<PhysicsComponentDeltaState>.Count, Is.EqualTo(1));

        Assert.That(DeltaStatePool<PhysicsComponentDeltaState>.Rent(), Is.SameAs(state));
        Assert.That(DeltaStatePool<PhysicsComponentDeltaState>.Rent(), Is.Not.SameAs(state));
    }

    [Test]
    public void DisabledPoolAllocatesLikeStock()
    {
        var state = DirtyTransform();
        DeltaStatePool<TransformComponentDeltaState>.Return(state);
        SimOptions.StateDeltaPooling = false;

        Assert.That(DeltaStatePool<TransformComponentDeltaState>.Rent(), Is.Not.SameAs(state));
        Assert.That(DeltaStatePool<TransformComponentDeltaState>.Count, Is.EqualTo(1));
    }

    /// <summary>Objects returned on the game state thread are never handed to a deserializer on another thread.</summary>
    [Test]
    public void PoolIsPerThread()
    {
        var state = DirtyTransform();
        DeltaStatePool<TransformComponentDeltaState>.Return(state);

        TransformComponentDeltaState? other = null;
        var thread = new Thread(() => other = DeltaStatePool<TransformComponentDeltaState>.Rent());
        thread.Start();
        thread.Join();

        Assert.That(other, Is.Not.Null.And.Not.SameAs(state));
        Assert.That(DeltaStatePool<TransformComponentDeltaState>.Count, Is.EqualTo(1));
    }

    private static byte[] Serialize(Serializer serializer, object state)
    {
        var stream = new MemoryStream();
        serializer.Serialize(stream, state);
        return stream.ToArray();
    }

    private static T Deserialize<T>(Serializer serializer, byte[] bytes)
    {
        return (T) serializer.Deserialize(new MemoryStream(bytes));
    }

    private static object? Default(System.Type type) => type.IsValueType ? System.Activator.CreateInstance(type) : null;
}
