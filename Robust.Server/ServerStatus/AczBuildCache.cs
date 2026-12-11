using System;
using System.Threading;
using System.Threading.Tasks;
using Manifest = Robust.Server.ServerStatus.StatusHost.AczManifestInfo;

namespace Robust.Server.ServerStatus;

internal sealed class AczBuildCache
{
    private sealed class Generation
    {
        public Manifest? Value;
        public bool Attempted;
    }

    private readonly SemaphoreSlim _writer = new(1, 1);
    private Generation _current = new();

    public Manifest? Prepared
    {
        get
        {
            var generation = Volatile.Read(ref _current);
            return Volatile.Read(ref generation.Value);
        }
    }

    public bool Invalidate()
    {
        var old = Interlocked.Exchange(ref _current, new Generation());
        return Volatile.Read(ref old.Attempted);
    }

    public async Task<Manifest?> GetAsync(Func<bool, Task<Manifest?>> build, bool background)
    {
        await _writer.WaitAsync();
        try
        {
            while (true)
            {
                var generation = Volatile.Read(ref _current);
                if (generation.Attempted)
                    return generation.Value;

                Volatile.Write(ref generation.Attempted, true);
                Manifest? value = null;
                try
                {
                    value = await build(background);
                    Volatile.Write(ref generation.Value, value);
                }
                finally
                {
                    if (background && value == null)
                        Volatile.Write(ref generation.Attempted, false);
                }

                // Invalidation can run on the game thread while files are being read.
                // A waiting download receives the replacement generation.
                if (ReferenceEquals(generation, Volatile.Read(ref _current)))
                    return value;
            }
        }
        finally
        {
            _writer.Release();
        }
    }
}
