using Robust.Client.GameObjects;
using Robust.Client.Timing;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.SimulationEnhanced;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using System;
using System.Collections.Generic;

namespace Robust.Client.GameStates;

/// <summary>
/// Tracks dirty entities on the client for the purposes of gamestatemanager.
/// </summary>
public sealed partial class ClientDirtySystem : EntitySystem
{
    [Dependency] private IClientGameTiming _timing = default!;
    [Dependency] private IComponentFactory _compFact = default!;
    [Dependency] private IConfigurationManager _cfg = default!;

    // Entities that have removed networked components
    // could pool the ushort sets, but predicted component changes are rare... soo...
    internal readonly Dictionary<EntityUid, HashSet<ushort>> RemovedComponents = new();

    internal readonly HashSet<EntityUid> DirtyEntities = new(256);

    /// <summary>
    /// RuCM Simulation Enhanced (R1): entities whose transform an interpolation write changed during prediction
    /// without marking them dirty. Rollback restores their transform from the last server state.
    /// </summary>
    internal readonly HashSet<EntityUid> LerpWritten = new(256);

    /// <summary>
    /// RuCM Simulation Enhanced (R2, <see cref="SimCVars.RollbackDirtyComponents"/>): networked components whose
    /// <see cref="IComponent.LastModifiedTick"/> moved past <see cref="IGameTiming.LastRealTick"/>, per entity. These
    /// are exactly the components the stock rollback pass acts on. Entries outlive a reset only while the component
    /// still counts as modified (an entity that was not reset).
    /// </summary>
    internal readonly Dictionary<EntityUid, List<IComponent>> ModifiedComponents = new();

    private readonly Stack<List<IComponent>> _modifiedPool = new();
    private readonly List<EntityUid> _modifiedPrune = new();
    private ClientEntityManager? _clientEntMan;

    /// <summary>
    /// R2: recording is on and complete. Modifications from before <see cref="_trackedSince"/> were not recorded, so
    /// the recorded path is used only once <see cref="IGameTiming.LastRealTick"/> has reached it.
    /// </summary>
    internal bool TracksModifiedComponents => _clientEntMan is { TrackComponentModifications: true }
                                              && _timing.LastRealTick >= _trackedSince;

    private GameTick _trackedSince;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<EntityTerminatingEvent>(OnTerminate);
        EntityManager.EntityDirtied += OnEntityDirty;
        EntityManager.ComponentRemoved += OnCompRemoved;

        _clientEntMan = EntityManager as ClientEntityManager;
        if (_clientEntMan != null)
        {
            _clientEntMan.DirtyTracker = this;
            Subs.CVar(_cfg, SimCVars.RollbackDirtyComponents, SetTrackModifiedComponents, true);
        }
    }

    private void SetTrackModifiedComponents(bool value)
    {
        if (_clientEntMan == null || _clientEntMan.TrackComponentModifications == value)
            return;

        ClearModifiedComponents();
        _clientEntMan.TrackComponentModifications = value;
        _trackedSince = _timing.CurTick;
    }

    public override void Shutdown()
    {
        base.Shutdown();
        EntityManager.EntityDirtied -= OnEntityDirty;
        EntityManager.ComponentRemoved -= OnCompRemoved;
        if (_clientEntMan != null)
        {
            _clientEntMan.TrackComponentModifications = false;
            _clientEntMan.DirtyTracker = null;
        }

        Reset();
        ClearModifiedComponents();
    }

    private void OnTerminate(ref EntityTerminatingEvent ev)
    {
        if (!_timing.InPrediction || IsClientSide(ev.Entity))
            return;

        // Client-side entity deletion is not supported and will cause errors.
        Log.Error($"Predicting the deletion of a networked entity: {ToPrettyString(ev.Entity.Owner, ev.Entity.Comp)}. Trace: {Environment.StackTrace}");
    }

    private void OnCompRemoved(RemovedComponentEventArgs args)
    {
        if (args.Terminating)
            return;

        var uid = args.BaseArgs.Owner;
        var comp = args.BaseArgs.Component;
        if (!_timing.InPrediction || !comp.NetSyncEnabled || IsClientSide(uid, args.Meta))
            return;

        // Was this component added during prediction? If yes, then there is no need to re-add it when resetting.
        if (comp.CreationTick > _timing.LastRealTick)
            return;

        var netId = _compFact.GetRegistration(comp).NetID;
        if (netId != null)
            RemovedComponents.GetOrNew(uid).Add(netId.Value);
    }

    public void Reset()
    {
        if (ModifiedComponents.Count > 0)
            PruneModifiedComponents();

        DirtyEntities.Clear();
        LerpWritten.Clear();
        RemovedComponents.Clear();
    }

    /// <summary>
    /// R2: called by <see cref="ClientEntityManager"/> for every component modification or addition while tracking.
    /// Records the component the first time it counts as modified since the last real tick.
    /// </summary>
    internal void RecordModified(EntityUid uid, IComponent component, GameTick previous, bool added)
    {
        if (!component.NetSyncEnabled)
            return;

        var last = _timing.LastRealTick;
        if (component.LastModifiedTick <= last)
            return;

        // Already modified since the last real tick, so already recorded (entries of components that still count as
        // modified survive Reset). Additions are new instances.
        if (!added && previous > last)
            return;

        if (!ModifiedComponents.TryGetValue(uid, out var list))
        {
            list = _modifiedPool.Count > 0 ? _modifiedPool.Pop() : new List<IComponent>(4);
            ModifiedComponents.Add(uid, list);
        }
        else if (list.Contains(component))
        {
            return;
        }

        list.Add(component);
    }

    /// <summary>
    /// After a rollback: entities that were reset have no modified components left. For the others keep only the
    /// components that still count as modified.
    /// </summary>
    private void PruneModifiedComponents()
    {
        var last = _timing.LastRealTick;
        foreach (var (uid, list) in ModifiedComponents)
        {
            if (!DirtyEntities.Contains(uid))
            {
                list.RemoveAll(c => c.Deleted || c.LastModifiedTick <= last);
                if (list.Count > 0)
                    continue;
            }

            _modifiedPrune.Add(uid);
        }

        foreach (var uid in _modifiedPrune)
        {
            if (ModifiedComponents.Remove(uid, out var list))
                ReturnModified(list);
        }

        _modifiedPrune.Clear();
    }

    private void ClearModifiedComponents()
    {
        foreach (var list in ModifiedComponents.Values)
        {
            ReturnModified(list);
        }

        ModifiedComponents.Clear();
    }

    private void ReturnModified(List<IComponent> list)
    {
        list.Clear();
        if (_modifiedPool.Count < 1024)
            _modifiedPool.Push(list);
    }

    private void OnEntityDirty(Entity<MetaDataComponent> e)
    {
        if (_timing.InPrediction && !IsClientSide(e, e))
            DirtyEntities.Add(e);
    }
}
