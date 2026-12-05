using Robust.Shared;
using Robust.Shared.Configuration;

namespace Robust.Client.PerfLab;

/// <summary>
/// CVars of the RuCM Performance Lab instrumentation.
/// Client-only (registered from Robust.Client; the server never sees them). Everything is off by default: with
/// <c>perf.enabled=false</c> nothing is subscribed to the game loop, no timers or GPU queries run and nothing is
/// allocated; what remains are the flag checks of the Clyde stage probes.
/// </summary>
[CVarDefs]
public sealed class PerfCVars : CVars
{
    /// <summary>Master switch. When false nothing is recorded and no observer is attached to the game loop.</summary>
    public static readonly CVarDef<bool> Enabled = CVarDef.Create("perf.enabled", false, CVar.CLIENTONLY);

    /// <summary>
    /// Collection mode:
    /// <c>frames</c> – frame phase timestamps only (minimal mode, used as overhead reference);
    /// <c>basic</c> – frames + render counters + GPU timer + GC/alloc + 1 Hz process sampling;
    /// <c>detailed</c> – basic + ProfManager call tree aggregation (enables <c>prof.enabled</c>).
    /// </summary>
    public static readonly CVarDef<string> Mode = CVarDef.Create("perf.mode", "basic", CVar.CLIENTONLY);

    /// <summary>Directory results are written to. Empty means "&lt;user data&gt;/perflab" resolved on the OS disk.</summary>
    public static readonly CVarDef<string> OutputDir = CVarDef.Create("perf.output_dir", "", CVar.CLIENTONLY);

    /// <summary>Per-frame capacity of the preallocated frame buffer. If exceeded the run is flagged incomplete.</summary>
    public static readonly CVarDef<int> FrameCapacity = CVarDef.Create("perf.frame_capacity", 1 << 19, CVar.CLIENTONLY);

    /// <summary>Process/GC/network sampling interval in milliseconds (background thread).</summary>
    public static readonly CVarDef<int> SampleIntervalMs = CVarDef.Create("perf.sample_interval_ms", 1000, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> CountersClyde = CVarDef.Create("perf.counters.clyde", true, CVar.CLIENTONLY);
    public static readonly CVarDef<bool> CountersGpu = CVarDef.Create("perf.counters.gpu", true, CVar.CLIENTONLY);
    public static readonly CVarDef<bool> CountersMemory = CVarDef.Create("perf.counters.memory", true, CVar.CLIENTONLY);
    public static readonly CVarDef<bool> CountersNet = CVarDef.Create("perf.counters.net", true, CVar.CLIENTONLY);
    public static readonly CVarDef<bool> CountersThreads = CVarDef.Create("perf.counters.threads", true, CVar.CLIENTONLY);

    /// <summary>Per-stage CPU timers inside Clyde (sprites, batching, occlusion, copies, present). Ignored in "frames" mode.</summary>
    public static readonly CVarDef<bool> CountersClydeStages = CVarDef.Create("perf.counters.clyde_stages", true, CVar.CLIENTONLY);

    /// <summary>Capture visual reference images (final frame, light/FOV targets) after the measurement window.</summary>
    public static readonly CVarDef<bool> CaptureImages = CVarDef.Create("perf.capture", true, CVar.CLIENTONLY);

    /// <summary>Stall threshold used by the local summary (ms). The platform recomputes from raw frames.</summary>
    public static readonly CVarDef<float> StallMs = CVarDef.Create("perf.stall_ms", 50f, CVar.CLIENTONLY);

    /// <summary>Detailed mode: frames whose CPU work exceeds this many ms keep a full call-tree breakdown.</summary>
    public static readonly CVarDef<float> SpikeFrameMs = CVarDef.Create("perf.spike_frame_ms", 33.3f, CVar.CLIENTONLY);

    /// <summary>Detailed mode: maximum number of spike frames whose breakdown is kept.</summary>
    public static readonly CVarDef<int> SpikeFrameMax = CVarDef.Create("perf.spike_frame_max", 256, CVar.CLIENTONLY);

    /// <summary>
    /// Overhead measurement: alternate blocks of <see cref="OverheadAbFrames"/> frames between the configured mode
    /// (variant 0) and the minimal "frames" mode (variant 1: no Clyde stage timers, GPU queries, memory/Clyde counters,
    /// profiler) within one run. Every frame records its variant. Comparing adjacent blocks removes run-to-run noise.
    /// Such runs are written with mode "&lt;mode&gt;-ab" and are not comparable with ordinary runs.
    /// </summary>
    public static readonly CVarDef<bool> OverheadAb = CVarDef.Create("perf.overhead_ab", false, CVar.CLIENTONLY);

    /// <summary>Block length (frames) of <see cref="OverheadAb"/>.</summary>
    public static readonly CVarDef<int> OverheadAbFrames = CVarDef.Create("perf.overhead_ab_frames", 300, CVar.CLIENTONLY);

    /// <summary>Path (OS path) of a benchmark scenario JSON file. When set, the benchmark director runs it.</summary>
    public static readonly CVarDef<string> Scenario = CVarDef.Create("perf.scenario", "", CVar.CLIENTONLY);

    /// <summary>Overrides scenario warmup duration (seconds). Negative = use scenario value.</summary>
    public static readonly CVarDef<float> WarmupSeconds = CVarDef.Create("perf.warmup_s", -1f, CVar.CLIENTONLY);

    /// <summary>Overrides scenario measurement duration (seconds). Negative = use scenario value.</summary>
    public static readonly CVarDef<float> MeasureSeconds = CVarDef.Create("perf.measure_s", -1f, CVar.CLIENTONLY);

    /// <summary>Quit the client after the scenario's results have been written.</summary>
    public static readonly CVarDef<bool> AutoQuit = CVarDef.Create("perf.autoquit", false, CVar.CLIENTONLY);

    /// <summary>
    /// Scenario parameter overrides, "name=value;name=value" (e.g. "sprites=4000;lights=64;occluders=500;grids=4").
    /// Applied on top of the scenario's "params". Unknown names are an error (the run is flagged).
    /// </summary>
    public static readonly CVarDef<string> Params = CVarDef.Create("perf.params", "", CVar.CLIENTONLY);

    // Metadata passed through from the Benchmark Runner. Never interpreted by the engine.
    public static readonly CVarDef<string> RunId = CVarDef.Create("perf.meta.run_id", "", CVar.CLIENTONLY);
    public static readonly CVarDef<string> SessionId = CVarDef.Create("perf.meta.session_id", "", CVar.CLIENTONLY);
    public static readonly CVarDef<int> Repetition = CVarDef.Create("perf.meta.repetition", 1, CVar.CLIENTONLY);
    public static readonly CVarDef<string> BuildLabel = CVarDef.Create("perf.meta.build_label", "", CVar.CLIENTONLY);
    public static readonly CVarDef<string> EngineCommit = CVarDef.Create("perf.meta.engine_commit", "", CVar.CLIENTONLY);
    public static readonly CVarDef<string> EngineBranch = CVarDef.Create("perf.meta.engine_branch", "", CVar.CLIENTONLY);
    public static readonly CVarDef<string> EngineArchiveSha256 = CVarDef.Create("perf.meta.engine_archive_sha256", "", CVar.CLIENTONLY);
    public static readonly CVarDef<string> ContentVersion = CVarDef.Create("perf.meta.content_version", "", CVar.CLIENTONLY);
    public static readonly CVarDef<string> ContentCommit = CVarDef.Create("perf.meta.content_commit", "", CVar.CLIENTONLY);
}
