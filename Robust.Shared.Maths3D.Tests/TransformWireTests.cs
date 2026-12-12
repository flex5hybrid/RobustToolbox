using System.IO;
using System.Numerics;
using NetSerializer;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Serialization;

namespace Robust.Shared.Maths3D.Tests;

[TestFixture]
public sealed class TransformWireTests
{
    private static Serializer MakeSerializer() =>
        new([typeof(TransformComponentState), typeof(TransformComponentDeltaState)],
            new Settings { CustomTypeSerializers = [new NetMathSerializer(), new NetComponentDeltaStateSerializer()] });

    [Test]
    public void FullPoseAndEveryDeltaMaskRoundTripThroughTheEngineCodecs()
    {
        var sender = MakeSerializer();
        var receiver = MakeSerializer();
        var baseline = new TransformComponentState(new Vector3(1, 2, 3),
            Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, -0.5f),
            new Vector3(1, -2, 3), new NetEntity(19), true, false);
        using var buffer = new MemoryStream();
        sender.Serialize(buffer, baseline);
        buffer.Position = 0;
        var original = (TransformComponentState) receiver.Deserialize(buffer);
        Assert.That(original.Rotation, Is.EqualTo(baseline.Rotation));
        Assert.That(original.LocalPosition, Is.EqualTo(baseline.LocalPosition));
        Assert.That(original.LocalScale, Is.EqualTo(baseline.LocalScale));

        for (ulong mask = 0; mask < 64; mask++)
        {
            var delta = new TransformComponentDeltaState
            {
                ChangedFields = mask,
                LocalPosition = new Vector3(-2, 9, 17),
                Rotation = Quaternion.CreateFromYawPitchRoll(1f, 0.7f, -1.3f),
                ParentID = new NetEntity(21),
                NoLocalRotation = false,
                Anchored = true,
                LocalScale = new Vector3(-1, 7, 0.75f),
            };
            buffer.SetLength(0);
            sender.Serialize(buffer, delta);
            buffer.Position = 0;
            var restored = (TransformComponentDeltaState) receiver.Deserialize(buffer);
            Assert.That(restored.ChangedFields, Is.EqualTo(mask));
            var merged = restored.CreateNewFullState(original);
            Assert.That(merged, Is.Not.SameAs(original));
            Assert.Multiple(() =>
            {
                Assert.That(merged.LocalPosition, Is.EqualTo((mask & 1) != 0 ? delta.LocalPosition : baseline.LocalPosition));
                Assert.That(merged.Rotation, Is.EqualTo((mask & 2) != 0 ? delta.Rotation : baseline.Rotation));
                Assert.That(merged.ParentID, Is.EqualTo((mask & 4) != 0 ? delta.ParentID : baseline.ParentID));
                Assert.That(merged.NoLocalRotation, Is.EqualTo((mask & 8) != 0 ? delta.NoLocalRotation : baseline.NoLocalRotation));
                Assert.That(merged.Anchored, Is.EqualTo((mask & 16) != 0 ? delta.Anchored : baseline.Anchored));
                Assert.That(merged.LocalScale, Is.EqualTo((mask & 32) != 0 ? delta.LocalScale : baseline.LocalScale));
            });
        }
        Assert.That(original.LocalPosition, Is.EqualTo(baseline.LocalPosition));
        Assert.That(original.Rotation, Is.EqualTo(baseline.Rotation));
        Assert.That(original.LocalScale, Is.EqualTo(baseline.LocalScale));
        Assert.That(original.ParentID, Is.EqualTo(baseline.ParentID));
    }
}
