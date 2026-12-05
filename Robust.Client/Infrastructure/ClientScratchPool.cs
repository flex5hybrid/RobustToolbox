using System;

namespace Robust.Client.Infrastructure;

internal interface IClientScratch
{
    // Releases live references and returns the remaining capacity in bytes.
    long Reset();
}

/// <summary>Owner-thread pool for work scopes which can nest. Budgets govern retained capacity.</summary>
internal sealed class ClientScratchPool<T> where T : class, IClientScratch, new()
{
    private readonly (T Scratch, long Bytes)[] _spare;
    private readonly long _budget;
    private int _count;
    private int _active;

    public long RetainedBytes { get; private set; }
    public long DiscardedScopes { get; private set; }
    public int HighWaterScopes { get; private set; }

    public ClientScratchPool(int scopes, long bytes)
    {
        _spare = new (T, long)[scopes];
        _budget = bytes;
    }

    public T Rent()
    {
        HighWaterScopes = Math.Max(HighWaterScopes, ++_active);
        if (_count == 0)
            return new T();

        var (scratch, bytes) = _spare[--_count];
        _spare[_count] = default;
        RetainedBytes -= bytes;
        return scratch;
    }

    public void Return(T scratch)
    {
        _active--;
        var bytes = scratch.Reset();
        if (_count == _spare.Length || bytes > _budget - RetainedBytes)
        {
            DiscardedScopes++;
            return;
        }

        _spare[_count++] = (scratch, bytes);
        RetainedBytes += bytes;
    }
}
