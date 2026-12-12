using System;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.Graphics.Clyde;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class SpriteProjectionKeyTest
{
    [Test]
    public void ReuseRequiresBitwiseIdenticalInputs()
    {
        var value = new Vector2(1.25f, -0f);
        var equal = new Vector2(1.25f, -0f);
        var oppositeZero = new Vector2(1.25f, 0f);
        var moved = new Vector2(MathF.BitIncrement(1.25f), -0f);
        Assert.That(Clyde.SameSpriteNumericInput(value, equal), Is.True);
        Assert.That(Clyde.SameSpriteNumericInput(value, oppositeZero), Is.False);
        Assert.That(Clyde.SameSpriteNumericInput(value, moved), Is.False);
    }
}
