using BenchmarkDotNet.Attributes;
using Robust.Shared.GameObjects;

namespace Robust.Benchmarks.EntityManager;

[MemoryDiagnoser]
public class ArchetypeConstructionBenchmark
{
    private readonly ulong[] _mask = [0xFF, 0x15, 0, 0, 1];

    [Benchmark]
    public object CreateArchetype() => new Archetype(_mask);

    [Benchmark]
    public ulong[] RemoveHighestComponent() => Archetype.WithBit(_mask, new CompIdx(256), false);
}
