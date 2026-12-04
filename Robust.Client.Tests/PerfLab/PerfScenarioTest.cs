using System.IO;
using System.Linq;
using NUnit.Framework;
using Robust.Client.PerfLab;

namespace Robust.Client.Tests.PerfLab;

[TestFixture]
[TestOf(typeof(PerfPlacement))]
public sealed class PerfScenarioTest
{
    private static PerfScenarioPlacement Area(string layout) => new()
    {
        Layout = layout, OriginX = -18, OriginY = -10, Width = 36, Height = 20,
    };

    [Test]
    public void RandomLayout_IsDeterministicPerSeed()
    {
        var a = PerfPlacement.Generate(Area("random"), 500, 1337);
        var b = PerfPlacement.Generate(Area("random"), 500, 1337);
        var c = PerfPlacement.Generate(Area("random"), 500, 1338);
        Assert.That(a, Is.EqualTo(b));
        Assert.That(a, Is.Not.EqualTo(c));
    }

    [Test]
    public void Layouts_StayInsideArea()
    {
        foreach (var layout in new[] { "random", "grid" })
        {
            var pts = PerfPlacement.Generate(Area(layout), 3000, 7);
            Assert.That(pts, Has.Count.EqualTo(3000));
            Assert.That(pts.All(p => p.X >= -18 && p.X <= 18 && p.Y >= -10 && p.Y <= 10), layout);
        }
    }

    [Test]
    public void Snap_ProducesIntegers()
    {
        var p = Area("grid");
        p.Spacing = 9;
        p.Snap = true;
        var pts = PerfPlacement.Generate(p, 12, 1);
        Assert.That(pts.All(x => x.X == (int) x.X && x.Y == (int) x.Y));
    }

    [Test]
    public void Format_UsesInvariantCulture()
    {
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ru-RU");
            Assert.That(PerfPlacement.Format("spawn {proto} {x} {y}", "Crate", 1.5f, -2.25f, 0), Is.EqualTo("spawn Crate 1.5 -2.25"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = prev;
        }
    }

    [Test]
    public void Camera_InterpolatesAndLoops()
    {
        var cam = new PerfScenarioCamera
        {
            Loop = true,
            Keyframes = { new PerfCameraKeyframe { T = 0, X = 0, Y = 0 }, new PerfCameraKeyframe { T = 10, X = 10, Y = -10, Zoom = 2 } },
        };
        var (x, y, z) = PerfPlacement.CameraAt(cam, 5);
        Assert.That(x, Is.EqualTo(5).Within(1e-4));
        Assert.That(y, Is.EqualTo(-5).Within(1e-4));
        Assert.That(z, Is.EqualTo(1.5).Within(1e-4));
        Assert.That(PerfPlacement.CameraAt(cam, 15).X, Is.EqualTo(5).Within(1e-4));
    }

    [Test]
    public void ParamOverrides_ValidateNames()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """{ "schema": "rucm.perf.scenario/1", "id": "t", "params": { "sprites": 10, "lights": 0 } }""");
        try
        {
            var s = PerfScenario.Load(path);
            var errors = s.ApplyParamOverrides("sprites=20; bogus=1; lights=x");
            Assert.That(s.Param("sprites"), Is.EqualTo(20));
            Assert.That(errors, Has.Count.EqualTo(2));
            Assert.That(s.ConfigSha256, Has.Length.EqualTo(64));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
