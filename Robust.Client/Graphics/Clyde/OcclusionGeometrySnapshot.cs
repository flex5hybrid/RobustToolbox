using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Robust.Shared.Map;

namespace Robust.Client.Graphics.Clyde;

/// <summary>Ordered inputs to the source-independent geometry for Clyde's current spatial query.</summary>
internal sealed class OcclusionGeometrySnapshot
{
    private const int MaxEntries = 8192;
    private const int MaxVertices = 65536;
    private readonly List<Entry> _entries = new();
    private readonly List<Vector2> _vertices = new();
    private MapId _map;
    private int _limit;
    private bool _recording;
    private bool _valid;

    public bool CanMatch(MapId map, int limit) => _valid && _map == map && _limit == limit;
    public bool HasCount(int count) => count == _entries.Count;

    public void Begin(MapId map, int limit)
    {
        Invalidate();
        _map = map;
        _limit = limit;
        _recording = true;
    }

    public void Add(ReadOnlySpan<Vector2> polygon, Matrix3x2 world, byte sharedEdges, bool visible)
    {
        if (!_recording)
            return;

        if (_entries.Count >= MaxEntries || polygon.Length > MaxVertices - _vertices.Count)
        {
            Invalidate();
            return;
        }

        _entries.Add(new Entry(world, sharedEdges, visible, _vertices.Count, polygon.Length));
        foreach (var vertex in polygon)
            _vertices.Add(vertex);
    }

    public void Commit()
    {
        _valid = _recording;
        _recording = false;
    }

    public bool Matches(int index, ReadOnlySpan<Vector2> polygon, Matrix3x2 world, byte sharedEdges, bool visible)
    {
        if ((uint) index >= (uint) _entries.Count)
            return false;

        ref readonly var entry = ref CollectionsMarshal.AsSpan(_entries)[index];
        var expected = entry.World;
        return entry.SharedEdges == sharedEdges
               && entry.Visible == visible
               && entry.VertexCount == polygon.Length
               && MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref expected, 1))
                   .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref world, 1)))
               && MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_vertices).Slice(entry.VertexOffset, entry.VertexCount))
                   .SequenceEqual(MemoryMarshal.AsBytes(polygon));
    }

    public void Invalidate()
    {
        _valid = false;
        _recording = false;
        _entries.Clear();
        _vertices.Clear();
    }

    public void Release()
    {
        Invalidate();
        _entries.TrimExcess();
        _vertices.TrimExcess();
    }

    private readonly record struct Entry(Matrix3x2 World, byte SharedEdges, bool Visible, int VertexOffset, int VertexCount);
}
