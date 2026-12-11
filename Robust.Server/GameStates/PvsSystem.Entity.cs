using System;
using System.Collections.Generic;
using System.Diagnostics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Partial class for handling entity events (move, deletion, etc)
internal sealed partial class PvsSystem
{
    private void OnEntityMove(ref MoveEvent ev)
    {
        if (ev.OnlyRotation)
            return;

        UpdatePosition(ev.Entity.Owner, ev.Entity.Comp1, ev.Entity.Comp2, ev.OldPosition.EntityId);
    }

    private void OnTransformStartup(EntityUid uid, TransformComponent component, ref TransformStartupEvent args)
    {
        if (component.ParentUid == EntityUid.Invalid)
            return;

        UpdatePosition(uid, component, MetaData(uid), EntityUid.Invalid);
    }

    private void OnEntityTerminating(ref EntityTerminatingEvent ev)
    {
        var meta = ev.Entity.Comp;

        _deletedEntities.Add(meta.NetEntity);
        _deletedTick.Add(_gameTiming.CurTick);
        RemoveEntityFromChunk(ev.Entity.Owner, meta);
        if (_planes.HasComponent(ev.Entity.Owner) && _chunkSets.ContainsKey(ev.Entity.Owner))
            RemoveRoot(ev.Entity.Owner);
    }

    private void UpdatePosition(EntityUid uid, TransformComponent xform, MetaDataComponent meta, EntityUid oldParent)
    {
        if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
        {
            DebugTools.AssertNull(meta.LastPvsLocation);
            return;
        }

        // GridUid is only set after init.
        if (!xform._gridInitialized)
            _transform.InitializeGridUid(uid, xform);

        if (xform.GridUid == uid || _planes.HasComponent(uid))
            return;

        DebugTools.Assert(!HasComp<MapGridComponent>(uid));
        DebugTools.Assert(!HasComp<MapComponent>(uid));

        if (oldParent != xform.ParentUid)
        {
            HandleParentChange(uid, xform, meta);
            return;
        }

        if (xform.ParentUid != ChunkRoot(uid, xform))
            return;

        var location = new PvsChunkLocation(xform.ParentUid, GetChunkIndices(xform._localPosition.XY()));
        if (meta.LastPvsLocation == location)
            return;

        RemoveEntityFromChunk(uid, meta);
        AddEntityToChunk(uid, meta, location);
    }

    private void HandleParentChange(EntityUid uid, TransformComponent xform, MetaDataComponent meta)
    {
        RemoveEntityFromChunk(uid, meta);

        // moving to null space?
        if (xform.ParentUid == EntityUid.Invalid || xform.ParentUid == uid)
            return;

        var newRoot = ChunkRoot(uid, xform);
        if (newRoot == null)
        {
            AssertNullspace(xform.ParentUid);
            return;
        }

        // If directly parented to the chunk, add as a direct child.
        if (xform.ParentUid == newRoot)
        {
            var location = new PvsChunkLocation(newRoot.Value, GetChunkIndices(xform._localPosition.XY()));
            AddEntityToChunk(uid, meta, location);
            return;
        }

        // Else, mark the new parent's last chunk as dirty. Null implies it is already dirty.
        if (MetaData(xform.ParentUid).LastPvsLocation is { } loc)
            DirtyChunk(loc);
    }

    [Conditional("DEBUG")]
    private void AssertNullspace(EntityUid uid)
    {
        if (uid == EntityUid.Invalid || !_xformQuery.TryGetComponent(uid, out var xform))
            return;

        DebugTools.AssertNull(xform.GridUid);
        DebugTools.AssertNull(xform.MapUid);
        AssertNullspace(xform.ParentUid);
    }

    internal void SyncMetadata(MetaDataComponent meta)
    {
        if (meta.PvsData == PvsIndex.Invalid)
            return;

        ref var ptr = ref _metadataMemory.GetRef(meta.PvsData.Index);
        ptr.VisMask = meta.VisibilityMask;
        ptr.LifeStage = meta.EntityLifeStage;
    }

    private EntityUid? ChunkRoot(EntityUid uid, TransformComponent transform)
    {
        var plane = _transform.GetPhysicsPlane(uid);
        if (!plane.IsValid())
            return null;
        return transform.GridUid is { } grid && _transform.GetPhysicsPlane(grid) == plane ? grid : plane;
    }

    private void RefreshPlaneMembership(EntityUid root, TransformComponent transform)
    {
        _planeDescendants.Push((root, transform));
        while (_planeDescendants.TryPop(out var entry))
        {
            var (uid, xform) = entry;
            var meta = _metaQuery.GetComponent(uid);
            RemoveEntityFromChunk(uid, meta);
            if (xform.MapUid != uid && xform.GridUid != uid && !_planes.HasComponent(uid))
                HandleParentChange(uid, xform, meta);
            foreach (var child in xform._children)
            {
                if (_xformQuery.TryGetComponent(child, out var childTransform))
                    _planeDescendants.Push((child, childTransform));
            }
        }
    }

    private readonly Stack<(EntityUid, TransformComponent)> _planeDescendants = new();
}
