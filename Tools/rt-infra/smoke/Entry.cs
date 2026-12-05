using System;
using System.Numerics;
using System.Security.Cryptography;
using Robust.Client;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.RtInfraSmoke;

public sealed class Entry : GameClient
{
    private readonly Stopwatch _clock = new();
    private readonly Eye _eye = new();
    private ViewportContainer _viewport = default!;
    private IConsoleHost _console = default!;
    private int _stage;

    public override void Init()
    {
        var factory = Dependencies.Resolve<IComponentFactory>();
        factory.DoAutoRegistrations();
        factory.GenerateNetIds();
    }

    public override void Update(ModUpdateLevel level, FrameEventArgs args)
    {
        if (level != ModUpdateLevel.FramePostEngine)
            return;

        if (_stage == 0)
            PrepareScene();

        if (_viewport.Viewport is { } viewport)
            viewport.Eye = _eye;

        if (_stage == 1 && _clock.Elapsed.TotalSeconds >= 2)
        {
            _console.ExecuteCommand("perf_start 4");
            _stage = 2;
        }

        if (_stage == 2 && _clock.Elapsed.TotalSeconds >= 6)
        {
            _console.ExecuteCommand("perf_stop");
            Dependencies.Resolve<IClyde>().Screenshot(ScreenshotType.Final, image =>
            {
                using var pixels = image;
                var data = new byte[pixels.Width * pixels.Height * 3];
                pixels.CopyPixelDataTo(data);
                Console.WriteLine($"RT-INFRA pixel SHA-256 ({pixels.Width}x{pixels.Height}): {Convert.ToHexString(SHA256.HashData(data))}");
            });
            _stage = 3;
        }

        if (_stage == 3 && _clock.Elapsed.TotalSeconds >= 10)
            _console.ExecuteCommand("quit");
    }

    private void PrepareScene()
    {
        Dependencies.Resolve<IBaseClient>().StartSinglePlayer();
        _console = Dependencies.Resolve<IConsoleHost>();
        var entities = Dependencies.Resolve<IEntityManager>();
        var map = entities.System<SharedMapSystem>().CreateMap(out var mapId);
        var sprites = entities.System<SpriteSystem>();
        var lights = entities.System<SharedPointLightSystem>();
        var parent = entities.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
        for (var i = 0; i < 320; i++)
        {
            var position = new Vector2(i % 20 - 10, i / 20 - 8) * 0.55f;
            var uid = entities.SpawnAttachedTo(null, new EntityCoordinates(parent, position));
            var sprite = entities.AddComponent<SpriteComponent>(uid);
            sprites.AddTextureLayer((uid, sprite), Texture.White);
            sprites.SetScale((uid, sprite), new Vector2(12, 12));
            sprites.SetDrawDepth((uid, sprite), i % 4);
            if (i % 32 == 0)
                lights.EnsureLight(uid);
        }

        _eye.Position = new MapCoordinates(Vector2.Zero, mapId);
        _eye.Rotation = Angle.FromDegrees(9);
        _eye.DrawFov = false;
        _viewport = new ViewportContainer();
        Dependencies.Resolve<IUserInterfaceManager>().StateRoot.AddChild(_viewport);
        LayoutContainer.SetAnchorPreset(_viewport, LayoutContainer.LayoutPreset.Wide);
        _clock.Start();
        _stage = 1;
    }
}
