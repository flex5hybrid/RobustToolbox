using System;
using System.Reflection;
using Robust.Client;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Client.Infrastructure;
using Robust.Shared;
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
    private readonly MethodInfo _prepared = typeof(Clyde).GetMethod("GetPreparedSprite", PrivateInstance)!;
    private readonly MethodInfo _gatherLights = typeof(Clyde).GetMethod("GetLightsToRender", PrivateInstance)!;
    private readonly FieldInfo _preparedLights = typeof(Clyde).GetField("_lightsToRenderList", PrivateInstance)!;
    private readonly IConfigurationManager _config;
    private readonly Func<int> _count;
    private readonly Func<int[], int, int> _drawIndex;
    private readonly Action<int[]?> _clear;
    private readonly Eye _eye = new();
    private readonly MapId _map;
    private readonly object?[] _arguments;

    public ClydeSpriteWorkload(RobustIntegrationTest.ClientIntegrationInstance client, MapId map, Angle rotation)
    {
        _map = map;
        _eye.Rotation = rotation;
        _config = client.Resolve<IConfigurationManager>();
        SetField("_cfg", _config);
        SetField("_entityManager", client.EntMan);
        SetField("_entitySystemManager", client.Resolve<IEntitySystemManager>());
        SetField("_parMan", client.Resolve<IParallelManager>());
        typeof(Clyde).GetMethod("EntityManagerOnAfterStartup", PrivateInstance)!.Invoke(_clyde, null);
        SetField("_maxLightRadius", _config.GetCVar(CVars.MaxLightRadius));
        typeof(Clyde).GetMethod("MaxLightsChanged", PrivateInstance)!.Invoke(_clyde, [2048]);

        _count = typeof(Clyde).GetProperty("PreparedSpriteCount", PrivateInstance)!
            .GetMethod!.CreateDelegate<Func<int>>(_clyde);
        _drawIndex = typeof(Clyde).GetMethod("GetSpriteDrawIndex", PrivateInstance)!
            .CreateDelegate<Func<int[], int, int>>(_clyde);
        _clear = typeof(Clyde).GetMethod("ClearPreparedSprites", PrivateInstance)!
            .CreateDelegate<Action<int[]?>>(_clyde);

        var viewportType = typeof(Clyde).GetNestedType("Viewport", BindingFlags.NonPublic)!;
        var viewport = Activator.CreateInstance(viewportType, 0L, default(ClydeHandle), "RT-COA", _clyde)!;
        GC.SuppressFinalize(viewport);
        viewportType.GetProperty("Size")!.SetValue(viewport, new Vector2i(1920, 1080));
        _arguments = [map, viewport, _eye, null, null];
    }

    public (long Work, long Checksum) Gather(Box2 bounds)
    {
        try
        {
            var sorted = GatherIndices(bounds);
            var count = _count();
            long order = 0;
            for (var i = 0; i < count; i++)
                order = unchecked(order * 31 + _drawIndex(sorted, i));
            return (count, order);
        }
        finally
        {
            EndGather();
        }
    }

    public (long Work, long Checksum) VerifyParity(Box2 bounds, Action mutate)
    {
        var savedLayout = _config.GetCVar(RtCoaCVars.SpriteRenderWorld);
        var savedSchedule = _config.GetCVar(RtCoaCVars.SpriteBatchMode);
        var savedSortProjection = _config.GetCVar(RtCoaCVars.ProjectSpriteSortTop);
        var savedPoseIndex = _config.GetCVar(RtInfraCVars.SpritePoseIndex);
        var savedSnapshotJobs = _config.GetCVar(RtInfraCVars.SpriteSnapshotJobs);
        var savedPersistent = _config.GetCVar(RtInfraCVars.PersistentRenderWorld);
        var savedDirectOrder = _config.GetCVar(RtInfraCVars.DirectSpriteOrder);
        var savedBatchProjection = _config.GetCVar(RtInfraCVars.BatchProjectionMatch);
        try
        {
            _config.SetCVar(RtCoaCVars.SpriteRenderWorld, false);
            _config.SetCVar(RtCoaCVars.SpriteBatchMode, 0);
            _config.SetCVar(RtCoaCVars.ProjectSpriteSortTop, false);
            _config.SetCVar(RtInfraCVars.SpritePoseIndex, false);
            _config.SetCVar(RtInfraCVars.SpriteSnapshotJobs, false);
            _config.SetCVar(RtInfraCVars.PersistentRenderWorld, false);
            _config.SetCVar(RtInfraCVars.DirectSpriteOrder, false);
            var baseline = Snapshot(bounds);
            _config.SetCVar(RtInfraCVars.SpritePoseIndex, true);
            _config.SetCVar(RtInfraCVars.SpriteSnapshotJobs, true);
            _config.SetCVar(RtInfraCVars.PersistentRenderWorld, true);
            _config.SetCVar(RtInfraCVars.DirectSpriteOrder, true);
            _config.SetCVar(RtInfraCVars.BatchProjectionMatch, true);
            for (var i = 0; i < 3; i++)
            {
                _config.SetCVar(RtCoaCVars.SpriteRenderWorld, true);
                _config.SetCVar(RtCoaCVars.ProjectSpriteSortTop, true);
                _config.SetCVar(RtCoaCVars.SpriteBatchMode, i);
                AssertSameDrawRecords(baseline, Snapshot(bounds), $"schedule {i}");
            }

            mutate();
            var updatedCache = Snapshot(bounds);
            _config.SetCVar(RtInfraCVars.PersistentRenderWorld, false);
            AssertSameDrawRecords(Snapshot(bounds), updatedCache, "dirty projection");
            return (baseline.Length, baseline.Length);
        }
        finally
        {
            _config.SetCVar(RtCoaCVars.SpriteRenderWorld, savedLayout);
            _config.SetCVar(RtCoaCVars.SpriteBatchMode, savedSchedule);
            _config.SetCVar(RtCoaCVars.ProjectSpriteSortTop, savedSortProjection);
            _config.SetCVar(RtInfraCVars.SpritePoseIndex, savedPoseIndex);
            _config.SetCVar(RtInfraCVars.SpriteSnapshotJobs, savedSnapshotJobs);
            _config.SetCVar(RtInfraCVars.PersistentRenderWorld, savedPersistent);
            _config.SetCVar(RtInfraCVars.DirectSpriteOrder, savedDirectOrder);
            _config.SetCVar(RtInfraCVars.BatchProjectionMatch, savedBatchProjection);
        }
    }

    private static void AssertSameDrawRecords(object?[] expected, object?[] actual, string mode)
    {
        if (actual.Length != expected.Length)
            throw new InvalidOperationException($"Clyde {mode} changed the number of prepared sprites.");

        for (var i = 0; i < expected.Length; i++)
        {
            if (!Equals(expected[i], actual[i]))
                throw new InvalidOperationException($"Clyde {mode} changed sorted draw record {i}.");
        }
    }

    private object?[] Snapshot(Box2 bounds)
    {
        try
        {
            var sorted = GatherIndices(bounds);
            var result = new object?[_count()];
            var index = new object?[1];
            for (var i = 0; i < result.Length; i++)
            {
                index[0] = _drawIndex(sorted, i);
                result[i] = _prepared.Invoke(_clyde, index);
            }
            return result;
        }
        finally
        {
            EndGather();
        }
    }

    public (long Work, long Checksum) GatherLights(Box2 bounds)
    {
        var (count, expanded) = PrepareLights(bounds);
        return (count, (long) BitConverter.SingleToInt32Bits(expanded.Left)
            + BitConverter.SingleToInt32Bits(expanded.Bottom)
            + BitConverter.SingleToInt32Bits(expanded.Right)
            + BitConverter.SingleToInt32Bits(expanded.Top));
    }

    public (long Work, long Checksum) VerifyLightParity(Box2 bounds)
    {
        var saved = _config.GetCVar(RtCoaCVars.FuseLightPreparation);
        try
        {
            _config.SetCVar(RtCoaCVars.FuseLightPreparation, false);
            var baseline = PrepareLights(bounds);
            var before = (Array) ((Array) _preparedLights.GetValue(_clyde)!).Clone();
            _config.SetCVar(RtCoaCVars.FuseLightPreparation, true);
            var candidate = PrepareLights(bounds);
            var after = (Array) _preparedLights.GetValue(_clyde)!;
            if (baseline != candidate)
                throw new InvalidOperationException("Light fusion changed the count or occluder query bounds.");
            for (var i = 0; i < baseline.Count; i++)
            {
                if (!Equals(before.GetValue(i), after.GetValue(i)))
                    throw new InvalidOperationException($"Light fusion changed draw record {i}.");
            }
            return (baseline.Count, baseline.Count);
        }
        finally
        {
            _config.SetCVar(RtCoaCVars.FuseLightPreparation, saved);
        }
    }

    private (int Count, Box2 Bounds) PrepareLights(Box2 bounds)
    {
        return ((int, Box2)) _gatherLights.Invoke(
            _clyde, [_map, new Box2Rotated(bounds, default, default), bounds])!;
    }

    private int[] GatherIndices(Box2 bounds)
    {
        _eye.Position = new MapCoordinates(bounds.Center, _map);
        _arguments[3] = new Box2Rotated(bounds, _eye.Rotation, bounds.Center);
        _gather.Invoke(_clyde, _arguments);
        return (int[]) _arguments[4]!;
    }

    private void EndGather()
    {
        var indices = (int[]?) _arguments[4];
        _arguments[4] = null;
        _clear(indices);
    }

    private void SetField(string name, object value)
    {
        typeof(Clyde).GetField(name, PrivateInstance)!.SetValue(_clyde, value);
    }
}
