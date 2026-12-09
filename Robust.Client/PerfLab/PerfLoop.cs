using System;
using System.Runtime.InteropServices;

namespace Robust.Client.PerfLab;

/// <summary>
/// Stopwatch timestamps of one game loop iteration, taken by <see cref="ClientPerfLab"/> from the loop's events.
/// </summary>
/// <remarks>
/// Phases: [FrameStart, InputEnd) input, [InputEnd, TicksEnd) simulation ticks, [TicksEnd, UpdateEnd) frame update,
/// [UpdateEnd, RenderEnd) render (incl. buffer swap). The interval from RenderEnd to the next FrameStart is
/// GameLoop bookkeeping (GC overview, profiler frame end), sleep / FPS limiter and the instrumentation tail.
/// </remarks>
public struct PerfLoopTimestamps
{
    public long FrameStart;
    public long InputEnd;
    public long TicksEnd;
    public long UpdateEnd;
    public long RenderEnd;
    public int TickCount;
}

/// <summary>
/// Turns <see cref="Robust.Shared.Timing.IGameLoop"/> events into per-iteration phase timestamps without modifying the
/// loop. <c>*Begin</c> handlers must be subscribed before the engine's own loop handlers, <c>*End</c> handlers after.
/// </summary>
/// <remarks>
/// If an engine handler throws (EXCEPTION_TOLERANCE), the handlers subscribed after it in that event do not run.
/// The iteration is then completed by the next one's <see cref="InputBegin"/> (or by <see cref="RenderEnd"/>), so
/// that frame times stay start-to-start; a boundary that was not observed is set to the next observed one, which
/// attributes the unobserved time to the phase that failed.
/// </remarks>
internal sealed class PerfLoopPhaseTracker
{
    public delegate void FrameCallback(ref PerfLoopTimestamps ts);

    private readonly FrameCallback _onFrame;
    private readonly Action? _beforeFrameStart;
    private readonly Func<long> _clock;
    private PerfLoopTimestamps _ts;
    private int _ticks;
    private bool _open;

    public PerfLoopPhaseTracker(FrameCallback onFrame, Action? beforeFrameStart = null, Func<long>? clock = null)
    {
        _onFrame = onFrame;
        _beforeFrameStart = beforeFrameStart;
        _clock = clock ?? System.Diagnostics.Stopwatch.GetTimestamp;
    }

    public void InputBegin()
    {
        if (_open)
            Complete(_clock());

        // Work that belongs to no phase (e.g. deferred profile aggregation) happens before the frame starts.
        _beforeFrameStart?.Invoke();

        _ts = default;
        _ticks = 0;
        _ts.FrameStart = _clock();
        _open = true;
    }

    public void InputEnd() => _ts.InputEnd = _clock();

    public void TickBegin() => _ticks++;

    public void UpdateBegin() => _ts.TicksEnd = _clock();

    public void RenderBegin() => _ts.UpdateEnd = _clock();

    public void RenderEnd()
    {
        var now = _clock();
        if (_open)
            Complete(now);
    }

    private void Complete(long renderEnd)
    {
        _ts.RenderEnd = renderEnd;
        if (_ts.UpdateEnd == 0) _ts.UpdateEnd = _ts.RenderEnd;
        if (_ts.TicksEnd == 0) _ts.TicksEnd = _ts.UpdateEnd;
        if (_ts.InputEnd == 0) _ts.InputEnd = _ts.TicksEnd;
        _ts.TickCount = _ticks;
        _open = false;
        _onFrame(ref _ts);
    }
}

/// <summary>
/// One recorded frame. All durations are microseconds. -1 means "not measured".
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PerfFrame
{
    /// <summary>Frame start, Stopwatch ticks.</summary>
    public long StartTicks;

    /// <summary>Start-to-next-start interval. This is "frame time" (FPS = 1e6 / FrameUs).</summary>
    public int FrameUs;

    /// <summary>CPU work of the main loop (FrameStart → RenderEnd), excludes sleep/limiter.</summary>
    public int WorkUs;

    public int InputUs;
    public int TicksUs;
    public int UpdateUs;
    public int RenderUs;

    /// <summary>GPU time of the frame (GL_TIME_ELAPSED), filled asynchronously a few frames later. -1 if N/A.</summary>
    public int GpuUs;

    /// <summary>Cost of the instrumentation itself in this frame (observer callback self-time).</summary>
    public int InstrUs;

    public short TickCount;
    public byte Phase;

    /// <summary>Overhead A/B variant: 0 = configured mode, 1 = minimal ("frames") mode. Always 0 without A/B.</summary>
    public byte Variant;
    public byte Gc0;
    public byte Gc1;
    public byte Gc2;

    public int GlDrawCalls;
    public int ClydeDrawCalls;
    public int Batches;
    public int Vertices;
    public int TextureSwitches;
    public int ShaderSwitches;
    public int Lights;
    public int ShadowLights;
    public int Occluders;
    public int Sprites;

    /// <summary>Bytes allocated by the main thread during the frame (precise, GC.GetAllocatedBytesForCurrentThread).</summary>
    public long AllocBytes;

    /// <summary>
    /// Bytes allocated by the whole process during the frame (GC.GetTotalAllocatedBytes(false); granularity is one
    /// allocation context, ~8 KB per thread). Worker allocations ≈ AllocTotalBytes - AllocBytes.
    /// </summary>
    public long AllocTotalBytes;

    /// <summary>Total pause time of the GCs that completed during the frame (GC.GetTotalPauseDuration delta), µs.</summary>
    public int GcPauseUs;

    /// <summary>Time the JIT spent compiling methods on the main thread during the frame (JitInfo), µs.</summary>
    public int JitUs;

    /// <summary>Methods compiled on the main thread during the frame (tier-0, OSR, or full JIT).</summary>
    public int JitMethods;

    public int Entities;
}

public static class PerfPhase
{
    public const byte Warmup = 0;
    public const byte Measure = 1;

    /// <summary>After measurement: lets asynchronous GPU results arrive and visual captures happen. Never analysed.</summary>
    public const byte Cooldown = 2;
}
