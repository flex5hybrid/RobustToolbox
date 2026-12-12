using System;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;

namespace Robust.Shared.Maths3D.Tests;

public sealed class PlaneLightGeometryTests
{
    [Test]
    public void BoundsIncludeEveryDirectionAfterShearAndReflection()
    {
        var inverse = new Matrix3x2(-2, .5f, .75f, 3, 5, 6);
        var extent = inverse.TransformCircleExtents(7);
        var max = Vector2.Zero;
        for (var i = 0; i < 2048; i++)
        {
            var angle = i * MathF.Tau / 2048;
            var point = 7 * new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            max = Vector2.Max(max, Vector2.Abs(Vector2.TransformNormal(point, inverse)));
        }
        Assert.That(Vector2.Distance(max, extent), Is.LessThan(.0001f));
    }

    [Test]
    public void LocalRayEndsAtExactWorldEndpointOnTiltedScaledTree()
    {
        var frame = new PhysicsPlaneFrame(new Vector3(3, -1, 21), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 1.1f));
        var treeWorld = Matrix4x4.CreateScale(-3, .4f, 2) * Matrix4x4.CreateRotationZ(.3f) * frame.WorldFromPlane;
        var toPlane = frame.GetPlanarMatrix(treeWorld);
        Assert.That(Matrix3x2.Invert(toPlane, out var toTree), Is.True);
        var start = new Vector2(-4, 2);
        var delta = new Vector2(6, -8);
        Assert.That(toTree.TryTransformDisplacement(delta, out var direction, out var distance), Is.True);
        Assert.That(direction.Length(), Is.EqualTo(1f).Within(.00001f));
        var hit = Vector2.Transform(start, toTree) + direction * distance;
        Assert.That(Vector3.Distance(frame.LiftPoint(start + delta), Vector3.Transform(hit.WithZ(), treeWorld)), Is.LessThan(.00001f));
        Assert.That(toTree.TryTransformDisplacement(Vector2.Zero, out _, out _), Is.False);
    }
}
