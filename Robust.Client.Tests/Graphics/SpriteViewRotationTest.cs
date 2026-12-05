using System;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Maths;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class SpriteViewRotationTest
{
    [TestCase(0)]
    [TestCase(-0.125)]
    [TestCase(Math.PI / 2)]
    [TestCase(-Math.PI)]
    [TestCase(17.75)]
    public void MatchesTransformRotation(double radians)
    {
        var angle = new Angle(radians);
        var cached = new SpriteViewRotation(angle);
        Vector2[] inputs = [new(-0f, 0f), new(12.25f, -34.5f), new(1f / 32, -1f / 64), new(1e7f, -1e7f)];
        foreach (var input in inputs)
        {
            var expected = angle.RotateVec(input);
            var actual = cached.Rotate(input);
            Assert.That(BitConverter.SingleToInt32Bits(actual.X), Is.EqualTo(BitConverter.SingleToInt32Bits(expected.X)));
            Assert.That(BitConverter.SingleToInt32Bits(actual.Y), Is.EqualTo(BitConverter.SingleToInt32Bits(expected.Y)));
        }
    }
}
