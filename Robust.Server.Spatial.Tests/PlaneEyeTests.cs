using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.Server.Spatial.Tests;

[TestFixture]
public sealed class PlaneEyeTests
{
    [TestCase(0f)]
    [TestCase(0.7f)]
    [TestCase(1.5707963f)]
    public void CameraAndMouseShareTheEmbeddedPlane(float tilt)
    {
        var plane = new PhysicsPlaneFrame(new Vector3(3, -6, 12), Quaternion.CreateFromAxisAngle(Vector3.UnitX, tilt));
        var center = new Vector2(4, -2);
        var eye = new Eye
        {
            PlaneFrame = plane,
            Position = new MapCoordinates(plane.LiftPoint(center), new MapId(5)),
            Offset = new Vector2(.5f, -.25f),
            Rotation = Angle.FromDegrees(31),
            Zoom = new Vector2(1.25f, .8f)
        };
        var renderScale = new Vector2(2, 1.5f);
        eye.GetViewMatrix(out var view, renderScale);
        eye.GetViewMatrixInv(out var inverse, renderScale);
        var tile = new Vector2(-1, 5);
        var projected = Vector2.Transform(tile, view);
        var picked = plane.LiftPoint(Vector2.Transform(projected, inverse));
        Assert.That(Vector3.Distance(picked, plane.LiftPoint(tile)), Is.LessThan(.0001f));
        Assert.That(Vector2.Transform(center + eye.Offset, view).Length(), Is.LessThan(.0001f));
        Assert.That(plane.TryProjectPoint(picked + plane.Orientation.Rotate(Vector3.UnitZ), out _), Is.False);
    }
}
