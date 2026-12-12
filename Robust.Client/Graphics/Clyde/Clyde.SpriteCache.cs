using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.Client.Graphics.Clyde;

internal partial class Clyde
{
    private SpriteProjectionCache? _spriteProjectionCache;

    private sealed class SpriteProjectionCache
    {
        public const int RowBudget = 16384;
        private const int ChunkBudget = 8;

        private readonly Dictionary<EntityUid, Chunk> _chunks = new();
        private (long Viewport, MapId Map)? _view;
        private int _allocatedRows;

        public long ReusedRows { get; private set; }
        public long ProjectedRows { get; private set; }

        public sealed class Chunk(int length)
        {
            public readonly SpriteProjectionInput[] Inputs = new SpriteProjectionInput[length];
            public readonly CachedGeometry[] Geometry = new CachedGeometry[length];
            public SpriteProjectionKey Key;
            public int Count;
        }

        public void SelectView((long Viewport, MapId Map)? view)
        {
            if (_view == view)
                return;

            _view = view;
            _chunks.Clear();
            _allocatedRows = 0;
        }

        public Chunk? GetChunk(EntityUid tree, int count)
        {
            if (count <= 0 || count > RowBudget)
                return null;

            if (_chunks.TryGetValue(tree, out var existing))
            {
                if (existing.Inputs.Length >= count)
                    return existing;

                _allocatedRows -= existing.Inputs.Length;
                _chunks.Remove(tree);
            }

            if (_chunks.Count >= ChunkBudget || count > RowBudget - _allocatedRows)
                return null;

            var chunk = new Chunk(count);
            _chunks.Add(tree, chunk);
            _allocatedRows += count;
            return chunk;
        }

        public void Record(int reused, int projected)
        {
            ReusedRows += reused;
            ProjectedRows += projected;
        }
    }

    private readonly record struct CachedGeometry(Vector2 Position, Angle Rotation, float SortTop);

    private readonly record struct SpriteProjectionKey(
        Angle ViewRotation, Angle TreeRotation, Vector2 ViewScale, Vector2 ViewPosition, Vector2 ViewOffset,
        Vector2 TreePosition, float Sin, float Cos, EntityUid Tree, int Options)
    {
        public static SpriteProjectionKey From(in BatchData batch)
        {
            var options = (batch.ProjectSortTop ? 1 : 0) | (batch.CachedViewRotation.HasValue ? 2 : 0);
            return new(batch.ViewRotation, batch.TreeRot, batch.ViewScale, batch.ViewPosition, batch.PreScaleViewOffset,
                batch.TreePos, batch.Sin, batch.Cos, batch.TreeOwner, options);
        }
    }

    // Bit comparison preserves signed zero and all nonfinite bit patterns. Padding can only cause a miss.
    internal static bool SameSpriteNumericInput<T>(in T left, in T right) where T : unmanaged
    {
        var a = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in left, 1));
        var b = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in right, 1));
        return a.SequenceEqual(b);
    }

    private bool PreparePersistentSpriteChunk(in BatchData batch, int start, int count, int mode)
    {
        if (!_spriteFrame.UseProjectionCache || _spriteProjectionCache == null)
            return false;

        var chunk = _spriteProjectionCache.GetChunk(batch.TreeOwner, count);
        if (chunk == null)
            return false;

        var key = SpriteProjectionKey.From(batch);
        var match = SameSpriteNumericInput(key, chunk.Key);
        var inputs = CollectionsMarshal.AsSpan(_spriteFrame.Inputs);
        var candidates = CollectionsMarshal.AsSpan(_spriteFrame.Candidates);
        var output = CollectionsMarshal.AsSpan(_spriteFrame.Draws).Slice(start, count);
        var dirty = _spriteFrame.DirtyRows;
        // Compare a contiguous region so the runtime can select a portable SIMD implementation.
        // Partial updates retain the per-row path and its exact invalidation rules.
        if (_spriteFrame.BatchProjectionMatch && match && count == chunk.Count &&
            MemoryMarshal.AsBytes(inputs).SequenceEqual(MemoryMarshal.AsBytes(chunk.Inputs.AsSpan(0, count))))
        {
            for (var i = 0; i < count; i++)
            {
                var geometry = chunk.Geometry[i];
                output[i] = new(inputs[i].Uid, geometry.SortTop, geometry.Position, geometry.Rotation, candidates[i].Component);
            }
            _spriteProjectionCache.Record(count, 0);
            if (PerfCountersEnabled)
                PerfStats.SpriteProjectionsReused += count;
            return true;
        }

        for (var i = 0; i < count; i++)
        {
            ref readonly var input = ref inputs[i];
            if (match && i < chunk.Count && SameSpriteNumericInput(input, chunk.Inputs[i]))
            {
                var geometry = chunk.Geometry[i];
                output[i] = new(input.Uid, geometry.SortTop, geometry.Position, geometry.Rotation, candidates[i].Component);
            }
            else
            {
                dirty.Add(i);
            }
        }

        if (dirty.Count != 0)
        {
            _spriteFrame.ProjectDirtyRows = true;
            PrepareSpriteTree(start, dirty.Count, batch, mode);

            // Commit only once every projected row is complete.
            foreach (var index in dirty)
            {
                ref readonly var draw = ref output[index];
                chunk.Inputs[index] = inputs[index];
                chunk.Geometry[index] = new(draw.WorldPos, draw.WorldRot, draw.SortTop);
            }
        }

        chunk.Key = key;
        chunk.Count = count;
        _spriteProjectionCache.Record(count - dirty.Count, dirty.Count);
        if (PerfCountersEnabled)
        {
            PerfStats.SpriteProjectionsReused += count - dirty.Count;
            PerfStats.SpriteProjectionsUpdated += dirty.Count;
        }
        dirty.Clear();
        _spriteFrame.ProjectDirtyRows = false;
        return true;
    }
}
