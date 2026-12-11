using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.UnitTesting.Client.Graphics;

public sealed class RenderedViewportInputTest : RobustIntegrationTest
{
    [Test]
    public async Task CameraMoveAfterRenderKeepsClickedSpriteUntilNextView()
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() => client.Resolve<IBaseClient>().StartSinglePlayer());
        await client.WaitAssertion(() =>
        {
            var maps = client.System<SharedMapSystem>();
            maps.CreateMap(out var map);
            maps.CreateMap(out var other);
            var target = new Vector2(4, -2);
            var uid = client.EntMan.Spawn(null, new MapCoordinates(target, map));
            client.EntMan.EnsureComponent<SpriteComponent>(uid);
            var viewport = client.Resolve<IClyde>().CreateViewport((641, 481));
            using var control = new ViewportContainer();
            control.Viewport?.Dispose();
            control.Viewport = viewport;
            using var owned = viewport;
            var eye = new Eye { Position = new MapCoordinates(new Vector2(3, -1), map),
                Offset = new Vector2(.125f, -.25f), Rotation = Angle.FromDegrees(31), Zoom = new Vector2(1.2f, .8f) };
            viewport.Eye = eye;
            viewport.RenderScale = new Vector2(1.5f, 1.25f);
            var pixel = control.WorldToScreen(target);
            Assert.That(Vector2.Distance(control.PixelToMap(pixel).Position, target), Is.LessThan(.0001f));
            viewport.Render();
            eye.Position = new MapCoordinates(new Vector2(50, 40), map);
            eye.Rotation = Angle.FromDegrees(-60);
            var click = control.PixelToMap(pixel);
            Assert.That(click.MapId, Is.EqualTo(map));
            Assert.That(Vector2.Distance(click.Position, target), Is.LessThan(.0001f));
            var lookup = client.System<EntityLookupSystem>();
            Assert.That(lookup.GetEntitiesInRange<SpriteComponent>(click, .2f).Select(hit => hit.Owner), Does.Contain(uid));
            Assert.That(Vector2.Distance(control.ScreenToMap(pixel).Position, target), Is.GreaterThan(10));
            client.EntMan.DeleteEntity(uid);
            Assert.That(lookup.GetEntitiesInRange<SpriteComponent>(click, .2f), Is.Empty);
            viewport.Render();
            Assert.That(Vector2.Distance(control.PixelToMap(pixel).Position, target), Is.GreaterThan(10));
            eye.Position = new MapCoordinates(target, other);
            Assert.That(control.PixelToMap(pixel).MapId, Is.EqualTo(MapId.Nullspace));
        });
    }
}
