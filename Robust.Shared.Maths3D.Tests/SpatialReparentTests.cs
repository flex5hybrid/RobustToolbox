using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;

namespace Robust.Shared.Maths3D.Tests;

[TestFixture]
public sealed class SpatialReparentTests
{
    [TestCase(2f, 2f, 2f)]
    [TestCase(-2f, 4f, 0.125f)]
    public void ReparentRecoversFullPoseThroughAnAffineHierarchy(float x, float y, float z)
    {
        var ancestor = new SpatialTransform(new Vector3(1100, 20, -35),
            Quaternion.CreateFromYawPitchRoll(0.9f, -0.5f, 0.6f), new Vector3(2f, 3f, 1f));
        var parent = new SpatialTransform(new Vector3(-2, 15, 3),
            Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, -0.1f), new Vector3(x, y, z));
        var local = new SpatialTransform(new Vector3(3, -9, 2),
            Quaternion.CreateFromYawPitchRoll(-1.3f, 0.4f, 0.7f), new Vector3(-0.75f, 4f, 1.5f));
        var parentWorld = parent.Matrix * ancestor.Matrix;
        var parentInverse = ancestor.InverseMatrix * parent.InverseMatrix;
        var parentRotation = SpatialMath.Compose(parent.Rotation, ancestor.Rotation);
        var worldRotation = SpatialMath.Compose(local.Rotation, parentRotation);
        var world = local.Matrix * parentWorld;
        Assert.That(SpatialTransform.TryRelativeTo(world, worldRotation, parentInverse, parentRotation, out var recovered), Is.True);
        Assert.That(recovered.Rotation.EqualsApprox(local.Rotation), Is.True);
        Assert.That(recovered.Scale.EqualsApprox(local.Scale, 0.0001f), Is.True);
        Assert.That(recovered.Position.EqualsApprox(local.Position, 0.002f), Is.True);
        foreach (var point in new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, new Vector3(1, -3, 5) })
        {
            var transformed = Vector3.Transform(point, recovered.Matrix * parentWorld);
            Assert.That(transformed.EqualsApprox(Vector3.Transform(point, world), 0.002f), Is.True);
            Assert.That(Vector3.Transform(transformed, parentInverse * recovered.InverseMatrix).EqualsApprox(point, 0.002f), Is.True);
        }
    }

    [Test]
    public void ReparentRefusesShearAndDegenerateAxes()
    {
        var parent = new SpatialTransform(Vector3.Zero, Quaternion.Identity, new Vector3(2, 3, 4));
        var local = new SpatialTransform(Vector3.UnitZ, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.65f), Vector3.One);
        Assert.That(SpatialTransform.TryRelativeTo(local.Matrix * parent.Matrix, local.Rotation,
            Matrix4x4.Identity, Quaternion.Identity, out _), Is.False);
        Assert.That(SpatialTransform.TryRelativeTo(Matrix4x4.CreateScale(1, 0, 1), Quaternion.Identity,
            Matrix4x4.Identity, Quaternion.Identity, out _), Is.False);
    }
}

