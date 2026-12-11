using System;
using System.Buffers;
using BenchmarkDotNet.Attributes;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.GameObjects;

namespace Robust.Benchmarks.Graphics;

/// <summary>CPU cost of sorting and consuming one viewport's keys, excluding culling and GPU work.</summary>
[MemoryDiagnoser]
public class SpriteSubmissionOrderBenchmark
{
    [Params(20, 200, 2000, 10000)]
    public int Count { get; set; }

    private Clyde.SpriteSortItem[] _input = default!;
    private int[] _payload = default!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(217);
        _input = new Clyde.SpriteSortItem[Count];
        _payload = new int[Count];
        for (var i = 0; i < Count; i++)
        {
            _input[i] = new Clyde.SpriteSortItem(i, random.Next(-4, 5), (uint)random.Next(3), random.Next(-32, 33), new EntityUid(i + 1));
            _payload[i] = random.Next();
        }
    }

    [Benchmark(Baseline = true)]
    public int CopyIndices()
    {
        var keys = ArrayPool<Clyde.SpriteSortItem>.Shared.Rent(Count);
        var indices = ArrayPool<int>.Shared.Rent(Count);
        _input.CopyTo(keys, 0);
        Array.Sort(keys, 0, Count);
        for (var i = 0; i < Count; i++)
            indices[i] = keys[i].Index;
        ArrayPool<Clyde.SpriteSortItem>.Shared.Return(keys);

        var hash = 0;
        for (var i = 0; i < Count; i++)
            hash = unchecked(hash * 31 + _payload[indices[i]]);
        ArrayPool<int>.Shared.Return(indices);
        return hash;
    }

    [Benchmark]
    public int DirectKeys()
    {
        var keys = ArrayPool<Clyde.SpriteSortItem>.Shared.Rent(Count);
        _input.CopyTo(keys, 0);
        var ordered = keys.AsSpan(0, Count);
        ordered.Sort();
        var hash = 0;
        foreach (ref readonly var item in ordered)
            hash = unchecked(hash * 31 + _payload[item.Index]);
        ArrayPool<Clyde.SpriteSortItem>.Shared.Return(keys);
        return hash;
    }
}
