using System;

namespace Robust.Client.Infrastructure;

/// <summary>Plans independent numeric ranges. Small scenes stay on the owning thread.</summary>
internal readonly record struct ClientRangePlan(int Count, int Ranges, int Workers)
{
    public static ClientRangePlan Create(int count, int workers, int minGrain)
    {
        workers = Math.Clamp(workers, 1, Environment.ProcessorCount);
        var ranges = workers <= 1 ? 1 : Math.Clamp(count / minGrain, 1, 2 * workers);
        return new ClientRangePlan(count, ranges, workers);
    }

    public (int Offset, int Size) GetRange(int index)
    {
        var size = Count / Ranges;
        var extra = Count % Ranges;
        return (index * size + Math.Min(index, extra), size + (index < extra ? 1 : 0));
    }
}
