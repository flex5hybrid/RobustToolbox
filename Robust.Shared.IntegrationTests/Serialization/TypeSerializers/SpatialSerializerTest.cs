using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Serialization.TypeSerializers.Implementations;

namespace Robust.UnitTesting.Shared.Serialization.TypeSerializers;

[TestFixture]
internal sealed class SpatialSerializerTest : OurSerializationTest
{
    [Test]
    public void QuaternionRoundTrip()
    {
        var rotation = Quaternion.CreateFromYawPitchRoll(0.7f, -0.15f, 0.3f);
        var node = Serialization.WriteValueAs<ValueDataNode>(rotation);
        Assert.That(Serialization.Read<Quaternion>(node), Is.EqualTo(rotation));
    }

    [TestCase("3,-4", 0f)]
    [TestCase("3,-4,1.25", 1.25f)]
    public void LocalPosition(string text, float z)
    {
        var value = new TransformPositionSerializer().Read(Serialization, new ValueDataNode(text),
            null!, default!);
        Assert.That(value, Is.EqualTo(new Vector3(3, -4, z)));
    }
}
