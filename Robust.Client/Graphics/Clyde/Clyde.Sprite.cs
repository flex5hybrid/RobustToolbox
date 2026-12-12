using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Robust.Client.GameObjects;
using Robust.Client.Infrastructure;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Threading;
using Robust.Shared.Utility;

namespace Robust.Client.Graphics.Clyde;

// this partial class contains code specific to querying, processing & sorting sprites.
internal partial class Clyde
{
    [Shared.IoC.Dependency] private IParallelManager _parMan = default!;
    private readonly ClientScratchPool<SpriteFrame> _spriteFrames = new(2, 2 * 1024 * 1024);
    private SpriteFrame _spriteFrame = new();
    private const int FixedSpriteBatchSize = 25;
    private const int MinAdaptiveSpriteBatchSize = 96;

    private int PreparedSpriteCount => _spriteFrame.Dense ? _spriteFrame.Draws.Count : _spriteFrame.Legacy.Count;

    private RenderSprite GetPreparedSprite(int index)
    {
        return _spriteFrame.Dense ? _spriteFrame.Draws[index] : _spriteFrame.Legacy[index].Render;
    }

    private void ClearPreparedSprites(int[]? indices)
    {
        ReturnSpriteIndices(indices);
        _spriteFrame.Clear();
    }

    private void ReturnSpriteIndices(int[]? indices)
    {
        if (indices is { Length: > 0 } && !ReferenceEquals(indices, _spriteFrame.Indices))
            ArrayPool<int>.Shared.Return(indices);

        if (_spriteFrame.Sorted != null && !ReferenceEquals(_spriteFrame.Sorted, _spriteFrame.SortItems))
            ArrayPool<SpriteSortItem>.Shared.Return(_spriteFrame.Sorted);
        _spriteFrame.Sorted = null;
    }

    private int GetSpriteDrawIndex(int[] indices, int index)
    {
        return _spriteFrame.Sorted is { } sorted ? sorted[index].Index : indices[index];
    }

    private void GetSprites(MapId map, Viewport view, IEye eye, Box2Rotated worldBounds, out int[] indexList)
    {
        _spriteFrame.Dense = _cfg.GetCVar(RtCoaCVars.SpriteRenderWorld);
        _spriteFrame.RetainArrays = _cfg.GetCVar(RtInfraCVars.FrameArena);
        _spriteFrame.UseSnapshot = _spriteFrame.Dense && _cfg.GetCVar(RtInfraCVars.SpriteSnapshotJobs);
        _spriteFrame.UseProjectionCache = _spriteFrame.UseSnapshot && _cfg.GetCVar(RtInfraCVars.PersistentRenderWorld);
        _spriteFrame.BatchProjectionMatch = _spriteFrame.UseProjectionCache && _cfg.GetCVar(RtInfraCVars.BatchProjectionMatch);
        if (_spriteFrame.UseProjectionCache)
        {
            _spriteProjectionCache ??= new SpriteProjectionCache();
            _spriteProjectionCache.SelectView((view.Id, map));
        }
        else
        {
            _spriteProjectionCache?.SelectView(null);
        }
        ProcessSpriteEntities(map, view, eye, worldBounds);

        var count = PreparedSpriteCount;
        if (PerfCountersEnabled)
            PerfStats.SpritesQueried += count;
        var perfSortT0 = PerfT0();
        var sortItems = _spriteFrame.GetArray(ref _spriteFrame.SortItems, count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var data = GetPreparedSprite(i);
                sortItems[i] = new SpriteSortItem(
                    i, data.Sprite.DrawDepth, data.Sprite.RenderOrder, data.SortTop, data.Uid);
            }

            Array.Sort(sortItems, 0, count);
            if (_cfg.GetCVar(RtInfraCVars.DirectSpriteOrder))
            {
                _spriteFrame.Sorted = sortItems;
                indexList = [];
                return;
            }

            indexList = _spriteFrame.GetArray(ref _spriteFrame.Indices, count);
            for (var i = 0; i < count; i++)
                indexList[i] = sortItems[i].Index;
        }
        finally
        {
            if (!ReferenceEquals(sortItems, _spriteFrame.SortItems) &&
                !ReferenceEquals(sortItems, _spriteFrame.Sorted))
                ArrayPool<SpriteSortItem>.Shared.Return(sortItems);
            PerfAcc(ref PerfStats.SpriteSortTicks, perfSortT0);
        }
    }

    private sealed class SpriteFrame : IClientScratch
    {
        private const int MaxRetainedEntries = 32768;
        public readonly RefList<SpriteData> Legacy = new();
        public readonly List<RenderSprite> Draws = new();
        public readonly List<ComponentTreeEntry<SpriteComponent>> Candidates = new();
        public SpriteSortItem[] SortItems = [];
        public SpriteSortItem[]? Sorted;
        public int[] Indices = [];
        public bool Dense;
        public bool RetainArrays;
        public bool UseSnapshot;
        public bool UseProjectionCache;
        public bool BatchProjectionMatch;
        public bool ProjectDirtyRows;
        public readonly List<int> DirtyRows = new();
        public readonly List<SpriteProjectionInput> Inputs = new();

        public T[] GetArray<T>(ref T[] storage, int count)
        {
            if (!RetainArrays || count > MaxRetainedEntries)
                return ArrayPool<T>.Shared.Rent(count);

            if (count > storage.Length)
                storage = new T[Math.Min(MaxRetainedEntries, Math.Max(count, storage.Length * 2))];
            return storage;
        }

        public void Clear()
        {
            Legacy.Clear();
            Draws.Clear();
            Candidates.Clear();
            Inputs.Clear();
            DirtyRows.Clear();
            ProjectDirtyRows = false;
            if (!RetainArrays)
            {
                SortItems = [];
                Indices = [];
            }
        }

        public long Reset()
        {
            Clear();
            return (long) Legacy.Capacity * Unsafe.SizeOf<SpriteData>()
                + (long) Draws.Capacity * Unsafe.SizeOf<RenderSprite>()
                + (long) Candidates.Capacity * Unsafe.SizeOf<ComponentTreeEntry<SpriteComponent>>()
                + (long) Inputs.Capacity * Unsafe.SizeOf<SpriteProjectionInput>()
                + (long) DirtyRows.Capacity * sizeof(int)
                + (long) SortItems.Length * Unsafe.SizeOf<SpriteSortItem>()
                + (long) Indices.Length * sizeof(int);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ProcessSpriteEntities(MapId map, Viewport view, IEye eye, Box2Rotated worldBounds)
    {
        var query = _entityManager.GetEntityQuery<TransformComponent>();
        var gridQuery = _entityManager.GetEntityQuery<MapGridComponent>();
        var viewScale = eye.Scale * view.RenderScale * new Vector2(EyeManager.PixelsPerMeter, -EyeManager.PixelsPerMeter);
        var cacheTransforms = _cfg.GetCVar(RtCoaCVars.SpriteTransformCache);
        var treeData = new BatchData()
        {
            Sys = _entityManager.EntitySysManager.GetEntitySystem<TransformSystem>(),
            ViewRotation = eye.Rotation,
            CachedViewRotation = cacheTransforms ? new SpriteViewRotation(eye.Rotation) : null,
            ProjectSortTop = _cfg.GetCVar(RtCoaCVars.ProjectSpriteSortTop),
            ViewScale = viewScale,
            PreScaleViewOffset = view.Size / 2f / viewScale,
            ViewPosition = eye.Position.Position + eye.Offset
        };

        var mode = _cfg.GetCVar(RtCoaCVars.SpriteBatchMode);

        foreach (var (treeOwner, comp) in _spriteTreeSystem.GetIntersectingTrees(map, worldBounds))
        {
            var treeXform = query.GetComponent(treeOwner);
            var treePos = treeXform.LocalPosition;
            var inverse = cacheTransforms
                ? _transformSystem.GetInvWorldMatrix(treeXform, query)
                : _transformSystem.GetInvWorldMatrix(treeOwner);
            var bounds = inverse.TransformBox(worldBounds);
            DebugTools.Assert(treeXform.MapUid == treeXform.ParentUid || !treeXform.ParentUid.IsValid());

            if (gridQuery.HasComponent(treeOwner))
            {
                treePos += GetPixelSnapOffset(
                    treePos,
                    treeData.ViewPosition,
                    treeData.ViewRotation,
                    treeData.ViewScale,
                    view.Size);
            }

            treeData = treeData with
            {
                TreeOwner = treeOwner,
                TreePos = treePos,
                TreeRot = treeXform.LocalRotation,
                Sin = MathF.Sin((float)treeXform.LocalRotation),
                Cos = MathF.Cos((float)treeXform.LocalRotation),
            };

            var start = PreparedSpriteCount;
            var perfQueryT0 = PerfT0();
            if (_spriteFrame.Dense)
            {
                var candidates = _spriteFrame.Candidates;
                comp.Tree.QueryAabb(ref candidates,
                    static (ref List<ComponentTreeEntry<SpriteComponent>> state, in ComponentTreeEntry<SpriteComponent> value) =>
                    {
                        state.Add(value);
                        return true;
                    }, bounds, true);

                CollectionsMarshal.SetCount(_spriteFrame.Draws, start + candidates.Count);
            }
            else
            {
                var list = _spriteFrame.Legacy;
                comp.Tree.QueryAabb(ref list,
                    static (ref RefList<SpriteData> state, in ComponentTreeEntry<SpriteComponent> value) =>
                    {
                        ref var entry = ref state.AllocAdd();
                        entry.Uid = value.Uid;
                        entry.Sprite = value.Component;
                        entry.Xform = value.Transform;
                        return true;
                    }, bounds, true);
            }

            // Bounds can rebuild layers. Resolve dirty sprites on the render thread before dispatch.
            for (var i = start; i < PreparedSpriteCount; i++)
            {
                var sprite = _spriteFrame.Dense ? _spriteFrame.Candidates[i - start].Component : _spriteFrame.Legacy[i].Sprite;
                if (sprite.BoundsDirty)
                    _spriteSystem.GetLocalBounds((sprite.Owner, sprite));
            }
            PerfAcc(ref PerfStats.SpriteQueryTicks, perfQueryT0);
            var perfProcessT0 = PerfT0();
            treeData = treeData with { TreeStartIndex = start };
            if (_spriteFrame.UseSnapshot)
            {
                var perfSnapshotT0 = PerfT0();
                CaptureSpriteInputs(treeData);
                PerfAcc(ref PerfStats.SpriteSnapshotTicks, perfSnapshotT0);
            }
            var count = PreparedSpriteCount - start;
            if (!PreparePersistentSpriteChunk(treeData, start, count, mode))
                PrepareSpriteTree(start, count, treeData, mode);
            _spriteFrame.Candidates.Clear();
            _spriteFrame.Inputs.Clear();
            PerfAcc(ref PerfStats.SpriteProcessTicks, perfProcessT0);
        }
    }

    private void PrepareSpriteTree(int start, int count, BatchData batch, int mode)
    {
        var workers = Math.Clamp(_parMan.ParallelProcessCount, 1, Environment.ProcessorCount);
        if (mode == 1 || count < FixedSpriteBatchSize * 2)
        {
            ProcessSprites(start, count, batch);
            return;
        }

        if (mode == 2)
        {
            if (_spriteFrame.UseSnapshot)
            {
                var plan = ClientRangePlan.Create(count, workers, 256);
                if (plan.Ranges == 1)
                {
                    ProcessSprites(start, count, batch);
                    return;
                }

                var perfParallelT0 = PerfT0();
                Parallel.For(0, plan.Ranges, new ParallelOptions { MaxDegreeOfParallelism = plan.Workers }, i =>
                {
                    var (offset, size) = plan.GetRange(i);
                    ProcessSprites(start + offset, size, batch);
                });
                RecordSpriteParallel(perfParallelT0, plan.Ranges);
                return;
            }

            workers = Math.Min(workers, Environment.ProcessorCount);
            var batches = Math.Min(workers * 2, count / MinAdaptiveSpriteBatchSize);
            if (workers <= 1 || batches <= 1)
            {
                ProcessSprites(start, count, batch);
                return;
            }

            var perfAdaptiveT0 = PerfT0();
            Parallel.For(0, batches, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
            {
                var (offset, size) = GetBalancedSpriteRange(count, batches, i);
                ProcessSprites(start + offset, size, batch);
            });
            RecordSpriteParallel(perfAdaptiveT0, batches);
            return;
        }

        var fixedBatches = Math.Min(workers, count / FixedSpriteBatchSize);
        if (fixedBatches <= 1)
        {
            ProcessSprites(start, count, batch);
            return;
        }
        var perfFixedT0 = PerfT0();
        Parallel.For(0, fixedBatches, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
        {
            var (offset, size) = GetBalancedSpriteRange(count, fixedBatches, i);
            ProcessSprites(start + offset, size, batch);
        });
        RecordSpriteParallel(perfFixedT0, fixedBatches);
    }

    private void RecordSpriteParallel(long start, int jobs)
    {
        if (PerfCountersEnabled)
            PerfStats.SpriteParallelJobs += jobs;
        PerfAcc(ref PerfStats.SpriteParallelTicks, start);
    }

    internal static (int Offset, int Size) GetBalancedSpriteRange(int count, int batches, int index)
    {
        var size = count / batches;
        var extra = count % batches;
        return (index * size + Math.Min(index, extra), size + (index < extra ? 1 : 0));
    }

    internal static Vector2 GetPixelSnapOffset(
        Vector2 worldPosition,
        Vector2 viewPosition,
        Angle viewRotation,
        Vector2 viewScale,
        Vector2 viewportSize)
    {
        var viewPositionRelative = viewRotation.RotateVec(worldPosition - viewPosition);
        var screenPosition = viewPositionRelative * viewScale + viewportSize / 2f;
        var screenOffset = screenPosition.Rounded() - screenPosition;
        var viewOffset = screenOffset / viewScale;
        return (-viewRotation).RotateVec(viewOffset);
    }

    // Capture completes on the owner thread before any worker receives a range.
    private void CaptureSpriteInputs(in BatchData batch)
    {
        var candidates = CollectionsMarshal.AsSpan(_spriteFrame.Candidates);
        CollectionsMarshal.SetCount(_spriteFrame.Inputs, candidates.Length);
        var inputs = CollectionsMarshal.AsSpan(_spriteFrame.Inputs);
        for (var i = 0; i < inputs.Length; i++)
        {
            ref readonly var candidate = ref candidates[i];
            inputs[i] = ReadSpriteInput(candidate.Uid, candidate.Component, candidate.Transform, batch);
        }
    }

    private void ProcessSprites(int start, int count, in BatchData batch)
    {
        if (_spriteFrame.ProjectDirtyRows)
        {
            var output = CollectionsMarshal.AsSpan(_spriteFrame.Draws)[batch.TreeStartIndex..];
            var inputs = CollectionsMarshal.AsSpan(_spriteFrame.Inputs);
            var candidates = CollectionsMarshal.AsSpan(_spriteFrame.Candidates);
            var dirty = CollectionsMarshal.AsSpan(_spriteFrame.DirtyRows).Slice(start - batch.TreeStartIndex, count);
            foreach (var row in dirty)
                output[row] = ProjectSprite(inputs[row], candidates[row].Component, batch);
            return;
        }

        if (_spriteFrame.Dense)
        {
            var output = CollectionsMarshal.AsSpan(_spriteFrame.Draws).Slice(start, count);
            var offset = start - batch.TreeStartIndex;
            var candidates = CollectionsMarshal.AsSpan(_spriteFrame.Candidates).Slice(offset, count);
            if (_spriteFrame.UseSnapshot)
            {
                var inputs = CollectionsMarshal.AsSpan(_spriteFrame.Inputs).Slice(offset, count);
                for (var i = 0; i < output.Length; i++)
                {
                    ref readonly var input = ref inputs[i];
                    output[i] = ProjectSprite(input, candidates[i].Component, batch);
                }
            }
            else
            {
                for (var i = 0; i < output.Length; i++)
                {
                    ref readonly var candidate = ref candidates[i];
                    output[i] = PrepareSprite(candidate.Uid, candidate.Component, candidate.Transform, batch);
                }
            }

            return;
        }

        for (var i = start; i < start + count; i++)
        {
            ref var data = ref _spriteFrame.Legacy[i];
            data.Render = PrepareSprite(data.Uid, data.Sprite, data.Xform, batch);
        }
    }

    private RenderSprite PrepareSprite(EntityUid uid, SpriteComponent sprite, TransformComponent transform, in BatchData batch)
    {
        var input = ReadSpriteInput(uid, sprite, transform, batch);
        return ProjectSprite(input, sprite, batch);
    }

    private SpriteProjectionInput ReadSpriteInput(EntityUid uid, SpriteComponent sprite, TransformComponent transform, in BatchData batch)
    {
        DebugTools.Assert(sprite.Visible);
        Vector2 position;
        Angle rotation;
        // RT-INFRA R3: interpolated entities in the chain are drawn from their render poses.
        if (!(batch.Sys.RenderPoseLerp &&
              batch.Sys.TryGetRenderRelativePositionRotation(transform, batch.TreeOwner, out position, out rotation)) &&
            (!_spriteTreeSystem.UseCachedPoses || transform.ParentUid == batch.TreeOwner ||
            !_spriteTreeSystem.TryGetPose(uid, sprite, batch.TreeOwner, out position, out rotation)))
        {
            (position, rotation) = batch.Sys.GetRelativePositionRotation(transform, batch.TreeOwner);
        }

        return new SpriteProjectionInput(rotation, sprite.Rotation, position, sprite.Offset,
            sprite._bounds, uid, sprite.NoRotation ? 1 : 0);
    }

    private static RenderSprite ProjectSprite(in SpriteProjectionInput input, SpriteComponent sprite, in BatchData batch)
    {
        var pos = input.Position;
        var worldPos = new Vector2(
            batch.TreePos.X + batch.Cos * pos.X - batch.Sin * pos.Y,
            batch.TreePos.Y + batch.Sin * pos.X + batch.Cos * pos.Y);

        var rot = input.Rotation + batch.TreeRot;
        var finalRotation = (float) (input.Flags != 0
            ? input.SpriteRotation
            : input.SpriteRotation + rot + batch.ViewRotation);

        pos = worldPos;
        if (input.SpriteOffset != Vector2.Zero)
        {
            pos += input.Flags != 0
                ? (-batch.ViewRotation).RotateVec(input.SpriteOffset)
                : rot.RotateVec(input.SpriteOffset);
        }

        var relativeToEye = pos - batch.ViewPosition;
        pos = batch.CachedViewRotation is { } cached
            ? cached.Rotate(relativeToEye)
            : batch.ViewRotation.RotateVec(relativeToEye);

        var offset = pos + batch.PreScaleViewOffset;
        var sortTop = batch.ProjectSortTop
            ? TransformCenteredBoxTop(input.Bounds, finalRotation, offset, batch.ViewScale)
            : TransformCenteredBox(input.Bounds, finalRotation, offset, batch.ViewScale).Top;
        return new RenderSprite(input.Uid, sortTop, worldPos, rot, sprite);
    }

    private readonly record struct SpriteProjectionInput(
        Angle Rotation, Angle SpriteRotation, Vector2 Position, Vector2 SpriteOffset, Box2 Bounds, EntityUid Uid, int Flags);

    internal static float TransformCenteredBoxTop(in Box2 box, float angle, in Vector2 offset, in Vector2 scale)
    {
        if (!float.IsFinite(box.Left) || !float.IsFinite(box.Right)
            || !float.IsFinite(box.Bottom) || !float.IsFinite(box.Top)
            || !float.IsFinite(angle) || !float.IsFinite(offset.Y) || !float.IsFinite(scale.Y)
            || box.Left > box.Right || box.Bottom > box.Top || scale.Y >= 0)
        {
            return TransformCenteredBox(box, angle, offset, scale).Top;
        }

        // Screen-space Y is inverted. Minimize the unscaled Y projection before adding the offset.
        var sin = MathF.Sin(angle);
        var cos = MathF.Cos(angle);
        var x = sin < 0 ? box.Right : box.Left;
        var y = cos < 0 ? box.Top : box.Bottom;
        return (x * sin + y * cos + offset.Y) * scale.Y;
    }

    /// <summary>
    /// This is effectively a specialized combination of a <see cref="Matrix3Helpers.TransformBox(Matrix3x2, in Box2)"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe Box2 TransformCenteredBox(in Box2 box, float angle, in Vector2 offset, in Vector2 scale)
    {
        var boxVec = Unsafe.As<Box2, Vector128<float>>(ref Unsafe.AsRef(in box));
        var sin = Vector128.Create(MathF.Sin(angle));
        var cos = Vector128.Create(MathF.Cos(angle));
        var boxX = Vector128.Shuffle(boxVec, Vector128.Create(0, 0, 2, 2));
        var boxY = Vector128.Shuffle(boxVec, Vector128.Create(1, 3, 3, 1));

        var x = boxX * cos - boxY * sin;
        var y = boxX * sin + boxY * cos;
        var lbrt = SimdHelpers.GetAABB(x, y);

        // This function is for sprites, which flip the y-axis via the scale, so we need to flip t & b.
        DebugTools.Assert(scale.Y < 0);
        lbrt = Vector128.Shuffle(lbrt, Vector128.Create(0,3,2,1));

        var offsetVec = Unsafe.As<Vector2, Vector128<float>>(ref Unsafe.AsRef(in offset)); // upper undefined
        var scaleVec = Unsafe.As<Vector2, Vector128<float>>(ref Unsafe.AsRef(in scale)); // upper undefined
        offsetVec = Vector128.Shuffle(offsetVec, Vector128.Create(0, 1, 0, 1));
        scaleVec = Vector128.Shuffle(scaleVec, Vector128.Create(0, 1, 0, 1));

        // offset and scale box.
        // note that the scaling here is scaling the whole space, not jut the box. I.e., the centre of the box is changing
        lbrt = (lbrt + offsetVec) * scaleVec;
        return Unsafe.As<Vector128<float>, Box2>(ref lbrt);
    }

    // Numeric draw data stays packed together. The sprite reference is used to render layers and shaders.
    private readonly record struct RenderSprite(
        EntityUid Uid, float SortTop, Vector2 WorldPos, Angle WorldRot, SpriteComponent Sprite);

    private struct SpriteData
    {
        public EntityUid Uid;
        public SpriteComponent Sprite;
        public TransformComponent Xform;
        public RenderSprite Render;
    }

    private readonly struct BatchData
    {
        public TransformSystem Sys { get; init; }
        public int TreeStartIndex { get; init; }
        public Angle ViewRotation { get; init; }
        public SpriteViewRotation? CachedViewRotation { get; init; }
        public bool ProjectSortTop { get; init; }
        public Vector2 ViewScale { get; init; }
        public Vector2 PreScaleViewOffset { get; init; }
        public Vector2 ViewPosition { get; init; }
        public EntityUid TreeOwner { get; init; }
        public Vector2 TreePos { get; init; }
        public Angle TreeRot { get; init; }
        public float Sin { get; init; }
        public float Cos { get;  init; }
    }

    internal readonly struct SpriteSortItem : IComparable<SpriteSortItem>
    {
        public readonly int Index;
        private readonly int _drawDepth;
        private readonly uint _renderOrder;
        private readonly float _ySort;
        private readonly EntityUid _uid;

        public SpriteSortItem(int index, int drawDepth, uint renderOrder, float ySort, EntityUid uid)
        {
            Index = index;
            _drawDepth = drawDepth;
            _renderOrder = renderOrder;
            _ySort = ySort;
            _uid = uid;
        }

        public int CompareTo(SpriteSortItem other)
        {
            var cmp = _drawDepth.CompareTo(other._drawDepth);
            if (cmp != 0)
                return cmp;

            cmp = _renderOrder.CompareTo(other._renderOrder);

            if (cmp != 0)
                return cmp;

            // compare the top of the sprite's BB for y-sorting. Because screen coordinates are flipped, the "top" of the BB is actually the "bottom".
            cmp = _ySort.CompareTo(other._ySort);

            if (cmp != 0)
                return cmp;

            return _uid.CompareTo(other._uid);
        }
    }
}
