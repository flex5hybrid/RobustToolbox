using System;
using System.Numerics;
using Content.Client.Viewport;
using Robust.Client;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.Client.RussianCMViewportProbe;

public sealed class ViewportProbe : GameClient
{
    private readonly Vector2 _landmark = new(7.5f, -4.25f);
    private ScalingViewport _control = default!;
    private Robust.Shared.Graphics.Eye _eye = default!;
    private MapId _map;
    private Vector2 _pixel;
    private int _frame;
    private int _phase;
    private Vector2 _local;

    public override void PostInit()
    {
        Dependencies.Resolve<IBaseClient>().StartSinglePlayer();
        var entities = Dependencies.Resolve<IEntityManager>();
        var mapEntity = entities.System<SharedMapSystem>().CreateMap(out _map);
        var clyde = Dependencies.Resolve<IClyde>();
        var texture = clyde.CreateBlankTexture<Rgba32>((16, 16));
        using var bitmap = new Image<Rgba32>(16, 16, new Rgba32(42, 190, 80, 255));
        texture.SetSubImage(Vector2i.Zero, bitmap);
        var marker = entities.SpawnAttachedTo(null, new EntityCoordinates(mapEntity, _landmark));
        var sprite = entities.EnsureComponent<SpriteComponent>(marker);
        entities.System<SpriteSystem>().AddTextureLayer((marker, sprite), texture);
        _eye = new Robust.Shared.Graphics.Eye { DrawLight = false, DrawFov = false };
        _control = new ScalingViewport
        {
            Eye = _eye,
            ViewportSize = (192, 128),
            SetSize = new Vector2(430, 240),
            FixedStretchSize = (300, 180),
            MouseFilter = Control.MouseFilterMode.Stop,
            MinimumRenderInterval = TimeSpan.FromMinutes(10)
        };
        var ui = Dependencies.Resolve<IUserInterfaceManager>();
        ui.WindowRoot.AddChild(_control);
        LayoutContainer.SetPosition(_control, new Vector2(21, 17));
        SetPose();
    }

    private void SetPose()
    {
        _eye.Position = new MapCoordinates(_landmark + new Vector2(.7f, -.3f), _map);
        _eye.Rotation = Angle.FromDegrees(_phase == 0 ? 37 : -24);
        _eye.Zoom = _phase == 0 ? Vector2.One : new Vector2(.9f, 1.1f);
    }

    public override void Update(ModUpdateLevel level, FrameEventArgs args)
    {
        if (level != ModUpdateLevel.FramePostEngine || _control == null)
            return;
        try
        {
            CheckFrame();
        }
        catch (Exception error)
        {
            Dependencies.Resolve<ILogManager>().GetSawmill("viewport.probe").Error($"VIEWPORT_FAIL {error}");
            Dependencies.Resolve<IGameController>().Shutdown("Viewport input failed");
        }
    }

    private void CheckFrame()
    {
        _frame++;
        if (_frame == 30)
        {
            // Capture an independently observable marker from the same texture the control presents.
            _pixel = _control.WorldToScreen(_landmark);
            Matrix3x2.Invert(_control.GetLocalToScreenMatrix(), out var inverse);
            _local = Vector2.Transform(_pixel, inverse);
            _control.Screenshot(_ => { });
        }
        if (_frame != 65)
            return;
        _control.PixelToMap(_pixel);
        var viewport = Dependencies.Resolve<IEntityManager>().System<ObserveInputSystem>().Viewport
            ?? throw new InvalidOperationException("Missing PixelToMapEvent");
        var color = viewport.RenderTarget.Texture.GetPixel((int) MathF.Round(_local.X), (int) MathF.Round(_local.Y));
        Dependencies.Resolve<ILogManager>().GetSawmill("viewport.probe").Info($"MARKER phase={_phase} pixel={color} local={_local}");
        if (color.RByte != 42 || color.GByte != 190 || color.BByte != 80 || color.AByte != 255)
            throw new InvalidOperationException("The read-back did not contain the landmark.");
        _eye.Position = new MapCoordinates(_landmark + new Vector2(9, 3), _map);
        _eye.Rotation += Angle.FromDegrees(50);
        var observe = Dependencies.Resolve<IEntityManager>().System<ObserveInputSystem>();
        observe.Offset = new Vector2(3, -4);
        var distorted = Vector2.Transform(_local - observe.Offset, _control.GetLocalToScreenMatrix());
        var mouse = new ScreenCoordinates(distorted, _control.Window!.Id);
        if (!ReferenceEquals(Dependencies.Resolve<IUserInterfaceManager>().MouseGetControl(mouse), _control))
            throw new InvalidOperationException("Mouse hit testing did not select ScalingViewport.");
        var picked = Dependencies.Resolve<IEyeManager>().PixelToMap(mouse);
        observe.Offset = Vector2.Zero;
        var error = Vector2.Distance(picked.Position, _landmark);
        if (picked.MapId != _map || error > .005f)
            throw new InvalidOperationException($"Rendered landmark missed: {_landmark}, actual {picked}, error {error}");
        if (_control.PixelToMap(_control.GlobalPixelPosition + Vector2.One).MapId != MapId.Nullspace)
            throw new InvalidOperationException("Letterbox input entered the map.");
        _eye.Position = new MapCoordinates(_landmark, MapId.Nullspace);
        if (_control.PixelToMap(_pixel).MapId != MapId.Nullspace)
            throw new InvalidOperationException("Stale target survived a map change.");
        Dependencies.Resolve<ILogManager>().GetSawmill("viewport.probe").Info($"VIEWPORT_PASS phase={_phase} scale={_control.UIScale} screen={_pixel} world={picked} error={error}");
        if (++_phase == 2)
        {
            Dependencies.Resolve<IGameController>().Shutdown("Viewport input verified");
            return;
        }
        _control.RenderZLevels = true;
        _control.FixedRenderScale = 2;
        _control.FixedStretchSize = (276, 156);
        _control.SetSize = new Vector2(390, 205);
        _frame = 0;
        SetPose();
    }
}

public sealed class ObserveInputSystem : EntitySystem
{
    public IClydeViewport? Viewport { get; private set; }
    public override void Initialize() => SubscribeLocalEvent<PixelToMapEvent>(Observe);
    public Vector2 Offset;
    private void Observe(ref PixelToMapEvent ev)
    {
        Viewport = ev.Viewport;
        ev.VisiblePosition += Offset;
    }
}
