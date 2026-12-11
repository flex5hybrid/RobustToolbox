using System;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;

namespace Robust.Shared.Maths3D.Tests;

[TestFixture]
public sealed class PhysicsPlaneFrameTests
{
    [TestCase(0f), TestCase(0.7f)]
    public void RigidPlanePreservesPointsVectorsAndInPlaneFixturePose(float pitch)
    {
        var plane = new PhysicsPlaneFrame(new Vector3(3, -5, 11),
            Quaternion.CreateFromYawPitchRoll(0.3f, pitch, -0.5f));
        var local = new Vector2(1.25f, -3);
        Assert.That(Vector2.Distance(plane.ProjectPoint(plane.LiftPoint(local)), local), Is.LessThan(0.00001f));
        Assert.That(Vector2.Distance(plane.ProjectVector(plane.LiftVector(local)), local), Is.LessThan(0.00001f));
        var normal = Vector3.Transform(Vector3.UnitZ, plane.Orientation);
        Assert.That(plane.TryProjectPoint(plane.LiftPoint(local) + normal, out _), Is.False);
        Assert.That(() => plane.ProjectVector(normal), Throws.TypeOf<ArgumentException>());
        var pose = Matrix4x4.CreateRotationZ(0.43f) * Matrix4x4.CreateTranslation(local.WithZ()) * plane.WorldFromPlane;
        var affine = plane.GetPlanarMatrix(pose);
        Assert.That(Vector2.Distance(affine.Translation, local), Is.LessThan(0.00001f));
        Assert.That(PhysicsPlaneFrame.GetRigidAngle(affine).Theta, Is.EqualTo(0.43f).Within(0.00001));
        Assert.That(() => PhysicsPlaneFrame.GetRigidAngle(Matrix3x2.CreateScale(2, 1)), Throws.TypeOf<NotSupportedException>());
    }
}

