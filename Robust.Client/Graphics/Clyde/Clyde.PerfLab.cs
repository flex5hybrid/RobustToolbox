using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using OpenToolkit.Graphics.OpenGL4;
using Robust.Shared.Maths;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Robust.Client.Graphics.Clyde;

// RuCM Performance Lab: measurement-only instrumentation of the Clyde pipeline.
// Nothing here changes what is rendered. With stage timing off, every probe is a single bool check.
internal sealed partial class Clyde
{
    /// <summary>Reasons a sprite batch was finished. Index into <see cref="ClydePerfStats.BatchBreaks"/>.</summary>
    internal enum PerfBatchBreak
    {
        Texture = 0,
        Shader = 1,
        Primitive = 2,     // primitive type or indexed/non-indexed changed
        ScreenUv = 3,
        StateChange = 4,   // explicit BreakBatch (render target, viewport, scissor, clear, projection, ...)
        BufferFull = 5,    // vertex/index buffer exhausted, forced flush
        Immediate = 6,     // DrawPrimitives (non-batched draw)
        Count = 7,
    }

    /// <summary>Per-frame CPU stage timers (Stopwatch ticks) and counters.</summary>
    internal sealed class ClydePerfStats
    {
        // Sprites (Clyde.Sprite.cs)
        public long SpriteSnapshotTicks;
        public int SpriteProjectionsReused;
        public int SpriteProjectionsUpdated;
        public long SpriteQueryTicks;      // dynamic tree AABB queries
        public long SpriteProcessTicks;    // bounding box / world position computation (wall time incl. parallel)
        public long SpriteParallelTicks;   // portion spent in Parallel.For
        public long SpriteSortTicks;       // sort key build + Array.Sort
        public int SpritesQueried;
        public int SpriteParallelJobs;

        // Batching (Clyde.Rendering.cs)
        public long FlushTicks;            // FlushBatchQueue (upload + GL command processing)
        public int Flushes;
        public long VboBytes;
        public long EboBytes;
        public long BatchedVertices;       // vertices across all batches
        public int BatchedBatches;
        public readonly int[] BatchBreaks = new int[(int) PerfBatchBreak.Count];
        public int TextureSwitches;        // consecutive GL batches using a different texture
        public int ShaderSwitches;         // glUseProgram calls that changed the program

        // Occlusion / lighting (Clyde.LightRendering.cs)
        public long OccluderBuildTicks;
        public long OccluderUploadTicks;
        public long OccluderUploadBytes;
        public long ShadowDepthTicks;      // DrawOcclusionDepth for lights (CPU submit)
        public int ShadowDepthDraws;
        public long FovDepthTicks;         // DrawOcclusionDepth for the eye FOV

        // Screen copies / post shaders (Clyde.HLR.cs)
        public int ScreenCopies;
        public long ScreenCopyPixels;
        public long ScreenCopyTicks;
        public int PostShaderSprites;
        public long PostShaderTicks;

        // Frame structure
        public long PresentTicks;          // SwapAllBuffers (CPU-side present / driver blocking)
        public long RenderTicks;           // Clyde.Render total CPU
        public int Viewports;

        public void Reset()
        {
            SpriteQueryTicks = SpriteProcessTicks = SpriteParallelTicks = SpriteSortTicks = 0;
            SpriteSnapshotTicks = 0;
            SpriteProjectionsReused = SpriteProjectionsUpdated = 0;
            SpritesQueried = SpriteParallelJobs = 0;
            FlushTicks = 0;
            Flushes = 0;
            VboBytes = EboBytes = BatchedVertices = 0;
            BatchedBatches = 0;
            Array.Clear(BatchBreaks);
            TextureSwitches = ShaderSwitches = 0;
            OccluderBuildTicks = OccluderUploadTicks = OccluderUploadBytes = 0;
            ShadowDepthTicks = FovDepthTicks = 0;
            ShadowDepthDraws = 0;
            ScreenCopies = 0;
            ScreenCopyPixels = ScreenCopyTicks = 0;
            PostShaderSprites = 0;
            PostShaderTicks = 0;
            PresentTicks = RenderTicks = 0;
            Viewports = 0;
        }
    }

    /// <summary>GPU timestamp marks, written with glQueryCounter (no pipeline stall).</summary>
    internal enum PerfGpuMark
    {
        FrameBegin = 0,
        ViewportBegin,
        LightsEnd,
        EntitiesEnd,
        ViewportEnd,
        UiEnd,
        PresentBegin,
        Count,
    }

    /// <summary>GPU stage durations in microseconds, -1 when not available.</summary>
    internal struct PerfGpuFrame
    {
        public uint Frame;
        public int TotalUs;    // FrameBegin → PresentBegin
        public int LightsUs;   // ViewportBegin → LightsEnd (main viewport)
        public int WorldUs;    // LightsEnd → EntitiesEnd (overlays below world, grids, entities)
        public int PostWorldUs;// EntitiesEnd → ViewportEnd (FOV application, world-space overlays)
        public int UiUs;       // ViewportEnd → UiEnd (screen clear, UI)
    }

    internal readonly ClydePerfStats PerfStats = new();
    private ClydeHandle _perfLastBatchTexture;
    internal bool PerfCountersEnabled;

    /// <summary>When true, CPU stage probes take timestamps.</summary>
    internal bool PerfStagesEnabled;

    /// <summary>When true and supported, GPU timestamp queries are issued.</summary>
    internal bool PerfGpuEnabled;

    /// <summary>Called (main thread, during a later frame) when GPU timings of a frame become available.</summary>
    internal Action<PerfGpuFrame>? PerfGpuFrameAvailable;

    private bool _hasGLTimerQuery;

    private const int PerfGpuRing = 8;
    private int[]? _perfGpuQueries; // [ring * mark]
    private readonly uint[] _perfGpuFrameIds = new uint[PerfGpuRing];
    private readonly ushort[] _perfGpuMarkMask = new ushort[PerfGpuRing];
    private int _perfGpuWrite;   // ring slot being written this frame
    private int _perfGpuPending; // number of frames issued but not resolved
    private bool _perfGpuFrameOpen;
    private int _perfGpuDropped;

    /// <summary>Number of frames whose GPU results were dropped because the ring was full (GPU too far behind).</summary>
    internal int PerfGpuDroppedFrames => _perfGpuDropped;

    internal bool PerfGpuSupported => _hasGLTimerQuery && !_isGLES;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long PerfT0() => PerfStagesEnabled ? Stopwatch.GetTimestamp() : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PerfAcc(ref long acc, long t0)
    {
        if (PerfStagesEnabled)
            acc += Stopwatch.GetTimestamp() - t0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PerfBreak(PerfBatchBreak reason)
    {
        if (PerfCountersEnabled)
            PerfStats.BatchBreaks[(int) reason] += 1;
    }

    /// <summary>
    /// Capabilities and backend description recorded into result metadata.
    /// </summary>
    internal Dictionary<string, string> GetPerfLabBackendInfo()
    {
        return new Dictionary<string, string>
        {
            ["backend"] = "OpenGL",
            ["gl_profile"] = _openGLVersion.ToString(),
            ["gles"] = _isGLES.ToString(),
            ["gles2"] = _isGLES2.ToString(),
            ["core_profile"] = _isCore.ToString(),
            ["windowing_api"] = DebugInfo?.WindowingApi ?? "",
            ["gl_vendor"] = DebugInfo?.Vendor ?? "",
            ["gl_renderer"] = DebugInfo?.Renderer ?? "",
            ["gl_version"] = DebugInfo?.VersionString ?? "",
            ["cap.khr_debug"] = _hasGLKhrDebug.ToString(),
            ["cap.sampler_objects"] = _hasGLSamplerObjects.ToString(),
            ["cap.texture_swizzle"] = _hasGLTextureSwizzle.ToString(),
            ["cap.vertex_array_object"] = HasGLAnyVertexArrayObjects.ToString(),
            ["cap.fence_sync"] = _hasGLFenceSync.ToString(),
            ["cap.map_buffer"] = HasGLAnyMapBuffer.ToString(),
            ["cap.pixel_buffer_object"] = _hasGLPixelBufferObjects.ToString(),
            ["cap.srgb"] = _hasGLSrgb.ToString(),
            ["cap.primitive_restart"] = (_hasGLPrimitiveRestart || _hasGLPrimitiveRestartFixedIndex).ToString(),
            ["cap.uniform_buffers"] = _hasGLUniformBuffers.ToString(),
            ["cap.float_framebuffers"] = _hasGLFloatFramebuffers.ToString(),
            ["cap.timer_query"] = _hasGLTimerQuery.ToString(),
            ["vsync"] = _vSync.ToString(),
        };
    }

    private void ReleasePerfGpuQueries()
    {
        if (_perfGpuQueries == null)
            return;

        GL.DeleteQueries(_perfGpuQueries.Length, _perfGpuQueries);
        _perfGpuQueries = null;
        _perfGpuFrameOpen = false;
        _perfGpuPending = _perfGpuWrite = 0;
    }

    // ---------------- GPU timestamps ----------------

    private void PerfGpuBeginFrame(uint frame)
    {
        if (!PerfGpuEnabled || !PerfGpuSupported)
            return;

        if (_perfGpuQueries == null)
        {
            _perfGpuQueries = new int[PerfGpuRing * (int) PerfGpuMark.Count];
            GL.GenQueries(_perfGpuQueries.Length, _perfGpuQueries);
            CheckGlError();
        }

        PerfGpuResolve();

        if (_perfGpuPending >= PerfGpuRing)
        {
            // GPU is more than PerfGpuRing frames behind: skip measuring this frame instead of stalling.
            _perfGpuDropped++;
            _perfGpuFrameOpen = false;
            return;
        }

        _perfGpuFrameOpen = true;
        _perfGpuFrameIds[_perfGpuWrite] = frame;
        _perfGpuMarkMask[_perfGpuWrite] = 0;
        PerfGpuMarkNow(PerfGpuMark.FrameBegin);
    }

    private void PerfGpuMarkNow(PerfGpuMark mark)
    {
        if (!_perfGpuFrameOpen)
            return;

        var bit = (ushort) (1 << (int) mark);
        if ((_perfGpuMarkMask[_perfGpuWrite] & bit) != 0)
            return; // only the first occurrence per frame (main viewport)

        _perfGpuMarkMask[_perfGpuWrite] |= bit;
        GL.QueryCounter(_perfGpuQueries![_perfGpuWrite * (int) PerfGpuMark.Count + (int) mark],
            QueryCounterTarget.Timestamp);
        CheckGlError();
    }

    private void PerfGpuEndFrame()
    {
        if (!_perfGpuFrameOpen)
            return;

        PerfGpuMarkNow(PerfGpuMark.PresentBegin);
        _perfGpuFrameOpen = false;
        _perfGpuWrite = (_perfGpuWrite + 1) % PerfGpuRing;
        _perfGpuPending++;
    }

    /// <summary>
    /// Resolve the oldest pending frames whose last query is available. Never waits.
    /// </summary>
    private void PerfGpuResolve()
    {
        Span<long> ts = stackalloc long[(int) PerfGpuMark.Count];
        while (_perfGpuPending > 0)
        {
            var slot = (_perfGpuWrite - _perfGpuPending + PerfGpuRing) % PerfGpuRing;
            var baseIdx = slot * (int) PerfGpuMark.Count;
            var mask = _perfGpuMarkMask[slot];

            GL.GetQueryObject(_perfGpuQueries![baseIdx + (int) PerfGpuMark.PresentBegin],
                GetQueryObjectParam.QueryResultAvailable, out int available);
            CheckGlError();
            if (available == 0)
                return;

            for (var m = 0; m < (int) PerfGpuMark.Count; m++)
            {
                if ((mask & (1 << m)) == 0)
                {
                    ts[m] = -1;
                    continue;
                }

                GL.GetQueryObject(_perfGpuQueries[baseIdx + m], GetQueryObjectParam.QueryResult, out long v);
                ts[m] = v;
            }

            CheckGlError();
            _perfGpuPending--;

            var result = new PerfGpuFrame
            {
                Frame = _perfGpuFrameIds[slot],
                TotalUs = Span(ts, PerfGpuMark.FrameBegin, PerfGpuMark.PresentBegin),
                LightsUs = Span(ts, PerfGpuMark.ViewportBegin, PerfGpuMark.LightsEnd),
                WorldUs = Span(ts, PerfGpuMark.LightsEnd, PerfGpuMark.EntitiesEnd),
                PostWorldUs = Span(ts, PerfGpuMark.EntitiesEnd, PerfGpuMark.ViewportEnd),
                UiUs = Span(ts, PerfGpuMark.ViewportEnd, PerfGpuMark.UiEnd),
            };
            PerfGpuFrameAvailable?.Invoke(result);
        }

        static int Span(ReadOnlySpan<long> ts, PerfGpuMark a, PerfGpuMark b)
        {
            var va = ts[(int) a];
            var vb = ts[(int) b];
            if (va < 0 || vb < 0 || vb < va)
                return -1;
            return (int) Math.Min(int.MaxValue, (vb - va) / 1000); // ns → µs
        }
    }

    // ---------------- Visual reference capture ----------------

    /// <summary>
    /// Pending visual capture request. Executed inside the next frame: intermediate targets are read right after the
    /// main viewport has rendered, the final frame through the normal (async PBO) screenshot path.
    /// Capturing stalls the GPU pipeline for the captured frame, so it is only done outside measurement windows.
    /// </summary>
    private Action<string, Image<Rgba32>>? _perfCaptureCallback;
    private bool _perfCaptureTargetsDone;

    internal void PerfLabRequestCapture(Action<string, Image<Rgba32>> callback)
    {
        _perfCaptureCallback = callback;
        _perfCaptureTargetsDone = false;
        Screenshot(ScreenshotType.Final, img =>
        {
            // Rgb24 → Rgba32 for a uniform output format.
            using var source = img;
            var rgba = source.CloneAs<Rgba32>();
            callback("final", rgba);
        });
    }

    private void PerfCaptureViewportTargets(Viewport viewport)
    {
        if (_perfCaptureCallback == null || _perfCaptureTargetsDone)
            return;

        _perfCaptureTargetsDone = true;
        var cb = _perfCaptureCallback;

        FlushRenderQueue();
        CaptureTarget("world", viewport.RenderTarget);
        CaptureTarget("light", viewport.LightRenderTarget);
        CaptureTarget("light_blur", viewport.WallBleedIntermediateRenderTarget2);
        CaptureTarget("fov", _fovRenderTarget);
        CaptureTarget("shadow_depth", _shadowRenderTarget);
        _perfCaptureCallback = null;

        void CaptureTarget(string name, RenderTargetBase? rt)
        {
            if (rt == null)
                return;
            try
            {
                CopyRenderTargetPixels<Rgba32>(rt.Handle, null, img => cb(name, img));
            }
            catch (Exception e)
            {
                _sawmillOgl.Warning($"PerfLab capture of {name} failed: {e.Message}");
            }
        }
    }
}
