using System;
using System.Buffers;
using System.Reflection;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Threading;
using Robust.UnitTesting;

namespace Robust.Benchmarks.ClientCache;

/// <summary>
/// Exercises Clyde's CPU preparation path with an unbacked viewport. The private bridge keeps the
/// production baseline unchanged and never creates or calls a GL context.
/// </summary>
internal sealed class ClydeSpriteWorkload
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly Clyde _clyde = new();
    private readonly MethodInfo _gather = typeof(Clyde).GetMethod("GetSprites", PrivateInstance)!;
    private readonly Func<int> _count;
    private readonly Action _clear;
    private readonly Eye _eye = new();
    private readonly MapId _map;
    private readonly object?[] _arguments;

    public ClydeSpriteWorkload(RobustIntegrationTest.ClientIntegrationInstance client, MapId map, Angle rotation)
    {
        _map = map;
        _eye.Rotation = rotation;
        SetField("_cfg", client.Resolve<IConfigurationManager>());
        SetField("_entityManager", client.EntMan);
        SetField("_entitySystemManager", client.Resolve<IEntitySystemManager>());
        SetField("_parMan", client.Resolve<IParallelManager>());
        typeof(Clyde).GetMethod("EntityManagerOnAfterStartup", PrivateInstance)!.Invoke(_clyde, null);

        var list = typeof(Clyde).GetField("_drawingSpriteList", PrivateInstance)!.GetValue(_clyde)!;
        _count = list.GetType().GetProperty("Count")!.GetMethod!.CreateDelegate<Func<int>>(list);
        _clear = list.GetType().GetMethod("Clear")!.CreateDelegate<Action>(list);

        var viewportType = typeof(Clyde).GetNestedType("Viewport", BindingFlags.NonPublic)!;
        var viewport = Activator.CreateInstance(viewportType, 0L, default(ClydeHandle), "RT-COA", _clyde)!;
        GC.SuppressFinalize(viewport);
        viewportType.GetProperty("Size")!.SetValue(viewport, new Vector2i(1920, 1080));
        _arguments = [map, viewport, _eye, null, null];
    }

    public (long Work, long Checksum) Gather(Box2 bounds)
    {
        _eye.Position = new MapCoordinates(bounds.Center, _map);
        _arguments[3] = new Box2Rotated(bounds, _eye.Rotation, bounds.Center);
        try
        {
            _gather.Invoke(_clyde, _arguments);
            var count = _count();
            var sorted = (int[]) _arguments[4]!;
            long order = 0;
            for (var i = 0; i < count; i++)
                order = unchecked(order * 31 + sorted[i]);
            return (count, order);
        }
        finally
        {
            if (_arguments[4] is int[] sorted)
                ArrayPool<int>.Shared.Return(sorted);
            _arguments[4] = null;
            _clear();
        }
    }

    private void SetField(string name, object value)
    {
        typeof(Clyde).GetField(name, PrivateInstance)!.SetValue(_clyde, value);
    }
}
