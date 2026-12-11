using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Numerics;
using Content.Shared.Damage.Components;
using Content.Shared.CombatMode;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Content.Server.RussianCMCombatProbe;

/// <summary>Local Savannah acceptance scene. Install only in a disposable server product.</summary>
public sealed class CombatSystem : EntitySystem
{
    [Dependency] private readonly ISharedPlayerManager _players = default!;
    [Dependency] private readonly SharedGunSystem _guns = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly Content.Shared.Mind.SharedMindSystem _minds = default!;
    [Dependency] private readonly SharedCombatModeSystem _combat = default!;
    private EntityUid _grid, _gun, _victim, _pilot;
    private int _remoteShots, _pilotReplacements;
    private readonly Stopwatch _clock = new();
    private readonly HashSet<EntityUid> _placedObservers = new();
    private double _nextReport;
    private float _cooldown;
    private int _attempts, _projectiles, _hits, _deaths, _spawns;

    private float _lastDamage;

    public override void Initialize() => SubscribeLocalEvent<Content.Shared.CMU14.Hearing.CMUGunFiredEvent>(OnGunShot);

    private void OnGunShot(ref Content.Shared.CMU14.Hearing.CMUGunFiredEvent args)
    {
        if (_pilot.Valid && args.User == _pilot && args.Gun == _gun)
        {
            _remoteShots++;
            _projectiles++;
        }
    }

    public override void Update(float frameTime)
    {
        EntityUid? viewer = null;
        ICommonSession? pilotSession = null;
        foreach (var session in _players.Sessions)
        {
            if (_grid.Valid && session.Name.Contains("tzobserver", StringComparison.OrdinalIgnoreCase) &&
                session.AttachedEntity is { } observer && _placedObservers.Add(observer))
                _transform.SetCoordinates(observer, At(57.5f, 20.5f));

            if (session.Name.EndsWith("tzcombat", StringComparison.OrdinalIgnoreCase))
                viewer = session.AttachedEntity;
            if (session.Name.EndsWith("tzcombatpilot", StringComparison.OrdinalIgnoreCase))
            {
                viewer = session.AttachedEntity;
                pilotSession = session;
            }
        }
        if (viewer == null)
            return;

        if (!_clock.IsRunning)
        {
            var query = AllEntityQuery<MetaDataComponent, TransformComponent>();
            while (query.MoveNext(out _, out var meta, out var transform))
            {
                if (meta.EntityPrototype?.ID != "CMSpawnPointRiflemanAlpha" || transform.GridUid == null)
                    continue;
                _grid = transform.GridUid.Value;
                break;
            }
            if (!_grid.Valid || pilotSession != null && !_minds.TryGetMind(pilotSession.UserId, out _, out _))
                return;
            _transform.SetCoordinates(viewer.Value, At(57.5f, 20.5f));
            _gun = SpawnAttachedTo("RMCTurretGaussDumb", At(58.5f, 21.5f));
            if (pilotSession != null)
            {
                AssignPilot(pilotSession);
            }
            _clock.Start();
            Log.Info($"COMBAT_BEGIN grid={_grid} viewer={viewer} turret={_gun}");
        }
        if (pilotSession != null && (!TryComp<MobStateComponent>(_pilot, out var pilotState) ||
            pilotState.CurrentState != MobState.Alive))
        {
            var previous = _pilot;
            AssignPilot(pilotSession);
            if (!Deleted(previous))
                QueueDel(previous);
            _pilotReplacements++;
        }
        if (_victim.Valid && TryComp<DamageableComponent>(_victim, out var damaged))
        {
            var damage = (float) damaged.TotalDamage;
            if (damage > _lastDamage)
                _hits++;
            _lastDamage = damage;
        }
        _cooldown -= frameTime;
        if (_cooldown > 0)
            return;
        _cooldown = 0.3f;
        if (!_victim.Valid || !TryComp<MobStateComponent>(_victim, out var state) || state.CurrentState == MobState.Dead)
        {
            if (_victim.Valid)
            {
                if (!Deleted(_victim))
                    QueueDel(_victim);
                _deaths++;
            }
            _lastDamage = 0;
            _victim = SpawnAttachedTo(_spawns % 2 == 0 ? "CMXenoWarrior" : "CMXenoDrone", At(58.5f, 19.5f));
            _spawns++;
        }
        if (!_pilot.Valid && TryComp<GunComponent>(_gun, out var gun))
        {
            _attempts++;
            var shots = _guns.AttemptShoot((_gun, gun), _gun, Transform(_victim).Coordinates);
            _projectiles += shots?.Count ?? 0;
        }
        if (_clock.Elapsed.TotalSeconds >= _nextReport)
        {
            Log.Info($"COMBAT_SAMPLE seconds={(int)_clock.Elapsed.TotalSeconds} attempts={_attempts} projectiles={_projectiles} damageIncreases={_hits} replacements={_deaths} spawned={_spawns} remoteShots={_remoteShots} relievedPilots={_pilotReplacements} viewer={viewer} pilot={_pilot}");
            _nextReport += 30;
        }
    }

    private void AssignPilot(ICommonSession session)
    {
        _pilot = SpawnAttachedTo("CMMobHuman", At(57.5f, 20.5f));
        var remote = EnsureComp<RemoteWeaponOperatorComponent>(_pilot);
        remote.SelectedWeapon = _gun;
        Dirty(_pilot, remote);
        if (_minds.TryGetMind(session.UserId, out var mind, out _))
            _minds.TransferTo(mind.Value, _pilot, true);
        _combat.SetInCombatMode(_pilot, true);
    }

    private EntityCoordinates At(float x, float y) => new(_grid, new Vector2(x, y));
}
