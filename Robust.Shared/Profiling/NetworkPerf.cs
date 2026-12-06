using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Robust.Shared.Profiling;

/// <summary>Opt-in, bounded recorder for the local PerfLab network matrix.</summary>
internal static class NetworkPerf
{
    private static readonly Recorder? Active = CreateRecorder();
    public static bool Enabled => Active != null;

    public static Scope Measure(string stage) => Active == null ? default : new Scope(stage);

    public static void Value(string metric, double value) =>
        Active?.Add(metric, value, -1, -1, Stopwatch.GetTimestamp());

    private static Recorder? CreateRecorder()
    {
        var path = Environment.GetEnvironmentVariable("RT_PERFLAB_NET_TRACE");
        return string.IsNullOrEmpty(path) ? null : new Recorder(path);
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly string? _stage;
        private readonly long _start;
        private readonly long _cpu;
        private readonly long _allocation;

        public Scope(string stage)
        {
            _stage = stage;
            _allocation = GC.GetAllocatedBytesForCurrentThread();
            _cpu = ThreadCpuNs();
            _start = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            if (_stage == null)
                return;

            var end = Stopwatch.GetTimestamp();
            var cpu = ThreadCpuNs();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - _allocation;
            Active!.Add(_stage, (end - _start) * (1e6 / Stopwatch.Frequency),
                _cpu < 0 || cpu < _cpu ? -1 : (cpu - _cpu) / 1000.0, bytes, end);
        }
    }

    private static long ThreadCpuNs()
    {
        if (OperatingSystem.IsLinux() && IntPtr.Size == 8 && clock_gettime(3, out var time) == 0)
            return time.Seconds * 1_000_000_000 + time.Nanoseconds;

        if (OperatingSystem.IsWindows() &&
            GetThreadTimes(new IntPtr(-2), out _, out _, out var kernel, out var user))
            return (kernel + user) * 100;

        return -1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libc")]
    private static extern int clock_gettime(int clock, out Timespec value);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited,
        out long kernel, out long user);

    private sealed class Recorder
    {
        private readonly Sample[] _samples = new Sample[262_144];
        private readonly StreamWriter _writer;
        private readonly Process _process = Process.GetCurrentProcess();
        private readonly Timer _timer;
        private readonly object _lock = new();
        private int _next;
        private int _written;
        private bool _closed;

        public Recorder(string path)
        {
            _writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            _writer.WriteLine(FormattableString.Invariant($"frequency,{Stopwatch.Frequency}"));
            _writer.WriteLine("tick,metric,value,cpu_us,allocated_bytes");
            _writer.Flush();
            _timer = new Timer(_ => Flush(false), null, 250, 250);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(true);
        }

        public void Add(string metric, double value, double cpu, long bytes, long tick)
        {
            if (Volatile.Read(ref _next) > _samples.Length)
                return;

            var index = Interlocked.Increment(ref _next) - 1;
            if (index >= _samples.Length)
                return;

            ref var sample = ref _samples[index];
            sample.Tick = tick;
            sample.Value = value;
            sample.Cpu = cpu;
            sample.Bytes = bytes;
            Volatile.Write(ref sample.Metric, metric);
        }

        private void Flush(bool close)
        {
            lock (_lock)
            {
                if (_closed)
                    return;

                try
                {
                    var limit = Math.Min(Volatile.Read(ref _next), _samples.Length);
                    while (_written < limit)
                    {
                        ref var sample = ref _samples[_written];
                        var metric = Volatile.Read(ref sample.Metric);
                        if (metric == null)
                            break;

                        Write(sample.Tick, metric, sample.Value, sample.Cpu, sample.Bytes);
                        _written++;
                    }

                    var tick = Stopwatch.GetTimestamp();
                    Write(tick, "trace_heartbeat", _written, -1, -1);
                    if (Volatile.Read(ref _next) > _samples.Length)
                        Write(tick, "trace_overflow", 1, -1, -1);

                    Write(tick, "process_cpu_total_ms", _process.TotalProcessorTime.TotalMilliseconds, -1, -1);
                    Write(tick, "gc_pause_total_ms", GC.GetTotalPauseDuration().TotalMilliseconds, -1, -1);
                    Write(tick, "gc_gen0_total", GC.CollectionCount(0), -1, -1);
                    Write(tick, "gc_gen1_total", GC.CollectionCount(1), -1, -1);
                    Write(tick, "gc_gen2_total", GC.CollectionCount(2), -1, -1);
                    _writer.Flush();

                    if (!close)
                        return;
                }
                catch (IOException e)
                {
                    System.Console.Error.WriteLine($"PerfLab network trace: {e.Message}");
                }

                _closed = true;
                _timer.Dispose();
                _writer.Dispose();
                _process.Dispose();
            }
        }

        private void Write(long tick, string metric, double value, double cpu, long bytes) =>
            _writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{tick},{metric},{value:R},{cpu:R},{bytes}"));

        private struct Sample
        {
            public string? Metric;
            public long Tick;
            public double Value;
            public double Cpu;
            public long Bytes;
        }
    }
}
