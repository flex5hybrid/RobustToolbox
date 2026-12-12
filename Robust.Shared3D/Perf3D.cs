using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace Robust.Shared3D;

/// <summary>Opt-in event trace. No file or background writer in ordinary game sessions.</summary>
public sealed class Perf3D : IDisposable
{
    private static Perf3D? _active;
    private readonly record struct Sample(long Start, long End, long Tick, long Frame,
        int Player, string Phase, long Value);
    private readonly Channel<Sample> _channel = Channel.CreateBounded<Sample>(
        new BoundedChannelOptions(65536) { SingleReader = true });
    private readonly Task _writer;
    private readonly long _origin = Stopwatch.GetTimestamp();
    private int _lost;
    private readonly string _role;
    private readonly bool _diagnosticGc = Environment.GetEnvironmentVariable("RT3D_GC_PROBE") == "1";

    public static Perf3D? Start(string role)
    {
        var path = Environment.GetEnvironmentVariable("RT3D_TRACE");
        if (string.IsNullOrWhiteSpace(path))
            return null;
        return _active = new Perf3D(role, path);
    }

    private Perf3D(string role, string directory)
    {
        Directory.CreateDirectory(directory);
        _role = role;
        File.WriteAllText(Path.Combine(directory, role + "-clock.json"),
            System.Text.Json.JsonSerializer.Serialize(new { origin = _origin, frequency = Stopwatch.Frequency }));
        var file = new StreamWriter(Path.Combine(directory, $"{role}.csv"), false,
            new System.Text.UTF8Encoding(false), 65536);
        _writer = Task.Run(async () =>
        {
            using (file)
            {
                file.WriteLine("run_id,process,player_id,tick,frame,phase,start_us,duration_us,bytes,value");
                var run = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
                var factor = 1e6 / Stopwatch.Frequency;
                var buffer = new char[512];
                await foreach (var e in _channel.Reader.ReadAllAsync())
                {
                    long? bytes = e.Phase.EndsWith("_bytes", StringComparison.Ordinal) ? e.Value : null;
                    if (buffer.AsSpan().TryWrite(CultureInfo.InvariantCulture,
                        $"{run},{role},{e.Player},{e.Tick},{e.Frame},{e.Phase},{(e.Start - _origin)*factor:F2},{(e.End - e.Start)*factor:F2},{bytes},{e.Value}", out var n))
                        file.WriteLine(buffer.AsSpan(0, n));
                    else
                        Interlocked.Increment(ref _lost);
                }
            }
        });
    }

    public static bool Enabled => _active != null;
    public static long Now => _active == null ? 0 : Stopwatch.GetTimestamp();

    public static void Mark(string phase, long start, long tick = 0, long frame = 0,
        int player = 0, long value = 0, long end = 0)
    {
        var active = _active;
        if (active == null)
            return;
        var last = end == 0 ? Stopwatch.GetTimestamp() : end;
        if (!active._channel.Writer.TryWrite(new Sample(start == 0 ? last : start, last, tick, frame, player, phase, value)))
            Interlocked.Increment(ref active._lost);
    }

    // Use this only across synchronous work on a single thread, never across an await.
    public static long ThreadBytes => Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;

    public static void Allocation(string phase, long start, long baseline)
    {
        if (Enabled)
            Mark(phase, start, value: ThreadBytes - baseline);
    }

    public static void Memory(long tick, int players)
    {
        if (!Enabled)
            return;
        // Forced collections are diagnostic only. Never use their timings for acceptance.
        if (_active?._diagnosticGc == true && _active._role == "server" && tick % 7200 == 0)
        {
            // Read the completed GC snapshot. GetTotalMemory can return a negative
            // estimate while other threads allocate, even after a forced collection.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            Mark("retained_bytes", 0, tick, value: info.HeapSizeBytes - info.FragmentedBytes);
        }
        Mark("cpu_us", 0, tick, value: (long)Environment.CpuUsage.TotalTime.TotalMicroseconds);
        Mark("allocated_bytes", 0, tick, value: GC.GetTotalAllocatedBytes());
        // Use the last completed collection for heap samples as well. The same
        // collection can span several samples. Omit the interval before the first GC.
        var lastGc = GC.GetGCMemoryInfo();
        if (lastGc.Index != 0)
        {
            Mark("heap_gc_index", 0, tick, value: lastGc.Index);
            Mark("heap_bytes", 0, tick, value: lastGc.HeapSizeBytes);
            Mark("heap_fragmented_bytes", 0, tick, value: lastGc.FragmentedBytes);
        }
        Mark("rss_bytes", 0, tick, value: Environment.WorkingSet);
        Mark("gc0", 0, tick, value: GC.CollectionCount(0));
        Mark("gc1", 0, tick, value: GC.CollectionCount(1));
        Mark("gc2", 0, tick, value: GC.CollectionCount(2));
        Mark("gc_pause_us", 0, tick, value: (long)GC.GetTotalPauseDuration().TotalMicroseconds);
        Mark("players", 0, tick, value: players);
    }

    public void Dispose()
    {
        using var process = Process.GetCurrentProcess();
        Mark("peak_rss_bytes", 0, value: process.PeakWorkingSet64);
        _active = null;
        _channel.Writer.TryComplete();
        _writer.GetAwaiter().GetResult();
        Console.WriteLine($"RT3D {_role} lost={_lost}");
    }
}
