using NUnit.Framework;
using Robust.Shared.Maths;
using ClydeRenderer = Robust.Client.Graphics.Clyde.Clyde;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class BoundedScreenCopyTest
{
    [Test]
    public void CenteredRegionIsPaddedAndUsesBottomLeftCoordinates()
    {
        var region = ClydeRenderer.GetStealthCopyRegion(new(100, 80), new(50, 40), new(20, 10));
        Assert.That(region, Is.EqualTo(Box2i.FromDimensions(new Vector2i(32, 27), new Vector2i(36, 26))));
    }

    [TestCase(6, 40)]
    [TestCase(94, 40)]
    [TestCase(50, 6)]
    [TestCase(50, 74)]
    [TestCase(int.MinValue, 40)]
    public void EdgeCasesRetainFullCopy(int x, int y)
    {
        Assert.That(ClydeRenderer.GetStealthCopyRegion(new(100, 80), new(x, y), new(20, 10)), Is.Null);
    }

    [TestCase(-1f, true)]
    [TestCase(1f, true)]
    [TestCase(1.01f, false)]
    [TestCase(float.NaN, false)]
    [TestCase(float.PositiveInfinity, false)]
    public void RequiresAProvenVisibilityBound(float visibility, bool expected)
    {
        Assert.That(ClydeRenderer.IsBoundedStealthVisibility(visibility), Is.EqualTo(expected));
    }
}
