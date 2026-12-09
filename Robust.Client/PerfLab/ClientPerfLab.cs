using System;
using System.Collections.Generic;
using System.Diagnostics;
using Robust.Shared;
using System.IO;
using System.Threading.Tasks;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Profiling;
using Robust.Shared.Timing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Client.PerfLab;

/// <summary>
/// Extended Clyde pipeline columns of a frame (parallel array to <see cref="PerfFrame"/>). Durations in µs.
/// </summary>
internal struct ClydeFrame
{
    public int SpriteQueryUs, SpriteProcessUs, SpriteParallelUs, SpriteSortUs;
    public int SpritesQueried, SpriteParallelJobs;
    public int FlushUs, Flushes;
    public int VboBytes, EboBytes;
    public long BatchedVertices;
    public int BrkTexture, BrkShader, BrkPrimitive, BrkScreenUv, BrkState, BrkBufferFull, BrkImmediate;
    public int OccBuildUs, OccUploadUs, OccUploadBytes;
    public int ShadowDepthUs, ShadowDepthDraws, FovDepthUs;
    public int ScreenCopies;
    public long ScreenCopyPixels;
    public int ScreenCopyUs;
    public int PostShaderSprites, PostShaderUs;
    public int PresentUs, RenderCpuUs, Viewports;
    public int GpuLightsUs, GpuWorldUs, GpuPostWorldUs, GpuUiUs;
}

internal enum PerfCollectionMode
{
    Frames,
    Basic,
    Detailed,
}

/// <summary>
/// RuCM Performance Lab client recorder. Attached to the game loop only when <c>perf.enabled</c> is set.
/// All per-frame work happens on the main thread into preallocated buffers; process sampling, environment
/// discovery and export run on background threads.
/// </summary>
internal sealed partial class ClientPerfLab
{
    /// <summary>
    /// 1.2.0: loop phase timestamps come from GameLoop events (client-only) instead of a GameLoop observer.
    /// Phase boundaries move by well under a microsecond; frame time (start to start) and all Clyde counters are
    /// unchanged, so results stay comparable with 1.1.x (same major).
    /// </summary>
    public const string InstrumentationVersion = "1.2.0";

    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private ProfManager _prof = default!;
    [Dependency] private IClydeInternal _clyde = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IEntityManager _entMan = default!;
    [Dependency] private IClientNetManager _net = default!;
    [Dependency] private ILogManager _logManager = default!;
    [Dependency] private IDependencyCollection _deps = default!;

    private ISawmill _sawmill = default!;
    private Clyde? _clydeImpl;

    private PerfFrame[] _frames = Array.Empty<PerfFrame>();
    private ClydeFrame[] _clydeFrames = Array.Empty<ClydeFrame>();
    private uint[] _frameIds = Array.Empty<uint>();
    private int _count;
    private bool _overflow;
    private long _prevFrameStart;
    private int _gc0, _gc1, _gc2;
    private long _allocMain, _allocTotal;
    private long _gcPauseTicks, _jitTicks, _jitMethods;
    private long _lastNetPublish;

    private PerfProcessSampler? _sampler;
    private ProfTreeAggregator? _tree;
    private bool _profWasEnabled;
    private float _spikeMs;
    private int _spikeMax;

    // Overhead A/B (perf.overhead_ab): 0 = off.
    private int _abFrames;
    private int _abCounter;
    private bool _abReduced;

    public bool Recording { get; private set; }
    public byte Phase { get; private set; }
    public PerfCollectionMode Mode { get; private set; }
    public PerfRunInfo? CurrentRun { get; private set; }
    public Task<string?>? ExportTask { get; private set; }

    public bool CountersClyde, CountersClydeStages, CountersGpu, CountersMemory, CountersNet, CountersThreads;

    internal BenchmarkDirector? Director { get; private set; }

    private readonly List<(string Name, Image<Rgba32> Image)> _captures = new();
    private readonly object _captureLock = new();
    private long _processStartToFirstFrameMs = -1;
    private bool _firstFrameSeen;

    // ---- Game loop attachment -------------------------------------------------------------------------------
    // The loop itself (Robust.Shared GameLoop) is not modified. Phase boundaries are taken from the loop's own
    // events: handlers registered before GameController's (AttachBefore) see the start of a phase, handlers
    // registered after (AttachAfter) see its end. With perf.enabled=false nothing is subscribed.

    private bool _attached;
    private PerfLoopPhaseTracker? _loop;

    // Detailed mode: the ProfManager "Frame" index of a loop iteration is written after the Render event, so the
    // call tree of frame N is aggregated at the start of frame N+1 (outside the measured phases, like before).
    private int _treePendingFrame = -1;
    private long _treePendingIndex = -1;

    /// <summary>
    /// Subscribes the phase-start handlers. Must be called before <see cref="GameController"/> subscribes its own
    /// loop handlers, so that these run first.
    /// </summary>
    public void AttachBefore(IGameLoop loop)
    {
        _sawmill = _logManager.GetSawmill("perflab");
        if (!_cfg.GetCVar(PerfCVars.Enabled))
            return;

        _attached = true;
        var phases = _loop = new PerfLoopPhaseTracker(OnFrameWorkDone, AggregatePendingProfile);
        loop.Input += (_, _) => phases.InputBegin();
        loop.Tick += (_, _) => phases.TickBegin();
        loop.Update += (_, _) => phases.UpdateBegin();
        loop.Render += (_, _) => phases.RenderBegin();
    }

    /// <summary>Subscribes the phase-end handlers and starts the scenario director, if any.</summary>
    public void AttachAfter(IGameLoop loop)
    {
        if (!_attached)
            return;

        var phases = _loop!;
        loop.Input += (_, _) => phases.InputEnd();
        loop.Render += (_, _) => phases.RenderEnd();

        _clydeImpl = _clyde as Clyde;
        _sawmill.Info($"RuCM PerfLab {InstrumentationVersion} attached to game loop.");

        if (_clydeImpl != null)
            _clydeImpl.PerfGpuFrameAvailable = OnGpuFrame;

        var scenario = _cfg.GetCVar(PerfCVars.Scenario);
        if (!string.IsNullOrWhiteSpace(scenario))
        {
            Director = new BenchmarkDirector(this, _deps, _sawmill);
            Director.Load(scenario);
        }
    }

    public static PerfCollectionMode ParseMode(string mode) => mode.ToLowerInvariant() switch
    {
        "frames" => PerfCollectionMode.Frames,
        "detailed" => PerfCollectionMode.Detailed,
        _ => PerfCollectionMode.Basic,
    };

    /// <summary>Start recording into fresh buffers. Phase starts as warmup.</summary>
    public void StartRecording(PerfRunInfo run)
    {
        if (Recording)
            throw new InvalidOperationException("Already recording");
        if (ExportTask is { IsCompleted: false })
            throw new InvalidOperationException("Previous run is still being exported");

        Mode = ParseMode(_cfg.GetCVar(PerfCVars.Mode));
        var full = Mode != PerfCollectionMode.Frames;
        CountersClyde = full && _cfg.GetCVar(PerfCVars.CountersClyde) && _clydeImpl != null;
        CountersClydeStages = CountersClyde && _cfg.GetCVar(PerfCVars.CountersClydeStages);
        CountersGpu = full && _cfg.GetCVar(PerfCVars.CountersGpu) && _clydeImpl is { PerfGpuSupported: true };
        CountersMemory = full && _cfg.GetCVar(PerfCVars.CountersMemory);
        CountersNet = full && _cfg.GetCVar(PerfCVars.CountersNet);
        CountersThreads = full && _cfg.GetCVar(PerfCVars.CountersThreads);

        var capacity = Math.Max(1024, _cfg.GetCVar(PerfCVars.FrameCapacity));
        if (_frames.Length != capacity)
        {
            _frames = new PerfFrame[capacity];
            _clydeFrames = new ClydeFrame[capacity];
            _frameIds = new uint[capacity];
        }
        else
        {
            Array.Clear(_frames);
            Array.Clear(_clydeFrames);
        }

        _count = 0;
        _overflow = false;
        _treePendingFrame = -1;
        _abFrames = _cfg.GetCVar(PerfCVars.OverheadAb) ? Math.Max(30, _cfg.GetCVar(PerfCVars.OverheadAbFrames)) : 0;
        _abCounter = 0;
        _abReduced = false;
        _prevFrameStart = 0;
        _gc0 = GC.CollectionCount(0);
        _gc1 = GC.CollectionCount(1);
        _gc2 = GC.CollectionCount(2);
        _allocMain = GC.GetAllocatedBytesForCurrentThread();
        _allocTotal = GC.GetTotalAllocatedBytes(false);
        _gcPauseTicks = GC.GetTotalPauseDuration().Ticks;
        _jitTicks = System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks;
        _jitMethods = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        lock (_captureLock)
        {
            foreach (var (_, img) in _captures)
                img.Dispose();
            _captures.Clear();
        }

        if (_clydeImpl != null)
        {
            _clydeImpl.PerfStagesEnabled = CountersClydeStages;
            _clydeImpl.PerfGpuEnabled = CountersGpu;
        }

        _profWasEnabled = _cfg.GetCVar(CVars.ProfEnabled);
        _tree = null;
        if (Mode == PerfCollectionMode.Detailed)
        {
            _tree = new ProfTreeAggregator();
            _cfg.SetCVar(CVars.ProfEnabled, true);
            _spikeMs = _cfg.GetCVar(PerfCVars.SpikeFrameMs);
            _spikeMax = _cfg.GetCVar(PerfCVars.SpikeFrameMax);
        }

        run.StartTicks = Stopwatch.GetTimestamp();
        run.StartUtc = DateTime.UtcNow;
        run.ProfEnabledDuringRun = Mode == PerfCollectionMode.Detailed || _profWasEnabled;
        run.Environment = PerfEnvironment.CollectAsync(_clydeImpl?.GetPerfLabBackendInfo(), _clyde);
        CurrentRun = run;

        var interval = _cfg.GetCVar(PerfCVars.SampleIntervalMs);
        var sampleCap = (int) Math.Min(1_000_000, (run.PlannedSeconds + 600) * 1000 / Math.Max(50, interval) + 16);
        _sampler = new PerfProcessSampler(sampleCap, interval, CountersThreads, PerfProcessSampler.CurrentOsThreadId(),
            run.StartTicks);
        _sampler.Start();

        Phase = PerfPhase.Warmup;
        _sampler.Phase = Phase;
        Recording = true;
        if (_abFrames > 0)
            _sawmill.Info($"Overhead A/B: alternating {Mode} and frames-only blocks of {_abFrames} frames.");
        _sawmill.Info($"Recording started: run {run.RunId}, mode {Mode}, gpu {(CountersGpu ? "on" : "N/A")}.");
    }

    public void SetPhase(byte phase)
    {
        Phase = phase;
        if (_sampler != null)
            _sampler.Phase = phase;
        if (CurrentRun != null && phase == PerfPhase.Measure)
            CurrentRun.MeasureStartTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>Stop recording and export on a background thread.</summary>
    public Task<string?> StopAndExport(string? failure = null)
    {
        if (!Recording || CurrentRun == null)
            return Task.FromResult<string?>(null);

        Recording = false;
        var run = CurrentRun;
        run.EndTicks = Stopwatch.GetTimestamp();
        if (failure != null)
            run.Errors.Add(failure);
        if (_overflow)
            run.Errors.Add($"Frame buffer overflow: only the first {_frames.Length} frames were recorded (perf.frame_capacity).");

        _sampler?.Stop();
        if (_sampler?.Overflowed == true)
            run.Warnings.Add("Process sample buffer overflowed; samples truncated.");

        if (_clydeImpl != null)
        {
            run.GpuDroppedFrames = _clydeImpl.PerfGpuDroppedFrames;
            _clydeImpl.PerfStagesEnabled = false;
            _clydeImpl.PerfGpuEnabled = false;
        }

        if (Mode == PerfCollectionMode.Detailed && !_profWasEnabled)
            _cfg.SetCVar(CVars.ProfEnabled, false);
        _abReduced = false;

        run.LoadingTimes = CollectLoadingTimes();
        run.ProcessStartToFirstFrameMs = _processStartToFirstFrameMs;

        var snapshot = new PerfRunSnapshot
        {
            Run = run,
            Frames = _frames,
            ClydeFrames = _clydeFrames,
            FrameCount = _count,
            Samples = _sampler?.Samples.ToArray() ?? Array.Empty<PerfProcessSample>(),
            Threads = _sampler?.Threads.ToArray() ?? Array.Empty<PerfThreadSample>(),
            SampleIntervalMs = _sampler?.IntervalMs ?? 0,
            Tree = _tree,
            OverheadAbFrames = _abFrames,
            TreeStrings = _tree != null ? ResolveTreeStrings(_tree) : null,
            Mode = Mode,
            Counters = new Dictionary<string, bool>
            {
                ["clyde"] = CountersClyde,
                ["clyde_stages"] = CountersClydeStages,
                ["gpu"] = CountersGpu,
                ["memory"] = CountersMemory,
                ["net"] = CountersNet,
                ["threads"] = CountersThreads,
            },
        };

        lock (_captureLock)
        {
            snapshot.Captures = _captures.ToArray();
            _captures.Clear();
        }

        _sampler = null;
        var outDir = ResolveOutputDir();
        ExportTask = Task.Run(() => PerfRunWriter.Write(snapshot, outDir, _sawmill));
        return ExportTask;
    }

    public void RequestCapture()
    {
        if (_clydeImpl == null)
            return;

        _clydeImpl.PerfLabRequestCapture((name, img) =>
        {
            lock (_captureLock)
            {
                _captures.Add((name, img));
            }
        });
    }

    public int CaptureCount
    {
        get
        {
            lock (_captureLock)
            {
                return _captures.Count;
            }
        }
    }

    private string ResolveOutputDir()
    {
        var dir = _cfg.GetCVar(PerfCVars.OutputDir);
        if (string.IsNullOrWhiteSpace(dir))
        {
            var res = _deps.Resolve<Robust.Shared.ContentPack.IResourceManager>();
            var root = res.UserData.RootDir ?? Path.GetTempPath();
            dir = Path.Combine(root, "perflab");
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    private List<(string, double)> CollectLoadingTimes()
    {
        var list = new List<(string, double)>();
        try
        {
            var loadscr = _deps.Resolve<LoadingScreenManager>();
            foreach (var (name, time) in loadscr.Times)
                list.Add((name, time.TotalMilliseconds));
        }
        catch (Exception)
        {
            // N/A
        }

        return list;
    }

    private Dictionary<int, string> ResolveTreeStrings(ProfTreeAggregator tree)
    {
        var dict = new Dictionary<int, string>();
        foreach (var node in tree.Nodes)
        {
            if (node.StringId >= 0 && !dict.ContainsKey(node.StringId))
                dict[node.StringId] = _prof.GetString(node.StringId);
        }

        return dict;
    }

    private void OnGpuFrame(Clyde.PerfGpuFrame gpu)
    {
        if (!Recording || _count == 0)
            return;

        // Frame ids are consecutive per loop iteration; locate the record.
        var first = _frameIds[0];
        var idx = (long) gpu.Frame - first;
        if (idx < 0 || idx >= _count || _frameIds[idx] != gpu.Frame)
            return;

        _frames[idx].GpuUs = gpu.TotalUs;
        ref var c = ref _clydeFrames[idx];
        c.GpuLightsUs = gpu.LightsUs;
        c.GpuWorldUs = gpu.WorldUs;
        c.GpuPostWorldUs = gpu.PostWorldUs;
        c.GpuUiUs = gpu.UiUs;
    }

    /// <summary>Called by the game controller right before Clyde renders (camera override).</summary>
    public void BeforeRender()
    {
        Director?.BeforeRender();
    }

    private void AggregatePendingProfile()
    {
        if (_treePendingFrame < 0)
            return;

        var frame = _treePendingFrame;
        var indexPos = _treePendingIndex;
        _treePendingFrame = -1;

        // The tree belongs to the export snapshot once recording stopped: never touch it then.
        if (!Recording || _tree == null || frame >= _count)
            return;

        var instrT0 = Stopwatch.GetTimestamp();
        var buf = _prof.Buffer;
        if (buf.IndexBuffer != null && buf.IndexWriteOffset == indexPos + 1)
        {
            var index = buf.Index(indexPos);
            if (index.Type == ProfIndexType.Frame)
                _tree.AggregateFrame(buf, index.StartPos, index.EndPos);
        }

        var spike = _frames[frame].WorkUs >= _spikeMs * 1000 && _tree.Spikes.Count < _spikeMax &&
                    _frames[frame].Phase == PerfPhase.Measure;
        _tree.EndFrame(frame, spike);
        _frames[frame].InstrUs += ToUs(Stopwatch.GetTimestamp() - instrT0, Stopwatch.Frequency);
    }

    private void OnFrameWorkDone(ref PerfLoopTimestamps ts)
    {
        var instrT0 = Stopwatch.GetTimestamp();

        if (!_firstFrameSeen)
        {
            _firstFrameSeen = true;
            try
            {
                using var proc = Process.GetCurrentProcess();
                _processStartToFirstFrameMs = (long) (DateTime.Now - proc.StartTime).TotalMilliseconds;
            }
            catch (Exception)
            {
                _processStartToFirstFrameMs = -1;
            }
        }

        Director?.Update(ts.FrameStart);

        if (!Recording)
            return;

        var freq = Stopwatch.Frequency;
        if (_count > 0)
            _frames[_count - 1].FrameUs = ToUs(ts.FrameStart - _prevFrameStart, freq);
        _prevFrameStart = ts.FrameStart;

        if (_count >= _frames.Length)
        {
            _overflow = true;
            return;
        }

        var idx = _count++;
        ref var f = ref _frames[idx];
        _frameIds[idx] = _timing.CurFrame;
        f.StartTicks = ts.FrameStart;
        f.FrameUs = -1;
        f.WorkUs = ToUs(ts.RenderEnd - ts.FrameStart, freq);
        f.InputUs = ToUs(ts.InputEnd - ts.FrameStart, freq);
        f.TicksUs = ToUs(ts.TicksEnd - ts.InputEnd, freq);
        f.UpdateUs = ToUs(ts.UpdateEnd - ts.TicksEnd, freq);
        f.RenderUs = ToUs(ts.RenderEnd - ts.UpdateEnd, freq);
        f.TickCount = (short) ts.TickCount;
        f.Phase = Phase;
        f.Variant = _abReduced ? (byte) 1 : (byte) 0;
        f.GpuUs = -1;

        if (Mode != PerfCollectionMode.Frames && !_abReduced)
        {
            var g0 = GC.CollectionCount(0);
            var g1 = GC.CollectionCount(1);
            var g2 = GC.CollectionCount(2);
            f.Gc0 = (byte) Math.Min(255, g0 - _gc0);
            f.Gc1 = (byte) Math.Min(255, g1 - _gc1);
            f.Gc2 = (byte) Math.Min(255, g2 - _gc2);
            _gc0 = g0;
            _gc1 = g1;
            _gc2 = g2;

            if (CountersMemory)
            {
                var am = GC.GetAllocatedBytesForCurrentThread();
                var at = GC.GetTotalAllocatedBytes(false);
                f.AllocBytes = am - _allocMain;
                f.AllocTotalBytes = at - _allocTotal;
                _allocMain = am;
                _allocTotal = at;

                // Pause time of all GCs that finished during the frame, and JIT work done on the main thread.
                var pause = GC.GetTotalPauseDuration().Ticks;
                var jit = System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks;
                var jitMethods = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
                f.GcPauseUs = (int) Math.Min(int.MaxValue, (pause - _gcPauseTicks) / 10);
                f.JitUs = (int) Math.Min(int.MaxValue, (jit - _jitTicks) / 10);
                f.JitMethods = (int) Math.Min(int.MaxValue, jitMethods - _jitMethods);
                _gcPauseTicks = pause;
                _jitTicks = jit;
                _jitMethods = jitMethods;
            }

            f.Entities = _entMan.EntityCount;

            if (CountersClyde)
                FillClyde(ref f, ref _clydeFrames[idx], freq);

            if (CountersNet || CountersMemory)
                PublishMainThreadValues(ts.FrameStart, f.Entities);

            if (_tree != null)
            {
                // GameLoop writes this frame's "Frame" index right after the Render event; aggregated next frame.
                _treePendingFrame = idx;
                _treePendingIndex = _prof.Buffer.IndexWriteOffset;
            }
        }

        f.InstrUs = ToUs(Stopwatch.GetTimestamp() - instrT0, freq);

        if (_abFrames > 0 && ++_abCounter >= _abFrames)
        {
            _abCounter = 0;
            SetAbReduced(!_abReduced);
        }
    }

    /// <summary>
    /// Switches between the configured collection mode and the minimal one, between two frames. In the reduced
    /// variant the engine does exactly what "frames" mode does: no Clyde stage timers, no GPU queries, no per-frame
    /// counters, profiler off.
    /// </summary>
    private void SetAbReduced(bool reduced)
    {
        _abReduced = reduced;
        if (_clydeImpl != null)
        {
            _clydeImpl.PerfStagesEnabled = !reduced && CountersClydeStages;
            _clydeImpl.PerfGpuEnabled = !reduced && CountersGpu;
        }

        if (Mode == PerfCollectionMode.Detailed && !_profWasEnabled)
            _cfg.SetCVar(CVars.ProfEnabled, !reduced);

        if (!reduced)
        {
            // Per-frame deltas restart from here; the first full frame does not inherit the reduced block.
            _gc0 = GC.CollectionCount(0);
            _gc1 = GC.CollectionCount(1);
            _gc2 = GC.CollectionCount(2);
            _allocMain = GC.GetAllocatedBytesForCurrentThread();
            _allocTotal = GC.GetTotalAllocatedBytes(false);
            _gcPauseTicks = GC.GetTotalPauseDuration().Ticks;
            _jitTicks = System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks;
            _jitMethods = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        }
    }

    private void FillClyde(ref PerfFrame f, ref ClydeFrame c, long freq)
    {
        var dbg = _clyde.DebugStats;
        f.GlDrawCalls = dbg.LastGLDrawCalls;
        f.ClydeDrawCalls = dbg.LastClydeDrawCalls;
        f.Batches = dbg.LastBatches;
        f.Lights = dbg.TotalLights;
        f.ShadowLights = dbg.ShadowLights;
        f.Occluders = dbg.Occluders;
        f.Sprites = dbg.Entities;

        var s = _clydeImpl!.PerfStats;
        f.TextureSwitches = s.TextureSwitches;
        f.ShaderSwitches = s.ShaderSwitches;
        f.Vertices = (int) Math.Min(int.MaxValue, s.BatchedVertices);

        c.SpritesQueried = s.SpritesQueried;
        c.SpriteParallelJobs = s.SpriteParallelJobs;
        c.Flushes = s.Flushes;
        c.VboBytes = (int) Math.Min(int.MaxValue, s.VboBytes);
        c.EboBytes = (int) Math.Min(int.MaxValue, s.EboBytes);
        c.BatchedVertices = s.BatchedVertices;
        c.BrkTexture = s.BatchBreaks[(int) Clyde.PerfBatchBreak.Texture];
        c.BrkShader = s.BatchBreaks[(int) Clyde.PerfBatchBreak.Shader];
        c.BrkPrimitive = s.BatchBreaks[(int) Clyde.PerfBatchBreak.Primitive];
        c.BrkScreenUv = s.BatchBreaks[(int) Clyde.PerfBatchBreak.ScreenUv];
        c.BrkState = s.BatchBreaks[(int) Clyde.PerfBatchBreak.StateChange];
        c.BrkBufferFull = s.BatchBreaks[(int) Clyde.PerfBatchBreak.BufferFull];
        c.BrkImmediate = s.BatchBreaks[(int) Clyde.PerfBatchBreak.Immediate];
        c.OccUploadBytes = (int) Math.Min(int.MaxValue, s.OccluderUploadBytes);
        c.ShadowDepthDraws = s.ShadowDepthDraws;
        c.ScreenCopies = s.ScreenCopies;
        c.ScreenCopyPixels = s.ScreenCopyPixels;
        c.PostShaderSprites = s.PostShaderSprites;
        c.Viewports = s.Viewports;
        c.GpuLightsUs = c.GpuWorldUs = c.GpuPostWorldUs = c.GpuUiUs = -1;

        if (!CountersClydeStages)
        {
            c.SpriteQueryUs = c.SpriteProcessUs = c.SpriteParallelUs = c.SpriteSortUs = -1;
            c.FlushUs = c.OccBuildUs = c.OccUploadUs = c.ShadowDepthUs = c.FovDepthUs = -1;
            c.ScreenCopyUs = c.PostShaderUs = c.PresentUs = c.RenderCpuUs = -1;
            return;
        }

        c.SpriteQueryUs = ToUs(s.SpriteQueryTicks, freq);
        c.SpriteProcessUs = ToUs(s.SpriteProcessTicks, freq);
        c.SpriteParallelUs = ToUs(s.SpriteParallelTicks, freq);
        c.SpriteSortUs = ToUs(s.SpriteSortTicks, freq);
        c.FlushUs = ToUs(s.FlushTicks, freq);
        c.OccBuildUs = ToUs(s.OccluderBuildTicks, freq);
        c.OccUploadUs = ToUs(s.OccluderUploadTicks, freq);
        c.ShadowDepthUs = ToUs(s.ShadowDepthTicks, freq);
        c.FovDepthUs = ToUs(s.FovDepthTicks, freq);
        c.ScreenCopyUs = ToUs(s.ScreenCopyTicks, freq);
        c.PostShaderUs = ToUs(s.PostShaderTicks, freq);
        c.PresentUs = ToUs(s.PresentTicks, freq);
        c.RenderCpuUs = ToUs(s.RenderTicks, freq);
    }

    private void PublishMainThreadValues(long now, int entities)
    {
        if (_sampler == null)
            return;

        // At most ~4x per sampling interval; cheap but not free (enumerates peers).
        if (now - _lastNetPublish < Stopwatch.Frequency * _sampler.IntervalMs / 4000)
            return;
        _lastNetPublish = now;

        _sampler.PublishEntities(entities);
        if (!CountersNet)
            return;

        var stats = _net.Statistics;
        var rtt = _net.ServerChannel?.Ping ?? -1;
        _sampler.PublishNet(stats.ReceivedBytes, stats.SentBytes, stats.ReceivedPackets, stats.SentPackets, rtt);
    }

    private static int ToUs(long ticks, long freq)
    {
        if (ticks <= 0)
            return 0;
        var us = ticks * 1_000_000 / freq;
        return us > int.MaxValue ? int.MaxValue : (int) us;
    }
}

/// <summary>Metadata of one run (one repetition).</summary>
internal sealed class PerfRunInfo
{
    public string RunId = Guid.NewGuid().ToString();
    public string SessionId = "";
    public int Repetition = 1;
    public string BuildLabel = "";
    public string EngineCommit = "";
    public string EngineBranch = "";
    public string EngineArchiveSha256 = "";
    public string ContentVersion = "";
    public string ContentCommit = "";
    public PerfScenario? Scenario;
    public string ScenarioId = "manual";
    public int ScenarioVersion;
    public string ScenarioSha256 = "";
    public Dictionary<string, double> ScenarioParams = new();
    public float WarmupSeconds;
    public float MeasureSeconds;
    public double PlannedSeconds => WarmupSeconds + MeasureSeconds;

    public DateTime StartUtc;
    public long StartTicks;
    public long MeasureStartTicks;
    public long EndTicks;
    public double SetupSeconds = -1;
    public double ConnectToInGameMs = -1;
    public long ProcessStartToFirstFrameMs = -1;
    public bool ProfEnabledDuringRun;
    public int GpuDroppedFrames;
    public List<(string Name, double Ms)> LoadingTimes = new();
    public Task<Dictionary<string, object?>>? Environment;
    public Dictionary<string, string> GraphicsSettings = new();

    /// <summary>Engine feature switches (e.g. Simulation Enhanced <c>sim.*</c>) in effect for the run.</summary>
    public Dictionary<string, string> EngineOptions = new();

    public readonly List<string> Errors = new();
    public readonly List<string> Warnings = new();
}

internal sealed class PerfRunSnapshot
{
    public PerfRunInfo Run = default!;
    public PerfFrame[] Frames = default!;
    public ClydeFrame[] ClydeFrames = default!;
    public int FrameCount;
    public PerfProcessSample[] Samples = default!;
    public PerfThreadSample[] Threads = default!;
    public int SampleIntervalMs;
    public ProfTreeAggregator? Tree;
    public Dictionary<int, string>? TreeStrings;
    public PerfCollectionMode Mode;
    public int OverheadAbFrames;
    public Dictionary<string, bool> Counters = new();
    public (string Name, Image<Rgba32> Image)[] Captures = Array.Empty<(string, Image<Rgba32>)>();
}
