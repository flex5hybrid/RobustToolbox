using System.Numerics;
using NUnit.Framework;
using Robust.Client3D.Graphics;
using Robust.Shared.Maths;

namespace Robust.Client3D.Tests;

[TestFixture]
public sealed class ClipVolume3DTests
{
    [Test]
    public void KeepBoundaryAndRejectOutsideEachPlane()
    {
        var clip = new ClipVolume3D(Matrix4x4.Identity);
        foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
        foreach (var sign in new[] { -1, 1 })
        {
            Assert.That(clip.MayDraw(Box3.CenteredAround(axis * (1.5f * sign), Vector3.One)), Is.True);
            Assert.That(clip.MayDraw(Box3.CenteredAround(axis * (1.6f * sign), Vector3.One)), Is.False);
        }
    }

    [Test]
    public void KeepRotatedScaledGeometryContainingVisiblePoints()
    {
        var random = new Random(73);
        var eye = new Vector3(3, -6, 2);
        var view = Matrix4x4.CreateLookAt(eye, Vector3.Zero, Vector3.UnitZ);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1, 16f / 9f, .05f, 100);
        var clip = new ClipVolume3D(view * projection);
        var box = Box3.CenteredAround(Vector3.Zero, Vector3.One);
        Assert.That(clip.MayDraw(Box3.CenteredAround(eye * 2, Vector3.One)), Is.False);
        for (var i = 0; i < 2048; i++)
        {
            var model = Matrix4x4.CreateScale(.1f, 3f, 2f) *
                        Matrix4x4.CreateRotationZ(i) *
                        Matrix4x4.CreateTranslation(random.Next(-10, 11), random.Next(-10, 11), i % 5);
            var point = new Vector4(random.NextSingle() - .5f, random.NextSingle() - .5f,
                random.NextSingle() - .5f, 1);
            var p = Vector4.Transform(point, model * view * projection);
            if (Math.Abs(p.X) <= p.W && Math.Abs(p.Y) <= p.W && Math.Abs(p.Z) <= p.W)
                Assert.That(clip.MayDraw(box.TransformedBounds(model)), Is.True);
        }
    }
}
