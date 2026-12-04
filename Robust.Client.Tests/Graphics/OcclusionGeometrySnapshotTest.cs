using System;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Map;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class OcclusionGeometrySnapshotTest
{
    private static readonly MapId Map = new(1);
    private static readonly Vector2[] Shape = [new(0, 0), new(0, 1), new(1, 0)];
    private const int Limit = 1024;

    [Test]
    public void RequiresCompleteOrderedInput()
    {
        var snapshot = new OcclusionGeometrySnapshot();
        var moved = Matrix3x2.CreateTranslation(2, 0);
        snapshot.Begin(Map, Limit);
        snapshot.Add(Shape, Matrix3x2.Identity, 0, true);
        snapshot.Add(Shape, moved, 2, false);
        Assert.That(snapshot.CanMatch(Map, Limit), Is.False);
        snapshot.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.CanMatch(Map, Limit), Is.True);
            Assert.That(snapshot.CanMatch(new MapId(2), Limit), Is.False);
            Assert.That(snapshot.CanMatch(Map, Limit + 1), Is.False);
            Assert.That(snapshot.HasCount(2), Is.True);
            Assert.That(snapshot.HasCount(1), Is.False);
            Assert.That(snapshot.Matches(0, Shape, Matrix3x2.Identity, 0, true), Is.True);
            Assert.That(snapshot.Matches(1, Shape, moved, 2, false), Is.True);
            Assert.That(snapshot.Matches(0, Shape, moved, 2, false), Is.False);
            Assert.That(snapshot.Matches(2, Shape, moved, 2, false), Is.False);
        });
    }

    [Test]
    public void RejectsTransformMaskMembershipAndInPlacePolygonChanges()
    {
        var snapshot = new OcclusionGeometrySnapshot();
        var shape = (Vector2[]) Shape.Clone();
        snapshot.Begin(Map, Limit);
        snapshot.Add(shape, Matrix3x2.Identity, 1, true);
        snapshot.Commit();

        Assert.That(snapshot.Matches(0, shape, Matrix3x2.CreateRotation(0.1f), 1, true), Is.False);
        Assert.That(snapshot.Matches(0, shape, Matrix3x2.CreateTranslation(1, 0), 1, true), Is.False);
        Assert.That(snapshot.Matches(0, shape, Matrix3x2.Identity, 0, true), Is.False);
        Assert.That(snapshot.Matches(0, shape, Matrix3x2.Identity, 1, false), Is.False);
        shape[0] = new Vector2(0.125f, 0);
        Assert.That(snapshot.Matches(0, shape, Matrix3x2.Identity, 1, true), Is.False);
        Assert.That(snapshot.Matches(0, Shape, Matrix3x2.Identity, 1, true), Is.True);
    }

    [Test]
    public void OversizedCaptureAndReleasedSceneCannotBeReused()
    {
        var snapshot = new OcclusionGeometrySnapshot();
        snapshot.Begin(Map, Limit);
        for (var i = 0; i < 8193; i++)
            snapshot.Add(Shape, Matrix3x2.Identity, 0, true);
        snapshot.Commit();
        Assert.That(snapshot.CanMatch(Map, Limit), Is.False);

        snapshot.Begin(Map, Limit);
        snapshot.Add(Shape, Matrix3x2.Identity, 0, true);
        snapshot.Commit();
        snapshot.Release();
        Assert.That(snapshot.CanMatch(Map, Limit), Is.False);
        Assert.That(snapshot.HasCount(0), Is.True);
    }
}
