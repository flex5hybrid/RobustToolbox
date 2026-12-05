using System.Numerics;
using System.Reflection;
using NetSerializer;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Serialization;
using Robust.Shared.SimulationEnhanced;

namespace Robust.Shared.Tests.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced (B3): pooled transform delta states must be indistinguishable from freshly deserialized
/// ones, and the pool must not change what goes over the wire.
/// </summary>
[TestFixture, NonParallelizable]
[TestOf(typeof(TransformDeltaStatePool))]
internal sealed class TransformDeltaStatePoolTest
{
    private const BindingFlags InstanceFields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    [SetUp]
    [TearDown]
    public void ClearPool() => TransformDeltaStatePool.Clear();

    private static Serializer CreateSerializer() => new(
        [typeof(TransformComponentDeltaState), typeof(Vector2)],
        new Settings { CustomTypeSerializers = [new NetMathSerializer(), new NetComponentDeltaStateSerializer()] });

    private static TransformComponentDeltaState Dirty()
    {
        return new TransformComponentDeltaState
        {
            ChangedFields = ulong.MaxValue,
            LocalPosition = new Vector2(3.5f, -7.25f),
            Rotation = new Angle(1.25),
            ParentID = new NetEntity(4242),
            NoLocalRotation = true,
            Anchored = true,
        };
    }

    /// <summary>Guards against a field added to the delta state but not cleared when it is pooled.</summary>
    [Test]
    public void ResetClearsEveryInstanceField()
    {
        var state = Dirty();
        foreach (var field in typeof(TransformComponentDeltaState).GetFields(InstanceFields))
            Assert.That(field.GetValue(state), Is.Not.EqualTo(Default(field.FieldType)), $"test does not dirty {field.Name}");

        state.ResetForPool();

        foreach (var field in typeof(TransformComponentDeltaState).GetFields(InstanceFields))
            Assert.That(field.GetValue(state), Is.EqualTo(Default(field.FieldType)), field.Name);
    }

    [Test]
    public void PooledObjectRoundTripsLikeAFreshOne()
    {
        var serializer = CreateSerializer();

        // Only the local position changed: the other fields are not on the wire and must read back as zero.
        var sent = new TransformComponentDeltaState { LocalPosition = new Vector2(1, 2) };
        sent.ChangedFields = 1UL << SharedTransformSystem.TransformLocalPositionIndex;

        var bytes = Serialize(serializer, sent);
        var fresh = Deserialize(serializer, bytes);

        // A used object with every field set goes back to the pool and is handed out by the next read.
        var used = Dirty();
        TransformDeltaStatePool.Return(used);
        Assert.That(TransformDeltaStatePool.Count, Is.EqualTo(1));

        var pooled = Deserialize(serializer, bytes);
        Assert.That(pooled, Is.SameAs(used));
        Assert.That(TransformDeltaStatePool.Count, Is.Zero);

        foreach (var field in typeof(TransformComponentDeltaState).GetFields(InstanceFields))
            Assert.That(field.GetValue(pooled), Is.EqualTo(field.GetValue(fresh)), field.Name);

        Assert.That(Serialize(serializer, pooled), Is.EqualTo(bytes));
    }

    [Test]
    public void PoolIsBounded()
    {
        for (var i = 0; i < TransformDeltaStatePool.MaxPooled + 10; i++)
            TransformDeltaStatePool.Return(new TransformComponentDeltaState());

        Assert.That(TransformDeltaStatePool.Count, Is.EqualTo(TransformDeltaStatePool.MaxPooled));
    }

    private static byte[] Serialize(Serializer serializer, TransformComponentDeltaState state)
    {
        var stream = new MemoryStream();
        serializer.Serialize(stream, state);
        return stream.ToArray();
    }

    private static TransformComponentDeltaState Deserialize(Serializer serializer, byte[] bytes)
    {
        return (TransformComponentDeltaState) serializer.Deserialize(new MemoryStream(bytes));
    }

    private static object? Default(Type type) => type.IsValueType ? Activator.CreateInstance(type) : null;
}
