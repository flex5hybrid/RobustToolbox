using System;
using System.Collections.Generic;
using Robust.Shared.Profiling;

namespace Robust.Client.PerfLab;

/// <summary>
/// Aggregates the existing <see cref="ProfManager"/> log of every frame into a call tree
/// (node = parent path + name). This reuses all existing <c>_prof.Group</c>/<c>_prof.Value</c> zones of the engine
/// (game loop phases, entity systems, game state, Clyde render stages, lighting, UI...).
/// </summary>
/// <remarks>
/// Main-thread only. Cost is proportional to the number of profiler log entries in the frame, which is why it is only
/// used in "detailed" mode. No allocations in steady state (dictionaries only grow when new zones appear).
/// </remarks>
public sealed class ProfTreeAggregator
{
    public struct Node
    {
        public int Parent;
        public int StringId;
        public int Depth;
        public bool IsGroup;
        public double TotalSeconds;
        public long TotalAlloc;
        public long Count;
        public double MaxFrameSeconds;

        // Non-time values (Int32/Int64) are aggregated as sum/count.
        public long ValueSum;
        public long ValueCount;

        // Per-frame scratch.
        public double FrameSeconds;
        public int FrameStamp;
    }

    public struct SpikeEntry
    {
        public int Node;
        public float Ms;
    }

    private readonly Dictionary<long, int> _nodeLookup = new();
    private Node[] _nodes = new Node[256];
    private int _nodeCount = 1; // 0 = root
    private int[] _groupNames = new int[4096];
    private readonly int[] _stack = new int[256];
    private int[] _touched = new int[256];
    private int _touchedCount;
    private int _frameStamp;

    public int FramesAggregated { get; private set; }
    public int FramesOverwritten { get; private set; }

    public int NodeCount => _nodeCount;
    public ReadOnlySpan<Node> Nodes => _nodes.AsSpan(0, _nodeCount);

    /// <summary>Spike frames (index into frame buffer + list of node entries).</summary>
    public readonly List<(int FrameIndex, SpikeEntry[] Entries)> Spikes = new();

    public ProfTreeAggregator()
    {
        _nodes[0] = new Node { Parent = -1, StringId = -1, Depth = 0, IsGroup = true };
    }

    /// <summary>
    /// Aggregate the profiler log entries in [start, end) of the given frame.
    /// </summary>
    /// <returns>false if part of the frame was already overwritten in the ring buffer.</returns>
    public bool AggregateFrame(in ProfBuffer buffer, long start, long end)
    {
        if (buffer.LogBuffer == null || end <= start)
            return true;

        var len = end - start;
        if (len > buffer.LogBuffer.LongLength || len > int.MaxValue / 2)
        {
            FramesOverwritten++;
            return false;
        }

        var n = (int) len;
        if (_groupNames.Length < n)
            Array.Resize(ref _groupNames, Math.Max(n, _groupNames.Length * 2));

        // Pass 1: group names are only known at GroupEnd. Map GroupStart positions to their names.
        // Unmatched starts (group still open at frame end) must not inherit a stale name from a previous frame.
        Array.Fill(_groupNames, -1, 0, n);
        for (var i = 0; i < n; i++)
        {
            ref var log = ref buffer.Log(start + i);
            if (log.Type == ProfLogType.GroupEnd)
            {
                var rel = log.GroupEnd.StartIndex - start;
                if (rel >= 0 && rel < n)
                    _groupNames[rel] = log.GroupEnd.StringId;
            }
        }

        _frameStamp++;
        _touchedCount = 0;

        // Pass 2: walk with an explicit stack.
        var sp = 0;
        _stack[0] = 0;
        for (var i = 0; i < n; i++)
        {
            ref var log = ref buffer.Log(start + i);
            switch (log.Type)
            {
                case ProfLogType.GroupStart:
                {
                    var node = GetNode(_stack[sp], _groupNames[i], true);
                    if (sp < _stack.Length - 1)
                        _stack[++sp] = node;
                    break;
                }
                case ProfLogType.GroupEnd:
                {
                    if (sp == 0)
                        break; // Unbalanced (frame boundary). Ignore.
                    var node = _stack[sp--];
                    Accumulate(node, log.GroupEnd.Value);
                    break;
                }
                case ProfLogType.Value:
                {
                    var node = GetNode(_stack[sp], log.Value.StringId, false);
                    Accumulate(node, log.Value.Value);
                    break;
                }
            }
        }

        FramesAggregated++;
        return true;
    }

    /// <summary>
    /// Fold per-frame values into maxima. If <paramref name="keepSpike"/> is set, the frame breakdown is stored.
    /// </summary>
    public void EndFrame(int frameIndex, bool keepSpike)
    {
        SpikeEntry[]? entries = keepSpike ? new SpikeEntry[_touchedCount] : null;
        for (var i = 0; i < _touchedCount; i++)
        {
            ref var node = ref _nodes[_touched[i]];
            if (node.FrameSeconds > node.MaxFrameSeconds)
                node.MaxFrameSeconds = node.FrameSeconds;
            if (entries != null)
                entries[i] = new SpikeEntry { Node = _touched[i], Ms = (float) (node.FrameSeconds * 1000) };
        }

        if (entries != null)
            Spikes.Add((frameIndex, entries));
    }

    private void Accumulate(int nodeIdx, in ProfValue value)
    {
        ref var node = ref _nodes[nodeIdx];
        if (node.FrameStamp != _frameStamp)
        {
            node.FrameStamp = _frameStamp;
            node.FrameSeconds = 0;
            if (_touchedCount == _touched.Length)
                Array.Resize(ref _touched, _touched.Length * 2);
            _touched[_touchedCount++] = nodeIdx;
        }

        node.Count++;
        switch (value.Type)
        {
            case ProfValueType.TimeAllocSample:
                node.TotalSeconds += value.TimeAllocSample.Time;
                node.FrameSeconds += value.TimeAllocSample.Time;
                node.TotalAlloc += value.TimeAllocSample.Alloc;
                break;
            case ProfValueType.Int32:
                node.ValueSum += value.Int32;
                node.ValueCount++;
                break;
            case ProfValueType.Int64:
                node.ValueSum += value.Int64;
                node.ValueCount++;
                break;
        }
    }

    private int GetNode(int parent, int stringId, bool isGroup)
    {
        var key = ((long) parent << 32) | (uint) stringId;
        if (_nodeLookup.TryGetValue(key, out var idx))
            return idx;

        if (_nodeCount == _nodes.Length)
            Array.Resize(ref _nodes, _nodes.Length * 2);

        idx = _nodeCount++;
        _nodes[idx] = new Node
        {
            Parent = parent,
            StringId = stringId,
            Depth = _nodes[parent].Depth + 1,
            IsGroup = isGroup,
        };
        _nodeLookup.Add(key, idx);
        return idx;
    }
}
