using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Robust.Shared.Collections;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code for turning a list of visible entities into actual entity states.
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Generates a network entity state for the given entity.
    /// </summary>
    /// <param name="player">The player to generate this state for. This may be null if the state is for replay recordings.</param>
    /// <param name="entityUid">Uid of the entity to generate the state from.</param>
    /// <param name="fromTick">Only provide delta changes from this tick.</param>
    /// <param name="meta">The entity's metadata component</param>
    /// <returns>New entity State for the given entity.</returns>
    private EntityState GetEntityState(ICommonSession? player, EntityUid entityUid, GameTick fromTick, MetaDataComponent meta)
        // CMU14: entering entities still need a state even when there are no visible component changes.
        => TryGetEntityState(player, entityUid, fromTick, meta, includeEmpty: true)!;

    // CMU14 method: established entities may have only changes hidden from this recipient.
    private EntityState? TryGetEntityState(ICommonSession? player, EntityUid entityUid, GameTick fromTick,
        MetaDataComponent meta, bool includeEmpty = false)
    {
        // CMU14: dirty entities may have no changes visible to this recipient.
        // Rent a buffer only after finding a component that will actually be sent.
        List<ComponentChange>? changed = null;

        bool sendCompList = meta.LastComponentRemoved > fromTick;
        HashSet<ushort>? netComps = sendCompList ? GetNetComponentSet() : null;
        var stateEv = new ComponentGetState(player, fromTick);

        // CMU14: reuse only the dirty-component selection, never recipient filtering or component states.
        foreach (var (netId, component) in SelectStateComponents(meta, fromTick, sendCompList))
        {
            DebugTools.Assert(component.NetSyncEnabled);

            if (component.Deleted || !component.Initialized)
            {
                Log.Error($"Entity manager returned deleted or uninitialized component of type {component.GetType()} on entity {ToPrettyString(entityUid)} while generating entity state data for {player?.Name ?? "replay"}");
                continue;
            }

            // CMU14: untouched components need no recipient filtering unless a
            // removal requires rebuilding the complete visible component list.
            if (!sendCompList && component.LastModifiedTick <= fromTick)
                continue;

            if (component.SendOnlyToOwner && player != null && player.AttachedEntity != entityUid)
                continue;

            if (component.LastModifiedTick <= fromTick)
            {
                if (sendCompList && (!component.SessionSpecific || player == null || EntityManager.CanGetComponentState(component, player)))
                    netComps!.Add(netId);
                continue;
            }

            if (component.SessionSpecific && player != null && !EntityManager.CanGetComponentState(component, player))
                continue;

            var state = ComponentState(entityUid, component, netId, ref stateEv, out var excludeReplays);

            if (state is IComponentDeltaState && fromTick <= component.CreationTick)
            {
                var fullStateEv = new ComponentGetState(player, GameTick.Zero);
                state = ComponentState(entityUid, component, netId, ref fullStateEv, out excludeReplays);
            }

            if (excludeReplays && player == null)
                continue;

            // CMU14: established entities usually change only a few components.
            changed ??= GetComponentChangeList(fromTick <= meta.CreationTick ? meta.NetComponents.Count : 0);
            changed.Add(new ComponentChange(netId, state, component.LastModifiedTick));

            if (state != null)
            {
                DebugTools.Assert(fromTick > component.CreationTick || state is not IComponentDeltaState,
                    $"Expected full state for {ToPrettyString(entityUid)} / {EntityManager.ComponentFactory.CompName(component.GetType())}; got {state.GetType().Name}. From={fromTick}, event from={stateEv.FromTick}, creation={component.CreationTick}, modified={component.LastModifiedTick}.");
            }

            if (sendCompList)
                netComps!.Add(netId);
        }

        DebugTools.Assert(meta.EntityLastModifiedTick >= meta.LastComponentRemoved);
        DebugTools.Assert(GetEntity(meta.NetEntity) == entityUid);

        // CMU14: no state wrapper is needed when all changes are hidden from this recipient.
        // A component-removal list, including an empty one, must still reach the client.
        if (!includeEmpty && changed == null && netComps == null)
            return null;

        changed ??= GetComponentChangeList(0); // CMU14: retain empty entry/removal states and their wire representation.
        var entState = CMUGetEntityState(meta.NetEntity, changed, meta.EntityLastModifiedTick, netComps); // CMU14

        return entState;
    }

    private IComponentState? ComponentState(EntityUid uid, IComponent comp, ushort netId, ref ComponentGetState stateEv, out bool excludeReplays)
    {
        DebugTools.Assert(comp.NetSyncEnabled, $"Attempting to get component state for an un-synced component: {comp.GetType()}");
        // Reset the ComponentGetState data.
        stateEv.State = null;
        stateEv.ExcludeReplays = false;

        // CMU14: keep any later recipient filter outside the shared handler snapshot cache.
        if (!CMUTrySharedState(comp, ref stateEv))
        {
            _getStateHandlers![netId]?.Invoke(uid, comp, ref Unsafe.As<ComponentGetState, EntityEventBus.Unit>(ref stateEv));
            CMUStoreSharedState(comp, ref stateEv);
        }

        var state = stateEv.State;
        excludeReplays = stateEv.ExcludeReplays;
        return state;
    }

    /// <summary>
    /// Variant of <see cref="GetEntityState"/> that includes all entity data, including data that can be inferred implicitly from the entity prototype.
    /// </summary>
    private EntityState GetFullEntityState(ICommonSession player, EntityUid entityUid, MetaDataComponent meta)
    {
        var bus = EntityManager.EventBusInternal;
        var changed = GetComponentChangeList(meta.NetComponents.Count);
        var stateEv = new ComponentGetState(player, GameTick.Zero);

        HashSet<ushort> netComps = GetNetComponentSet();

        foreach (var (netId, component) in meta.NetComponents)
        {
            DebugTools.Assert(component.NetSyncEnabled);

            if (component.SendOnlyToOwner && player.AttachedEntity != entityUid)
                continue;

            if (component.SessionSpecific && !EntityManager.CanGetComponentState(bus, component, player))
                continue;

            var state = ComponentState(entityUid, component, netId, ref stateEv, out _);
            DebugTools.Assert(state is not IComponentDeltaState);
            changed.Add(new ComponentChange(netId, state, component.LastModifiedTick));
            netComps.Add(netId);
        }

        var entState = CMUGetEntityState(meta.NetEntity, changed, meta.EntityLastModifiedTick, netComps); // CMU14

        return entState;
    }

    /// <summary>
    /// Gets all entity states that have been modified after and including the provided tick.
    /// </summary>
    private void GetAllEntityStates(PvsSession pvsSession)
    {
        var toSend = _uidSetPool.Get();
        try
        {
            CollectAllEntityStates(pvsSession, toSend);
        }
        finally
        {
            _uidSetPool.Return(toSend);
        }
    }

    private void CollectAllEntityStates(PvsSession pvsSession, HashSet<EntityUid> toSend)
    {
        var session = pvsSession.Session;
        var toTick = _gameTiming.CurTick;
        var fromTick = pvsSession.FromTick;

        var chunkStates = pvsSession.CMUChunkStates; // CMU14: retain ordering scratch across replay/non-culling ticks.
        DebugTools.Assert(toSend.Count == 0);
        bool enumerateAll = fromTick == GameTick.Zero;
        DebugTools.AssertEqual(toTick, _gameTiming.CurTick);
        DebugTools.Assert(toTick > fromTick);

        // Null sessions imply this is a replay.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session != null && !_seenAllEnts.Contains(session))
        {
            enumerateAll = true;
            fromTick = GameTick.Zero;
        }

        if (toTick.Value - fromTick.Value > DirtyBufferSize)
        {
            // Fall back to enumerating over all entities.
            enumerateAll = true;
        }

        if (enumerateAll)
        {
            var query = AllEntityQuery<MetaDataComponent>();
            while (query.MoveNext(out var uid, out var md))
            {
                DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                if (md.EntityLastModifiedTick <= fromTick)
                    continue;

                // Full-state requests must include implicit prototype-backed component data, not just deltas.
                var state = pvsSession.RequestedFull && session != null
                    ? GetFullEntityState(session, uid, md)
                    : GetEntityState(session, uid, fromTick, md);

                if (state.Empty)
                {
                    Log.Error($@"{nameof(GetEntityState)} returned an empty state while enumerating entities.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                }

                AddOrderedState(pvsSession, state, md, chunkStates); // CMU14
            }
        }
        else
        {
            for (var i = fromTick.Value; i < toTick.Value;)
            {
                i++;
                if (!TryGetDirtyEntities(new GameTick(i), out var add, out var dirty))
                {
                    // This should be unreachable if `enumerateAll` is false.
                    throw new Exception($"Failed to get tick dirty data. tick: {i}, from: {fromTick}, to {toTick}, buffer: {DirtyBufferSize}");
                }

                foreach (var uid in add)
                {
                    if (!toSend.Add(uid) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    var state = GetEntityState(session, uid, fromTick, md);

                    if (state.Empty)
                    {
                        Log.Error($@"{nameof(GetEntityState)} returned an empty state for a new entity.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                        ReturnEntityState(state);
                        continue;
                    }

                    AddOrderedState(pvsSession, state, md, chunkStates); // CMU14
                }

                foreach (var uid in dirty)
                {
                    DebugTools.Assert(!add.Contains(uid));
                    if (!toSend.Add(uid) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    // CMU14: only recipient-visible changes need an entity-state wrapper.
                    var state = TryGetEntityState(session, uid, fromTick, md);
                    if (state != null)
                        AddOrderedState(pvsSession, state, md, chunkStates); // CMU14
                }
            }
        }

        pvsSession.States.AddRange(chunkStates);
        chunkStates.Clear(); // CMU14: ownership moved to States, including exceptional cleanup.
    }

    private static void AddOrderedState(
        PvsSession pvsSession,
        EntityState state,
        MetaDataComponent meta,
        List<EntityState> chunkStates) // CMU14: session-owned reusable storage.
    {
        if ((meta.Flags & MetaDataFlags.ChunkEntity) != 0)
        {
            chunkStates.Add(state);
            return;
        }

        // Chunk entities are nullspace entities, so their root relationship is not captured by the client's
        // transform-parent state sort. Keep all-game-state emission consistent with PVS chunk emission: roots first,
        // attached chunk entities second.
        pvsSession.States.Add(state);
    }
}
