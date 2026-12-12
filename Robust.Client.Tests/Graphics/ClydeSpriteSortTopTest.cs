using System;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Maths;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class ClydeSpriteSortTopTest
{
    [Test]
    public void ScalarProjectionMatchesBoxOnAllQuadrants()
    {
        var random = new Random(9304);
        for (var i = 0; i < 4096; i++)
        {
            var x = random.NextSingle() * 32 - 16;
            var y = random.NextSingle() * 32 - 16;
            var box = new Box2(x, y, x + random.NextSingle() * 16, y + random.NextSingle() * 16);
            var offset = new Vector2(random.NextSingle() * 100 - 50, random.NextSingle() * 100 - 50);
            var scale = new Vector2(32, -32);
            var angle = i < 8 ? (float) (Math.PI * i / 2) : (random.NextSingle() - 0.5f) * 32;
            var expected = Clyde.TransformCenteredBox(box, angle, offset, scale).Top;
            Assert.That(Clyde.TransformCenteredBoxTop(box, angle, offset, scale), Is.EqualTo(expected), $"Case {i}");
        }
    }

    [Test]
    public void NonFiniteInputsUseBoxProjection()
    {
        Box2[] boxes = [new(0, 0, float.PositiveInfinity, 1), new(0, float.NaN, 1, 1)];
        foreach (var box in boxes)
        {
            var scale = new Vector2(32, -32);
            var expected = Clyde.TransformCenteredBox(box, 1, default, scale).Top;
            Assert.That(Clyde.TransformCenteredBoxTop(box, 1, default, scale), Is.EqualTo(expected));
        }
    }
}
