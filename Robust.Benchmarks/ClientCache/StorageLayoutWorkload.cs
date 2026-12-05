using System;
using System.Collections.Generic;

namespace Robust.Benchmarks.ClientCache;

/// <summary>
/// Benchmarks the same two-component query over alternative storage layouts.
/// IDs occur in runs with gaps, and half of the position rows have a render layer.
/// </summary>
internal sealed class StorageLayoutWorkload
{
    private const int PageSize = 256;
    private const int BlockSize = 64;
    private readonly Dictionary<int, PositionBox> _positionObjects;
    private readonly Dictionary<int, LayerBox> _layerObjects;
    private readonly Position[] _positions;
    private readonly int[] _ids;
    private readonly int[] _layers;
    private readonly int[] _sparse;
    private readonly int[]?[] _pages;
    private readonly DenseRow[] _rows;
    private readonly Position[] _archetypePositions;
    private readonly int[] _archetypeLayers;
    private readonly int[] _blocked;
    private readonly long _expected;

    public StorageLayoutWorkload(int count)
    {
        _positionObjects = new(count);
        _layerObjects = new((count + 1) / 2);
        _positions = new Position[count];
        _ids = new int[count];
        _layers = new int[count];
        _sparse = new int[Id(count - 1) + 1];
        _pages = new int[_sparse.Length / PageSize + 1][];
        _rows = new DenseRow[count];
        _archetypePositions = new Position[(count + 1) / 2];
        _archetypeLayers = new int[_archetypePositions.Length];
        _blocked = new int[((count + BlockSize - 1) / BlockSize) * BlockSize * 3];
        var present = 0;
        var permutation = new int[count];
        for (var i = 0; i < count; i++)
            permutation[i] = i;
        new Random(9304).Shuffle(permutation.AsSpan());

        for (var row = 0; row < count; row++)
        {
            var index = permutation[row];
            var id = Id(index);
            var position = new Position(index % 97, index / 97);
            var layer = (index & 1) == 0 ? index % 19 : -1;

            _ids[row] = id;
            _positions[row] = position;
            _layers[row] = layer;
            _rows[row] = new(position, layer);
            _positionObjects.Add(id, new(position));
            var block = row / BlockSize * BlockSize * 3;
            var lane = row % BlockSize;
            _blocked[block + lane] = position.X;
            _blocked[block + BlockSize + lane] = position.Y;
            _blocked[block + 2 * BlockSize + lane] = layer;
            if (layer < 0)
                continue;

            _layerObjects.Add(id, new(layer));
            _archetypePositions[present] = position;
            _archetypeLayers[present] = layer;
            var sparseRow = ++present;
            _sparse[id] = sparseRow;
            var page = _pages[id / PageSize] ??= new int[PageSize];
            page[id % PageSize] = sparseRow;
            _expected += Contribution(position.X, position.Y, layer);
        }
    }

    private static int Id(int index) => 1 + index / 64 * 1024 + index % 64;

    public Func<int, (long Work, long Checksum)> GetStep(string layout)
    {
        Func<long> query = layout switch
        {
            "storage-dictionary" => DictionaryQuery,
            "storage-sparse" => SparseQuery,
            "storage-paged" => PagedQuery,
            "storage-dense" => DenseQuery,
            "storage-soa" => SoaQuery,
            "storage-aosoa" => BlockedQuery,
            "storage-archetype" => ArchetypeQuery,
            _ => throw new ArgumentOutOfRangeException(nameof(layout)),
        };

        if (query() != _expected)
            throw new InvalidOperationException("The storage variant returned different query data.");

        return _ => (_positions.Length, query());
    }

    private long DictionaryQuery()
    {
        long sum = 0;
        foreach (var (id, position) in _positionObjects)
        {
            if (_layerObjects.TryGetValue(id, out var layer))
                sum += Contribution(position.Value.X, position.Value.Y, layer.Value);
        }

        return sum;
    }

    private long SparseQuery()
    {
        long sum = 0;
        for (var row = 0; row < _ids.Length; row++)
        {
            var denseIndex = _sparse[_ids[row]];
            if (denseIndex != 0)
                sum += Contribution(_positions[row].X, _positions[row].Y, _archetypeLayers[denseIndex - 1]);
        }

        return sum;
    }

    private long PagedQuery()
    {
        long sum = 0;
        for (var row = 0; row < _ids.Length; row++)
        {
            var id = _ids[row];
            var page = _pages[id / PageSize];
            var denseIndex = page?[id % PageSize] ?? 0;
            if (denseIndex != 0)
                sum += Contribution(_positions[row].X, _positions[row].Y, _archetypeLayers[denseIndex - 1]);
        }

        return sum;
    }

    private long DenseQuery()
    {
        long sum = 0;
        foreach (var row in _rows)
        {
            if (row.Layer >= 0)
                sum += Contribution(row.Position.X, row.Position.Y, row.Layer);
        }

        return sum;
    }

    private long SoaQuery()
    {
        long sum = 0;
        for (var row = 0; row < _layers.Length; row++)
        {
            var layer = _layers[row];
            if (layer >= 0)
                sum += Contribution(_positions[row].X, _positions[row].Y, layer);
        }

        return sum;
    }

    private long BlockedQuery()
    {
        long sum = 0;
        for (var first = 0; first < _positions.Length; first += BlockSize)
        {
            var block = first * 3;
            var count = Math.Min(BlockSize, _positions.Length - first);
            for (var lane = 0; lane < count; lane++)
            {
                var layer = _blocked[block + 2 * BlockSize + lane];
                if (layer >= 0)
                    sum += Contribution(_blocked[block + lane], _blocked[block + BlockSize + lane], layer);
            }
        }

        return sum;
    }

    private long ArchetypeQuery()
    {
        long sum = 0;
        for (var row = 0; row < _archetypeLayers.Length; row++)
            sum += Contribution(_archetypePositions[row].X, _archetypePositions[row].Y, _archetypeLayers[row]);
        return sum;
    }

    private static long Contribution(int x, int y, int layer) => x + 3L * y + 11L * layer;

    private readonly record struct Position(int X, int Y);
    private readonly record struct DenseRow(Position Position, int Layer);
    private sealed record PositionBox(Position Value);
    private sealed record LayerBox(int Value);
}
