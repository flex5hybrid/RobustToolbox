using System;
using System.Numerics;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Log;
using Robust.Shared.Timing;
using Robust.Shared.Enums;
using Robust.Shared.Player;

namespace Content.SnapshotProbe;

#if SERVER
public sealed class Scene : GameServer
#else
public sealed class Scene : GameClient
#endif
{
    public override void Init()
    {
        var components = Dependencies.Resolve<IComponentFactory>();
        components.DoAutoRegistrations();
        components.GenerateNetIds();
    }

#if SERVER
    private EntityUid _map;
    private readonly EntityUid[] _actors = new EntityUid[600];
    private int _step;
    private SharedTransformSystem _transform = default!;
    private IGameTiming _timing = default!;
    private IEntityManager _entities = default!;
    private ISharedPlayerManager _players = default!;
    private ISawmill _log = default!;

    public override void PostInit()
    {
        _entities = Dependencies.Resolve<IEntityManager>();
        _players = Dependencies.Resolve<ISharedPlayerManager>();
        _timing = Dependencies.Resolve<IGameTiming>();
        _log = Dependencies.Resolve<ILogManager>().GetSawmill("snapshot.probe");
        _transform = _entities.System<SharedTransformSystem>();
        _map = _entities.System<SharedMapSystem>().CreateMap();
        for (var i = 0; i < _actors.Length; i++)
            _actors[i] = _entities.SpawnAttachedTo(null, new EntityCoordinates(_map, Position(i, 0)));
    }

    public override void Update(ModUpdateLevel level, FrameEventArgs args)
    {
        if (level != ModUpdateLevel.PreEngine)
            return;
        var active = 0;
        foreach (var user in _players.Sessions)
        {
            if (user.Status == SessionStatus.Connected)
            {
                var viewer = _entities.SpawnAttachedTo(null, new EntityCoordinates(_map, Vector2.Zero));
                _players.SetAttachedEntity(user, viewer);
                _players.JoinGame(user);
                _log.Info($"OBSERVER {user.Name} {user.UserId.UserId}");
            }
            if (user.Status == SessionStatus.InGame)
                active++;
        }

        if (active != 2 || _step > 990)
            return;
        _step++;
        if (_step == 240)
            _log.Info($"BEGIN {_timing.CurTick.Value}");
        if (_step == 990)
            _log.Info($"END {_timing.CurTick.Value}");
        if (_step <= 990)
        {
            for (var i = 0; i < _actors.Length; i++)
                _transform.SetLocalPosition(_actors[i], Position(i, _step));
        }
    }

    private static Vector2 Position(int actor, int step)
    {
        var angle = step * (MathF.PI / 55f) + actor * .07f;
        return new Vector2((actor % 30 - 14) * .32f + MathF.Sin(angle) * .12f,
            (actor / 30 - 10) * .32f + MathF.Cos(angle) * .12f);
    }
#else
    private ISharedPlayerManager _players = default!;
    private IEntityManager _entities = default!;
    private int _ticks;
    private Robust.Client.Timing.IClientGameTiming _timing = default!;
    private ISawmill _log = default!;

    public override void PostInit()
    {
        _players = Dependencies.Resolve<ISharedPlayerManager>();
        _entities = Dependencies.Resolve<IEntityManager>();
        _timing = Dependencies.Resolve<Robust.Client.Timing.IClientGameTiming>();
        _log = Dependencies.Resolve<ILogManager>().GetSawmill("snapshot.probe");
    }

    public override void Update(ModUpdateLevel level, FrameEventArgs args)
    {
        if (level == ModUpdateLevel.PreEngine && _players.LocalSession?.Status == SessionStatus.InGame && ++_ticks % 6 == 0)
        {
            _entities.RaisePredictiveEvent(new ProbePulse());
            if (_ticks % 60 == 0)
                _log.Info($"APPLIED {_timing.LastRealTick.Value}");
        }
    }
#endif
}
