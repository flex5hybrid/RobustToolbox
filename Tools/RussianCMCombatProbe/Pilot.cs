using System;
using System.Numerics;
using Robust.Shared.ContentPack;
using Robust.Shared.Log;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Events;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Client.RussianCMCombatPilot;

/// <summary>Drives the ordinary RussianCM predictive remote-gun input from the connected client.</summary>
public sealed class CombatPilot : GameClient
{
    private ISharedPlayerManager _players = default!;
    private Robust.Client.Timing.IClientGameTiming _timing = default!;
    private IEntityManager _entities = default!;
    private ISawmill _log = default!;
    private TimeSpan _nextStatus;

    public override void PostInit()
    {
        _players = Dependencies.Resolve<ISharedPlayerManager>();
        _timing = Dependencies.Resolve<Robust.Client.Timing.IClientGameTiming>();
        _entities = Dependencies.Resolve<IEntityManager>();
        _log = Dependencies.Resolve<ILogManager>().GetSawmill("pilot");
    }
    private float _cooldown;
    private uint _issued;

    public override void Update(ModUpdateLevel level, FrameEventArgs args)
    {
        if (level != ModUpdateLevel.PreEngine || _timing == null)
            return;
        var controlled = _players.LocalSession?.AttachedEntity;
        if (_timing.RealTime >= _nextStatus)
        {
            _log.Info($"PILOT_STATUS controlled={controlled} remote={_entities.HasComponent<RemoteWeaponOperatorComponent>(controlled)} issued={_issued}");
            _nextStatus = _timing.RealTime + TimeSpan.FromSeconds(15);
        }
        if (controlled is not {} pilot || !_entities.TryGetComponent<RemoteWeaponOperatorComponent>(pilot, out var remote) ||
            remote.SelectedWeapon is not {} gun || _entities.GetComponent<TransformComponent>(pilot).GridUid is not {} grid)
            return;
        _cooldown -= args.DeltaSeconds;
        if (_cooldown > 0)
            return;
        _cooldown = .34f;
        _entities.RaisePredictiveEvent(new RequestShootEvent
        {
            Gun = _entities.GetNetEntity(gun),
            Coordinates = _entities.GetNetCoordinates(new EntityCoordinates(grid, new Vector2(58.5f, 19.5f))),
            RearmSemiAuto = true,
            LastRealTick = _timing.LastRealTick
        });
        if (++_issued % 100 == 1)
            _log.Info($"COMBAT_INPUT issued={_issued}");
    }
}
