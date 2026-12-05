using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Robust.Shared.Analyzers;
using Robust.Shared.GameObjects;
using Robust.Shared.SimulationEnhanced;

namespace Robust.Benchmarks.SimBench;

/// <summary>
/// Cost of event-type keyed lookups (the per-entity event table and the frozen subscription tables) with the default
/// Type hash versus <see cref="TypeHandleComparer"/>.
/// </summary>
[Virtual, MemoryDiagnoser]
public class TypeKeyBenchmark
{
    private Type[] _keys = default!;
    private Dictionary<Type, int> _dictDefault = default!;
    private Dictionary<Type, int> _dictHandle = default!;
    private FrozenDictionary<Type, int> _frozenDefault = default!;
    private FrozenDictionary<Type, int> _frozenHandle = default!;

    [GlobalSetup]
    public void Setup()
    {
        _keys = typeof(EntityUid).Assembly.GetTypes().Where(t => t.IsValueType && t.Name.EndsWith("Event")).Take(48).ToArray();
        _dictDefault = _keys.Select((k, i) => (k, i)).ToDictionary(p => p.k, p => p.i);
        _dictHandle = new Dictionary<Type, int>(_dictDefault, TypeHandleComparer.Instance);
        _frozenDefault = _dictDefault.ToFrozenDictionary();
        _frozenHandle = _dictDefault.ToFrozenDictionary(TypeHandleComparer.Instance);
    }

    [Benchmark(Baseline = true)]
    public int DictionaryDefault()
    {
        var s = 0;
        foreach (var k in _keys) s += _dictDefault[k];
        return s;
    }

    [Benchmark]
    public int DictionaryTypeHandle()
    {
        var s = 0;
        foreach (var k in _keys) s += _dictHandle[k];
        return s;
    }

    [Benchmark]
    public int FrozenDefault()
    {
        var s = 0;
        foreach (var k in _keys) s += _frozenDefault[k];
        return s;
    }

    [Benchmark]
    public int FrozenTypeHandle()
    {
        var s = 0;
        foreach (var k in _keys) s += _frozenHandle[k];
        return s;
    }
}
