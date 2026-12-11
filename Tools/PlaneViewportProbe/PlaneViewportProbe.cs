using System;
using System.Numerics;
using Robust.Client;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.Client.PlaneViewportProbe;

public sealed class PlaneViewportProbe : GameClient
{
    private readonly EntityUid[] _planes = new EntityUid[3];
    private readonly Rgba32[] _colors = { new(36, 185, 71), new(204, 42, 91), new(41, 98, 221) };
    private readonly Vector2 _landmark = new(2, -3);
    private IClydeViewport _viewport = default!;
    private SharedTransformSystem _transform = default!;
    private MapId _map;
    private int _frame;
    private int _phase;

    public override void Init()
    {
        var components = Dependencies.Resolve<IComponentFactory>();
        components.DoAutoRegistrations();
        components.GenerateNetIds();
    }

    public override void PostInit()
    {
        Dependencies.Resolve<IBaseClient>().StartSinglePlayer();
        var clyde = Dependencies.Resolve<IClyde>();
        var entities = Dependencies.Resolve<IEntityManager>();
        _transform = entities.System<SharedTransformSystem>();
        var map = entities.System<SharedMapSystem>().CreateMap(out _map);
        var origin = new EntityCoordinates(map, new Vector3(3, -6, 12));
        var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        for (var i = 0; i < _planes.Length; i++)
        {
            // The first two planes coincide geometrically. Their markers must remain distinct.
            var rotation = i == 2 ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, .7f) : orientation;
            var plane = entities.SpawnAttachedTo(null, origin, rotation);
            entities.EnsureComponent<PhysicsPlaneComponent>(plane);
            _planes[i] = plane;
            var marker = entities.SpawnAttachedTo(null, new EntityCoordinates(plane, _landmark.WithZ()));
            var sprite = entities.EnsureComponent<SpriteComponent>(marker);
            var texture = clyde.CreateBlankTexture<Rgba32>((16, 16));
            using var image = new Image<Rgba32>(16, 16, _colors[i]);
            texture.SetSubImage(Vector2i.Zero, image);
            entities.System<SpriteSystem>().AddTextureLayer((marker, sprite), texture);
        }
        _viewport = clyde.CreateViewport((320, 180), "PlaneProbe");
        _viewport.AutomaticRender = true;
        SelectPlane();
    }

    private void SelectPlane()
    {
        var plane = _planes[_phase];
        var frame = _transform.GetPhysicsPlaneFrame(plane);
        _viewport.Eye = new Eye
        {
            PhysicsPlane = plane, PlaneFrame = frame, DrawFov = false, DrawLight = false,
            Position = new MapCoordinates(frame.LiftPoint(_landmark), _map),
            Rotation = Angle.FromDegrees(31)
        };
    }

    public override void Update(ModUpdateLevel level, FrameEventArgs args)
    {
        if (level != ModUpdateLevel.FramePostEngine || _viewport == null || ++_frame < 30)
            return;
        _frame = 0;
        var center = _viewport.Size / 2;
        var color = _viewport.RenderTarget.Texture.GetPixel(center.X, center.Y);
        var expected = _colors[_phase];
        var actual = _viewport.LocalToWorld(center);
        var world = _viewport.Eye!.PlaneFrame.LiftPoint(_landmark);
        var error = Vector3.Distance(actual.Position, world);
        var ok = color.RByte == expected.R && color.GByte == expected.G && color.BByte == expected.B &&
                 actual.MapId == _map && error < .0001f;
        Dependencies.Resolve<ILogManager>().GetSawmill("plane.probe").Info($"PLANE_RESULT phase={_phase} rgba={color} error={error} pass={ok}");
        if (!ok || ++_phase == _planes.Length)
        {
            Dependencies.Resolve<IGameController>().Shutdown(ok ? "Plane probe passed" : "Plane probe failed");
            return;
        }
        SelectPlane();
    }
}
