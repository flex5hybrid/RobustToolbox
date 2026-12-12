using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Robust.Client;
using Robust.Client.ComponentTrees;
using Robust.Client.GameObjects;
using Robust.Client.Graphics.Clyde;
using Robust.Client.Infrastructure;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.UnitTesting;

namespace Robust.Benchmarks.ClientCache;

internal sealed class SceneWorkload
{
    private const string SpritePrototype = "RtCoaBenchSprite";
    private const string Prototypes = """
        - type: entity
          id: RtCoaBenchSprite
          components:
          - type: Sprite
            sprite: debugRotation.rsi
            layers:
            - state: direction1
        """;

    private readonly IEntityManager _entities;
    private readonly TransformSystem _transform;
    private readonly SpriteSystem _sprite;
    private readonly SpriteTreeSystem _sprites;
    private readonly LightTreeSystem _lights;
    private readonly OccluderSystem _occluders;
    private readonly Entity<TransformComponent>[] _actors;
    private readonly List<Entity<SpriteComponent, TransformComponent>> _spriteHits = new();
    private readonly List<Entity<SharedPointLightComponent, TransformComponent>> _lightHits = new();
    private readonly List<Entity<OccluderComponent, TransformComponent>> _occluderHits = new();
    private readonly MapId _map;
    private readonly EntityUid _mapEntity;
    private readonly int _width;
    private readonly ClydeSpriteWorkload? _clyde;
    private readonly List<EntityUid> _spriteParents = new();
    private readonly EntityUid _parityGrid;

    private SceneWorkload(RobustIntegrationTest.ClientIntegrationInstance client, string scenario, int entities)
    {
        _entities = client.EntMan;
        _transform = _entities.System<TransformSystem>();
        _sprite = _entities.System<SpriteSystem>();
        _sprites = _entities.System<SpriteTreeSystem>();
        _lights = _entities.System<LightTreeSystem>();
        _occluders = _entities.System<OccluderSystem>();
        var mapSystem = _entities.System<SharedMapSystem>();
        _mapEntity = mapSystem.CreateMap(out _map);
        _width = (int) Math.Ceiling(Math.Sqrt(entities));
        _actors = new Entity<TransformComponent>[entities];

        var all = scenario is "battle" or "session";
        var verify = scenario == "clyde-parity";
        var clydeLights = scenario is "clyde-lights" or "clyde-light-parity";
        var nested = verify || scenario is "clyde-nested" or "clyde-nested-moving";
        EntityUid gridUid = default;
        if (verify)
        {
            var grid = mapSystem.CreateGridEntity(_map);
            gridUid = grid.Owner;
            _parityGrid = gridUid;
            mapSystem.SetTile(gridUid, grid, Vector2i.Zero, new Tile(1));
            _transform.SetLocalPositionRotation(gridUid, new Vector2(2, 2), Angle.FromDegrees(15));
        }
        if (scenario == "churn")
            return;

        for (var i = 0; i < entities; i++)
        {
            var prototype = all || nested || scenario is "clyde" or "clyde-rotated" or "sprites" or "camera" ? SpritePrototype : null;
            var tree = verify && (i / 16 & 1) != 0 ? gridUid : _mapEntity;
            if (nested && i % 16 == 0)
            {
                var firstParent = _entities.SpawnAttachedTo(null, new EntityCoordinates(tree, Vector2.Zero));
                _spriteParents.Add(_entities.SpawnAttachedTo(null, new EntityCoordinates(firstParent, Vector2.Zero)));
            }
            var parent = nested ? _spriteParents[^1] : tree;
            var uid = _entities.SpawnAttachedTo(prototype, new EntityCoordinates(parent, Position(i)));
            _actors[i] = (uid, _entities.GetComponent<TransformComponent>(uid));
            if (verify)
            {
                _sprite.SetDrawDepth(uid, i % 7 - 3);
                if (i % 16 == 0)
                    _sprite.SetOffset(uid, new Vector2(0.25f, -0.125f));
            }

            if (clydeLights || scenario == "lights" || (all && i % 8 == 0))
            {
                var lightSystem = _entities.System<SharedPointLightSystem>();
                var light = lightSystem.EnsureLight(uid);
                if (clydeLights)
                    lightSystem.SetCastShadows(uid, (i % 4) == 0, light);
            }

            if (scenario == "occluders" || (clydeLights && i % 31 == 0) || (all && i % 4 == 0))
            {
                var polygon = new Vector2[]
                {
                    new(-0.5f, 0.25f), new(-0.2f, 0.5f), new(0.3f, 0.45f),
                    new(0.5f, 0.05f), new(0.2f, -0.45f), new(-0.35f, -0.4f),
                };
                _entities.AddComponent<OccluderComponent>(uid);
                _occluders.SetPolygon(uid, polygon);
            }
        }

        UpdateTrees();
        if (nested || clydeLights || scenario is "clyde" or "clyde-rotated")
            _clyde = new ClydeSpriteWorkload(client, _map, Angle.FromDegrees(scenario == "clyde" ? 0 : 27));
    }

    public static ClientCacheBench.Sample[] Run(string scenario, int entities, int warmup, int samples)
    {
        using var client = new RobustIntegrationTest.ClientIntegrationInstance(new()
        {
            LoadTestAssembly = false,
            ExtraPrototypes = Prototypes,
            CVarOverrides =
            {
                [CVars.ThreadParallelCount.Name] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
                [RtCoaCVars.SpriteTransformCache.Name] = Environment.GetEnvironmentVariable("RTCOA_BENCH_TRANSFORM_CACHE") ?? "false",
                [RtCoaCVars.SpriteRenderWorld.Name] = Environment.GetEnvironmentVariable("RTCOA_BENCH_RENDER_WORLD") ?? "false",
                [RtCoaCVars.SpriteBatchMode.Name] = Environment.GetEnvironmentVariable("RTCOA_BENCH_SPRITE_BATCH") ?? "0",
                [RtCoaCVars.FuseLightPreparation.Name] = Environment.GetEnvironmentVariable("RTCOA_BENCH_LIGHT_FUSION") ?? "false",
                [RtCoaCVars.ProjectSpriteSortTop.Name] = Environment.GetEnvironmentVariable("RTCOA_BENCH_SORT_TOP") ?? "false",
                [RtInfraCVars.SpritePoseIndex.Name] = Environment.GetEnvironmentVariable("RTINFRA_BENCH_POSE_INDEX") ?? "false",
                [RtInfraCVars.FrameArena.Name] = Environment.GetEnvironmentVariable("RTINFRA_BENCH_FRAME_ARENA") ?? "false",
                [RtInfraCVars.DirectPoseRows.Name] = Environment.GetEnvironmentVariable("RTINFRA_BENCH_DIRECT_POSE") ?? "false",
                [RtInfraCVars.SpriteSnapshotJobs.Name] = Environment.GetEnvironmentVariable("RTINFRA_BENCH_SNAPSHOT_JOBS") ?? "false",
                [RtInfraCVars.PersistentRenderWorld.Name] = Environment.GetEnvironmentVariable("RTINFRA_BENCH_PERSISTENT_WORLD") ?? "false",
                [RtInfraCVars.DirectSpriteOrder.Name] = Environment.GetEnvironmentVariable("RTINFRA_BENCH_DIRECT_ORDER") ?? "false",
                [RtInfraCVars.BatchProjectionMatch.Name] = Environment.GetEnvironmentVariable("RTINFRA_BENCH_BATCH_PROJECTION") ?? "false"
            }
        });
        ClientCacheBench.Sample[] results = null!;
        client.WaitPost(() =>
        {
            client.Resolve<IBaseClient>().StartSinglePlayer();
            var workload = new SceneWorkload(client, scenario, entities);
            results = ClientCacheBench.Measure(workload.GetStep(scenario), warmup, samples);
        }).GetAwaiter().GetResult();
        return results;
    }

    private Func<int, (long Work, long Checksum)> GetStep(string scenario) => scenario switch
    {
        "clyde" or "clyde-rotated" or "clyde-nested" => _ => _clyde!.Gather(SceneBounds()),
        "clyde-nested-moving" => GatherMoving,
        "clyde-parity" => VerifySpriteParity,
        "clyde-lights" => _ => _clyde!.GatherLights(SceneBounds()),
        "clyde-light-parity" => _ => _clyde!.VerifyLightParity(SceneBounds()),
        "ecs" => QueryEcs,
        "sprites" => _ => PrepareSpriteBounds(SceneBounds()),
        "movement" => Move,
        "lights" => _ => QueryLights(SceneBounds()),
        "occluders" => _ => QueryOccluders(SceneBounds()),
        "battle" => Battle,
        "churn" => Churn,
        "camera" => Camera,
        "session" => Session,
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    private (long, long) VerifySpriteParity(int frame)
    {
        return _clyde!.VerifyParity(SceneBounds(), () =>
        {
            var parent = _spriteParents[0];
            var position = _entities.GetComponent<TransformComponent>(parent).LocalPosition;
            _transform.SetLocalPosition(parent, position.X == 0 ? new Vector2(0.5f, -0.25f) : Vector2.Zero);
            _sprite.SetOffset(_actors[^1].Owner, (frame & 1) != 0 ? new Vector2(0.5f, 0.25f) : Vector2.Zero);
            _transform.SetLocalRotation(_parityGrid, Angle.FromDegrees((frame & 1) != 0 ? 22 : 15));
            _sprites.FrameUpdate(0);
        });
    }

    private (long, long) GatherMoving(int frame)
    {
        // Include producer cost by moving one group and processing the queued tree updates.
        var parent = _spriteParents[frame % _spriteParents.Count];
        var position = _entities.GetComponent<TransformComponent>(parent).LocalPosition;
        _transform.SetLocalPosition(parent, position.X == 0 ? new Vector2(0.25f, 0) : Vector2.Zero);
        _sprites.FrameUpdate(0);
        return _clyde!.Gather(SceneBounds());
    }

    private Vector2 Position(int i) => new(i % _width, i / _width);

    private Box2 SceneBounds() => new(-8, -8, _width + 8, _width + 8);

    private void UpdateTrees()
    {
        _sprites.FrameUpdate(0);
        _lights.FrameUpdate(0);
        _occluders.FrameUpdate(0);
    }

    private (long, long) QueryEcs(int iteration)
    {
        long checksum = 0;
        var count = 0;
        var query = _entities.AllEntityQueryEnumerator<TransformComponent, MetaDataComponent>();
        while (query.MoveNext(out var uid, out var xform, out _))
        {
            checksum += (int) uid + (long) xform.LocalPosition.X;
            count++;
        }

        return (count, checksum);
    }

    private (long, long) Move(int iteration)
    {
        var offset = new Vector2(0.125f * ((iteration & 1) + 1), 0);
        for (var i = 0; i < _actors.Length; i++)
        {
            var (uid, transform) = _actors[i];
            _transform.SetLocalPosition(uid, Position(i) + offset, transform);
        }

        return (_actors.Length, (long) (_actors[^1].Comp.LocalPosition.X * 8));
    }

    private (long, long) PrepareSpriteBounds(Box2 bounds)
    {
        _spriteHits.Clear();
        _sprites.QueryAabb(_spriteHits, _map, bounds);
        long checksum = 0;
        foreach (var (uid, sprite, xform) in _spriteHits)
        {
            var (position, rotation) = _transform.GetWorldPositionRotation(xform);
            var screen = Clyde.TransformCenteredBox(_sprite.GetLocalBounds((uid, sprite)),
                (float) (rotation + sprite.Rotation), position - bounds.Center, new Vector2(32, -32));
            checksum += BitConverter.SingleToInt32Bits(screen.Top);
        }

        return (_spriteHits.Count, checksum);
    }

    private (long, long) QueryLights(Box2 bounds)
    {
        _lightHits.Clear();
        _lights.QueryAabb(_lightHits, _map, bounds);
        long checksum = 0;
        foreach (var (_, light, xform) in _lightHits)
        {
            var (position, rotation) = _transform.GetWorldPositionRotation(xform);
            var center = position + rotation.RotateVec(light.Offset);
            checksum += (long) (center.X * 8) + (long) (light.Radius * 8);
        }

        return (_lightHits.Count, checksum);
    }

    private (long, long) QueryOccluders(Box2 bounds)
    {
        _occluderHits.Clear();
        _occluders.QueryAabb(_occluderHits, _map, bounds);
        long checksum = 0;
        long vertices = 0;
        foreach (var (_, occluder, xform) in _occluderHits)
        {
            var matrix = _transform.GetWorldMatrix(xform);
            foreach (var vertex in occluder.Polygon)
            {
                var world = Vector2.Transform(vertex, matrix);
                checksum += (long) (world.X * 8);
                vertices++;
            }
        }

        return (vertices, checksum);
    }

    private (long, long) Battle(int iteration)
    {
        var move = Move(iteration);
        UpdateTrees();
        var bounds = SceneBounds();
        var sprite = PrepareSpriteBounds(bounds);
        var light = QueryLights(bounds);
        var occluder = QueryOccluders(bounds);
        return (move.Item1 + sprite.Item1 + light.Item1 + occluder.Item1,
            move.Item2 + sprite.Item2 + light.Item2 + occluder.Item2);
    }

    private (long, long) Camera(int iteration)
    {
        var left = (iteration % 4) * (_width / 4f);
        return PrepareSpriteBounds(new Box2(left, -4, left + _width / 2f, _width + 4));
    }

    private (long, long) Churn(int iteration)
    {
        for (var i = 0; i < _actors.Length; i++)
        {
            var uid = _entities.SpawnAttachedTo(null, new EntityCoordinates(_mapEntity, Position(i)));
            _actors[i] = (uid, _entities.GetComponent<TransformComponent>(uid));
        }

        foreach (var (uid, _) in _actors)
            _entities.DeleteEntity(uid);

        return (2L * _actors.Length, _actors.Length);
    }

    private (long, long) Session(int iteration)
    {
        var battle = Battle(iteration);
        var camera = Camera(iteration);
        return (battle.Item1 + camera.Item1, battle.Item2 + camera.Item2);
    }
}
