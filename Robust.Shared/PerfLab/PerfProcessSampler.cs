using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Robust.Shared.PerfLab;

/// <summary>
/// One process-level sample (taken on a background thread at a fixed interval).
/// </summary>
public struct PerfProcessSample
{
    public double TimeSeconds;          // since recording start
    public byte Phase;
    public long WorkingSet;
    public long PrivateBytes;
    public long ManagedHeapBytes;       // GCMemoryInfo.HeapSizeBytes
    public long ManagedCommittedBytes;  // GCMemoryInfo.TotalCommittedBytes
    public long TotalAllocatedBytes;    // GC.GetTotalAllocatedBytes(false), cumulative
    public double GcPauseTotalMs;       // GC.GetTotalPauseDuration, cumulative
    public int Gc0;                     // cumulative collection counts
    public int Gc1;
    public int Gc2;
    public double CpuTotalMs;           // process total processor time, cumulative
    public double CpuMainThreadMs;      // cumulative, -1 if unknown
    public int ThreadCount;
    public int LogicalCores;

    // Main-thread-provided values (written by the main thread through Publish*).
    public long NetBytesReceived;       // cumulative, -1 if N/A
    public long NetBytesSent;
    public long NetPacketsReceived;
    public long NetPacketsSent;
    public int RttMs;                   // -1 if N/A
    public int Entities;
}

/// <summary>Top threads by CPU in an interval.</summary>
public struct PerfThreadSample
{
    public int SampleIndex;
    public int OsThreadId;
    public double CpuMs; // CPU time used in the interval
    public bool IsMain;
}

/// <summary>
/// Background sampler of process-level metrics. Never touches game state; main-thread-only values are published
/// to it through volatile fields by the owner.
/// </summary>
public sealed class PerfProcessSampler : IDisposable
{
    public const int TopThreads = 8;

    private readonly PerfProcessSample[] _samples;
    private readonly PerfThreadSample[] _threads;
    private int _count;
    private int _threadCount;
    private readonly int _intervalMs;
    private readonly bool _sampleThreads;
    private readonly long _startTicks;
    private Thread? _thread;
    private volatile bool _stop;

    private readonly int _mainOsThreadId;

    // Published by the main thread.
    private long _netRx = -1, _netTx = -1, _netPrx = -1, _netPtx = -1;
    private int _rtt = -1, _entities = -1;
    private volatile byte _phase;

    private System.Collections.Generic.Dictionary<int, TimeSpan> _lastThreadCpu = new();

    public PerfProcessSampler(int capacity, int intervalMs, bool sampleThreads, int mainOsThreadId, long startTicks)
    {
        _samples = new PerfProcessSample[capacity];
        _threads = new PerfThreadSample[capacity * TopThreads];
        _intervalMs = Math.Max(50, intervalMs);
        _sampleThreads = sampleThreads;
        _mainOsThreadId = mainOsThreadId;
        _startTicks = startTicks;
    }

    public ReadOnlySpan<PerfProcessSample> Samples => _samples.AsSpan(0, Volatile.Read(ref _count));
    public ReadOnlySpan<PerfThreadSample> Threads => _threads.AsSpan(0, Volatile.Read(ref _threadCount));
    public bool Overflowed { get; private set; }
    public int IntervalMs => _intervalMs;

    public byte Phase { set => _phase = value; }

    public void PublishNet(long rx, long tx, long prx, long ptx, int rttMs)
    {
        Interlocked.Exchange(ref _netRx, rx);
        Interlocked.Exchange(ref _netTx, tx);
        Interlocked.Exchange(ref _netPrx, prx);
        Interlocked.Exchange(ref _netPtx, ptx);
        Volatile.Write(ref _rtt, rttMs);
    }

    public void PublishEntities(int count) => Volatile.Write(ref _entities, count);

    public void Start()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "PerfLab sampler",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Run()
    {
        using var proc = Process.GetCurrentProcess();
        var next = Stopwatch.GetTimestamp();
        var intervalTicks = Stopwatch.Frequency * _intervalMs / 1000;
        while (!_stop)
        {
            TakeSample(proc);
            next += intervalTicks;
            var sleepMs = (int) ((next - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
            if (sleepMs > 0)
                Thread.Sleep(sleepMs);
            else
                next = Stopwatch.GetTimestamp(); // fell behind, don't burst
        }
    }

    private void TakeSample(Process proc)
    {
        if (_count >= _samples.Length)
        {
            Overflowed = true;
            return;
        }

        proc.Refresh();
        var gcInfo = GC.GetGCMemoryInfo();
        var s = new PerfProcessSample
        {
            TimeSeconds = (Stopwatch.GetTimestamp() - _startTicks) / (double) Stopwatch.Frequency,
            Phase = _phase,
            WorkingSet = proc.WorkingSet64,
            PrivateBytes = proc.PrivateMemorySize64,
            ManagedHeapBytes = gcInfo.HeapSizeBytes,
            ManagedCommittedBytes = gcInfo.TotalCommittedBytes,
            TotalAllocatedBytes = GC.GetTotalAllocatedBytes(false),
            GcPauseTotalMs = GC.GetTotalPauseDuration().TotalMilliseconds,
            Gc0 = GC.CollectionCount(0),
            Gc1 = GC.CollectionCount(1),
            Gc2 = GC.CollectionCount(2),
            CpuTotalMs = proc.TotalProcessorTime.TotalMilliseconds,
            CpuMainThreadMs = -1,
            LogicalCores = Environment.ProcessorCount,
            NetBytesReceived = Interlocked.Read(ref _netRx),
            NetBytesSent = Interlocked.Read(ref _netTx),
            NetPacketsReceived = Interlocked.Read(ref _netPrx),
            NetPacketsSent = Interlocked.Read(ref _netPtx),
            RttMs = Volatile.Read(ref _rtt),
            Entities = Volatile.Read(ref _entities),
        };

        try
        {
            var threads = proc.Threads;
            s.ThreadCount = threads.Count;
            if (_sampleThreads)
                SampleThreads(threads, ref s);
        }
        catch (Exception)
        {
            // Threads can exit while enumerating. Sample stays valid without thread data.
        }

        _samples[_count] = s;
        Volatile.Write(ref _count, _count + 1);
    }

    private void SampleThreads(ProcessThreadCollection threads, ref PerfProcessSample s)
    {
        Span<PerfThreadSample> top = stackalloc PerfThreadSample[TopThreads];
        var topCount = 0;
        var current = new System.Collections.Generic.Dictionary<int, TimeSpan>(threads.Count);

        foreach (ProcessThread t in threads)
        {
            TimeSpan cpu;
            try
            {
                cpu = t.TotalProcessorTime;
            }
            catch (Exception)
            {
                continue;
            }

            current[t.Id] = cpu;
            if (t.Id == _mainOsThreadId)
                s.CpuMainThreadMs = cpu.TotalMilliseconds;

            if (!_lastThreadCpu.TryGetValue(t.Id, out var last))
                continue; // first time seen: no interval yet

            var delta = (cpu - last).TotalMilliseconds;
            var entry = new PerfThreadSample
            {
                SampleIndex = _count, OsThreadId = t.Id, CpuMs = delta, IsMain = t.Id == _mainOsThreadId
            };

            // Insertion into a small sorted top-N.
            if (topCount < TopThreads)
            {
                top[topCount++] = entry;
            }
            else if (delta > top[topCount - 1].CpuMs)
            {
                top[topCount - 1] = entry;
            }
            else
            {
                continue;
            }

            for (var i = topCount - 1; i > 0 && top[i].CpuMs > top[i - 1].CpuMs; i--)
                (top[i], top[i - 1]) = (top[i - 1], top[i]);
        }

        _lastThreadCpu = current;
        for (var i = 0; i < topCount; i++)
            _threads[_threadCount + i] = top[i];
        Volatile.Write(ref _threadCount, _threadCount + topCount);
    }

    /// <summary>OS id of the calling thread, -1 if unavailable.</summary>
    public static int CurrentOsThreadId()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return (int) GetCurrentThreadId();
            if (OperatingSystem.IsLinux())
                return gettid();
        }
        catch (Exception)
        {
            // ignored
        }

        return -1;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("libc", EntryPoint = "gettid")]
    private static extern int gettid();
}
