using System.Runtime.InteropServices;

namespace Robust.Shared.PerfLab;

/// <summary>
/// Stopwatch timestamps of one game loop iteration, filled by <see cref="Timing.GameLoop"/>.
/// </summary>
/// <remarks>
/// Phases: [FrameStart, InputEnd) input, [InputEnd, TicksEnd) simulation ticks, [TicksEnd, UpdateEnd) frame update,
/// [UpdateEnd, RenderEnd) render (incl. buffer swap and GC bookkeeping). The interval from RenderEnd to the next
/// FrameStart is sleep / FPS limiter / instrumentation tail.
/// </remarks>
public struct PerfLoopTimestamps
{
    public long FrameStart;
    public long InputEnd;
    public long TicksEnd;
    public long UpdateEnd;
    public long RenderEnd;
    public int TickCount;

    /// <summary>Absolute ProfManager log position of the frame start (used by detailed mode).</summary>
    public long ProfLogStart;
}

/// <summary>
/// Receives game loop frame timestamps. Called on the main thread right after the frame's work, before sleeping.
/// Implementations must not block and should not allocate.
/// </summary>
internal interface IPerfLoopObserver
{
    void OnFrameWorkDone(ref PerfLoopTimestamps ts);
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

    public int Entities;
}

public static class PerfPhase
{
    public const byte Warmup = 0;
    public const byte Measure = 1;

    /// <summary>After measurement: lets asynchronous GPU results arrive and visual captures happen. Never analysed.</summary>
    public const byte Cooldown = 2;
}
