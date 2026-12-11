using System;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;

namespace Robust.Shared.Maths3D.Tests;

[TestFixture]
public sealed class GridSurfaceTests
{
    [Test]
    public void PlanarMapQueryKeepsScaleReflectionAndRotation()
    {
        var grid = new SpatialTransform(new Vector3(3, -4, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.6f), new Vector3(-3, 0.5f, 4));
        var point = new Vector2(4, -2);
        var planar = Vector2.Transform(point, SpatialMath.RequireMapPlane(grid.Matrix)).WithZ();
        Assert.That(planar.EqualsApprox(grid.TransformPoint(point.WithZ())), Is.True);
        Assert.That(() => SpatialMath.RequireMapPlane(grid.Matrix * Matrix4x4.CreateTranslation(0, 0, 1)), Throws.TypeOf<NotSupportedException>());
        Assert.That(() => SpatialMath.RequireMapPlane(Matrix4x4.CreateRotationX(0.7f)), Throws.TypeOf<NotSupportedException>());
    }

    [TestCase(0.25f), TestCase(8f), TestCase(-4f)]
    public void ElevatedTiltedGridUsesFullPoseAndWorldDistance(float depthScale)
    {
        var grid = new SpatialTransform(new Vector3(3, -4, 14), Quaternion.CreateFromYawPitchRoll(0.8f, -0.5f, 0.4f),
            new Vector3(2f, -3f, depthScale));
        var local = new Vector3(4, -2, 0);
        var world = grid.TransformPoint(local);
        var normal = Vector3.Transform(Vector3.UnitZ, grid.Rotation);
        Assert.That(SpatialMath.TryGetTileSurfacePoint(grid.InverseMatrix, world, out var point), Is.True);
        Assert.That((point.WithZ() - local).Length(), Is.LessThan(0.00001f));
        Assert.That(SpatialMath.TryGetTileSurfacePoint(grid.InverseMatrix, world + normal * 0.00005f, out _), Is.True);
        Assert.That(SpatialMath.TryGetTileSurfacePoint(grid.InverseMatrix, world + normal * 0.002f, out _), Is.False);
        Assert.That(SpatialMath.TryGetTileSurfacePoint(Matrix4x4.Identity, world, out _), Is.False);
    }

    [Test]
    public void BroadphaseFootprintContainsTiltedCorners()
    {
        var grid = new SpatialTransform(new Vector3(3, 2, 9), Quaternion.CreateFromYawPitchRoll(0.3f, 0.6f, -0.7f),
            new Vector3(-4f, 0.3f, 2f));
        var box = new Box2(-1, -3, 4, 2);
        var footprint = SpatialMath.MapFootprint(grid.Matrix, box);
        var bounds = new Box3(box.BottomLeft.WithZ(), box.TopRight.WithZ()).TransformedBounds(grid.Matrix);
        Assert.That(Vector2.Distance(footprint.BottomLeft, bounds.Min.XY()), Is.LessThan(0.00001f));
        Assert.That(Vector2.Distance(footprint.TopRight, bounds.Max.XY()), Is.LessThan(0.00001f));
    }
}

