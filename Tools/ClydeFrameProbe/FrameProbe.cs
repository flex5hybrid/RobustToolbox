using System;
using System.Numerics;
using Robust.Client;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Profiling;
using Robust.Shared.Timing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.Client.ClydeFrameProbe;

/// <summary>Deterministic desktop scene for comparing two built clients with the same content assembly.</summary>
public sealed class FrameProbe : GameClient
{
    private const int Warmup = 300;
    private const int Samples = 1200;
    private readonly double[] _intervals = new double[Samples];
    private readonly double[] _gather = new double[Samples];
    private readonly double[] _swap = new double[Samples];
    private IClydeViewport _viewport = default!;
    private IGameTiming _timing = default!;
    private ISawmill _log = default!;
    private ProfManager _profiler = default!;
    private Eye _eye = default!;
    private MapId _map;
    private TimeSpan _last;
    private int _frame;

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
        entities.System<SharedMapSystem>().CreateMap(out _map);
        _eye = new Eye { Position = new MapCoordinates(Vector2.Zero, _map), Zoom = Vector2.One, DrawFov = false, DrawLight = false };
        _viewport = clyde.CreateViewport((1280, 720), "FrameProbe");
        _viewport.Eye = _eye;
        _viewport.AutomaticRender = true;
        Dependencies.Resolve<IUserInterfaceManager>().StateRoot.AddChild(new TextureRect { Texture = _viewport.RenderTarget.Texture });

        var sprites = entities.System<SpriteSystem>();
        var texture = clyde.CreateBlankTexture<Rgba32>((8, 8));
        using var image = new Image<Rgba32>(8, 8, new Rgba32(42, 190, 80, 255));
        texture.SetSubImage(Vector2i.Zero, image);
        for (var i = 0; i < 2048; i++)
        {
            var position = i == 0 ? Vector2.Zero : new Vector2((i % 64 - 31.5f) * .58f, (i / 64 - 15.5f) * .64f);
            var uid = entities.Spawn(null, new MapCoordinates(position, _map));
            var sprite = entities.EnsureComponent<SpriteComponent>(uid);
            sprites.AddTextureLayer((uid, sprite), texture);
        }

        _timing = Dependencies.Resolve<IGameTiming>();
        _profiler = Dependencies.Resolve<ProfManager>();
        _log = Dependencies.Resolve<ILogManager>().GetSawmill("frame-probe");
    }

    public override void Update(ModUpdateLevel level, FrameEventArgs args)
    {
        if (level != ModUpdateLevel.FramePostEngine || _timing == null)
            return;

        var now = _timing.RealTime;
        var index = _frame - Warmup;
        if (index >= 0 && index < Samples)
        {
            _intervals[index] = (now - _last).TotalMilliseconds;
            if (_profiler.IsEnabled)
                ReadPreviousFrame(index);
        }
        _last = now;

        if (_frame == 120)
        {
            var pixel = _viewport.RenderTarget.Texture.GetPixel(640, 360);
            _log.Info($"Center marker RGBA {pixel.RByte},{pixel.GByte},{pixel.BByte},{pixel.AByte}");
            if (pixel.RByte != 42 || pixel.GByte != 190 || pixel.BByte != 80 || pixel.AByte != 255)
                throw new InvalidOperationException("The center pixel does not contain the expected sprite.");
        }
        if (_frame >= 140)
            _eye.Position = new MapCoordinates(new Vector2((_frame % 120 - 60) / 120f, 0), _map);

        if (index == Samples - 1)
        {
            Report("frame", _intervals);
            if (_profiler.IsEnabled)
            {
                Report("gather", _gather);
                Report("swap", _swap);
            }
            Dependencies.Resolve<IGameController>().Shutdown("FrameProbe complete");
        }
        _frame++;
    }

    private void ReadPreviousFrame(int sampleIndex)
    {
        var buffer = _profiler.Buffer;
        var index = buffer.Index(buffer.IndexWriteOffset - 1);
        var gather = _profiler.GetStringIdx("Gather Sprites");
        var swap = _profiler.GetStringIdx("Swap buffers");
        for (var i = index.StartPos; i < index.EndPos; i++)
        {
            var log = buffer.Log(i);
            if (log.Type != ProfLogType.GroupEnd)
                continue;
            var group = log.GroupEnd;
            if (group.StringId == gather)
                _gather[sampleIndex] += group.Value.TimeAllocSample.Time * 1000;
            if (group.StringId == swap)
                _swap[sampleIndex] += group.Value.TimeAllocSample.Time * 1000;
        }
    }

    private void Report(string metric, double[] samples)
    {
        Array.Sort(samples);
        _log.Info($"FrameProbe RESULT {metric} ms p50={samples[599]:F4} p95={samples[1139]:F4} p99={samples[1187]:F4} max={samples[1199]:F4}");
    }
}
