using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Robust.Shared.Log;
using SixLabors.ImageSharp;

namespace Robust.Client.PerfLab;

/// <summary>
/// Writes a run as gzip-compressed JSON, schema <c>rucm.perf.run/1</c> (docs/result-format.md).
/// Runs on a background thread.
/// </summary>
internal static class PerfRunWriter
{
    public const string Schema = "rucm.perf.run/1";

    public static string? Write(PerfRunSnapshot s, string outDir, ISawmill sawmill)
    {
        var run = s.Run;
        try
        {
            Dictionary<string, object?>? env = null;
            try
            {
                // Background thread: blocking here cannot deadlock the game loop.
#pragma warning disable RA0004
                env = run.Environment?.Wait(TimeSpan.FromSeconds(30)) == true ? run.Environment.Result : null;
#pragma warning restore RA0004
                if (env == null)
                    run.Warnings.Add("Environment discovery did not finish in time.");
            }
            catch (Exception e)
            {
                run.Warnings.Add($"Environment discovery failed: {e.Message}");
            }

            // Captures first so their hashes go into the result.
            var captures = new List<(string Name, string File, int W, int H, string Sha)>();
            foreach (var (name, img) in s.Captures)
            {
                try
                {
                    var file = $"{run.RunId}.{name}.png";
                    var path = Path.Combine(outDir, file);
                    img.SaveAsPng(path);
                    var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
                    captures.Add((name, file, img.Width, img.Height, sha));
                }
                catch (Exception e)
                {
                    run.Warnings.Add($"Capture {name} could not be saved: {e.Message}");
                }
                finally
                {
                    img.Dispose();
                }
            }

            var fileName = $"{run.RunId}.json.gz";
            var tmp = Path.Combine(outDir, fileName + ".tmp");
            using (var fs = File.Create(tmp))
            using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            using (var w = new Utf8JsonWriter(gz, new JsonWriterOptions { Indented = false }))
            {
                WriteRun(w, s, env, captures);
            }

            var final = Path.Combine(outDir, fileName);
            File.Move(tmp, final, overwrite: true);
            sawmill.Info($"PerfLab result written: {final}");
            return final;
        }
        catch (Exception e)
        {
            sawmill.Error($"PerfLab export failed: {e}");
            return null;
        }
    }

    private static void WriteRun(Utf8JsonWriter w, PerfRunSnapshot s, Dictionary<string, object?>? env,
        List<(string Name, string File, int W, int H, string Sha)> captures)
    {
        var run = s.Run;
        var freq = (double) Stopwatch.Frequency;
        w.WriteStartObject();
        w.WriteString("schema", Schema);
        w.WriteString("run_id", run.RunId);
        w.WriteString("session_id", run.SessionId);
        w.WriteNumber("repetition", run.Repetition);
        w.WriteString("created_utc", run.StartUtc.ToString("O"));

        w.WriteStartObject("collection");
        w.WriteString("source", "engine");
        w.WriteString("mode", s.Mode.ToString().ToLowerInvariant() + (s.OverheadAbFrames > 0 ? "-ab" : ""));
        if (s.OverheadAbFrames > 0)
            w.WriteNumber("overhead_ab_frames", s.OverheadAbFrames);
        w.WriteString("instrumentation_version", ClientPerfLab.InstrumentationVersion);
        w.WriteBoolean("prof_enabled", run.ProfEnabledDuringRun);
        w.WriteNumber("timestamp_frequency", Stopwatch.Frequency);
        w.WriteStartObject("counters");
        foreach (var (k, v) in s.Counters)
            w.WriteBoolean(k, v);
        w.WriteEndObject();
        w.WriteEndObject();

        w.WriteStartObject("build");
        w.WriteString("engine_version", typeof(ClientPerfLab).Assembly.GetName().Version?.ToString() ?? "");
        WriteNullable(w, "engine_commit", run.EngineCommit);
        WriteNullable(w, "engine_branch", run.EngineBranch);
        WriteNullable(w, "engine_archive_sha256", run.EngineArchiveSha256);
        WriteNullable(w, "build_label", run.BuildLabel);
        WriteNullable(w, "content_version", run.ContentVersion);
        WriteNullable(w, "content_commit", run.ContentCommit);
#if DEBUG
        w.WriteString("configuration", "Debug");
#elif TOOLS
        w.WriteString("configuration", "Tools");
#else
        w.WriteString("configuration", "Release");
#endif
        w.WriteEndObject();

        w.WriteStartObject("scenario");
        w.WriteString("id", run.ScenarioId);
        w.WriteNumber("version", run.ScenarioVersion);
        w.WriteString("config_sha256", run.ScenarioSha256);
        w.WriteString("load_type", run.Scenario?.LoadType ?? "");
        w.WriteNumber("seed", run.Scenario?.Seed ?? 0);
        w.WriteStartObject("params");
        foreach (var (k, v) in run.ScenarioParams.OrderBy(p => p.Key, StringComparer.Ordinal))
            w.WriteNumber(k, v);
        w.WriteEndObject();
        w.WriteEndObject();

        w.WritePropertyName("environment");
        JsonSerializer.Serialize(w, env ?? new Dictionary<string, object?>());

        w.WriteStartObject("graphics");
        foreach (var (k, v) in run.GraphicsSettings.OrderBy(p => p.Key, StringComparer.Ordinal))
            w.WriteString(k, v);
        w.WriteEndObject();

        w.WriteStartObject("engine_options");
        foreach (var (k, v) in run.EngineOptions.OrderBy(p => p.Key, StringComparer.Ordinal))
            w.WriteString(k, v);
        w.WriteEndObject();

        var measureFrames = 0;
        for (var i = 0; i < s.FrameCount; i++)
        {
            if (s.Frames[i].Phase == PerfPhase.Measure)
                measureFrames++;
        }

        w.WriteStartObject("timing");
        w.WriteNumber("warmup_s", run.WarmupSeconds);
        w.WriteNumber("measure_s", run.MeasureSeconds);
        w.WriteNumber("measure_start_tick", run.MeasureStartTicks);
        w.WriteNumber("measure_end_tick", run.MeasureEndTicks == 0 ? run.EndTicks : run.MeasureEndTicks);
        w.WriteNumber("actual_measure_s", ActualMeasureSeconds(s, freq));
        w.WriteNumber("setup_s", Math.Round(run.SetupSeconds, 3));
        w.WriteNumber("connect_to_ingame_ms", Math.Round(run.ConnectToInGameMs, 1));
        w.WriteNumber("process_start_to_first_frame_ms", run.ProcessStartToFirstFrameMs);
        w.WriteNumber("loading_total_ms", Math.Round(run.LoadingTimes.Sum(t => t.Ms), 1));
        w.WriteStartArray("loading_sections");
        foreach (var (name, ms) in run.LoadingTimes)
        {
            w.WriteStartObject();
            w.WriteString("name", name);
            w.WriteNumber("ms", Math.Round(ms, 2));
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();

        var complete = run.Errors.Count == 0 && measureFrames > 0;
        if (measureFrames == 0)
            run.Errors.Add("No frames recorded in the measurement phase.");
        w.WriteStartObject("status");
        w.WriteBoolean("complete", complete);
        w.WriteNumber("gpu_dropped_frames", run.GpuDroppedFrames);
        w.WriteStartArray("errors");
        foreach (var e in run.Errors)
            w.WriteStringValue(e);
        w.WriteEndArray();
        w.WriteStartArray("warnings");
        foreach (var e in run.Warnings)
            w.WriteStringValue(e);
        w.WriteEndArray();
        w.WriteEndObject();

        WriteFrames(w, s, freq);
        WriteSamples(w, s);
        WriteProfile(w, s);

        w.WriteStartArray("captures");
        foreach (var c in captures)
        {
            w.WriteStartObject();
            w.WriteString("name", c.Name);
            w.WriteString("file", c.File);
            w.WriteNumber("width", c.W);
            w.WriteNumber("height", c.H);
            w.WriteString("sha256", c.Sha);
            w.WriteEndObject();
        }

        w.WriteEndArray();

        WriteClientSummary(w, s);
        w.WriteEndObject();
    }

    private static double ActualMeasureSeconds(PerfRunSnapshot s, double freq)
    {
        long sum = 0;
        for (var i = 0; i < s.FrameCount; i++)
        {
            ref var f = ref s.Frames[i];
            if (f.Phase == PerfPhase.Measure && f.FrameUs > 0)
                sum += f.FrameUs;
        }

        return Math.Round(sum / 1e6, 4);
    }

    private static void WriteFrames(Utf8JsonWriter w, PerfRunSnapshot s, double freq)
    {
        var n = s.FrameCount;
        var f = s.Frames;
        var c = s.ClydeFrames;
        var t0 = n > 0 ? f[0].StartTicks : 0;

        w.WriteStartObject("frames");
        w.WriteNumber("count", n);
        w.WriteString("unit", "us");
        w.WriteStartObject("columns");

        Col(w, "t_us", n, i => (long) ((f[i].StartTicks - t0) * 1e6 / freq));
        Col(w, "phase", n, i => f[i].Phase);
        Col(w, "frame_us", n, i => f[i].FrameUs);
        Col(w, "work_us", n, i => f[i].WorkUs);
        Col(w, "input_us", n, i => f[i].InputUs);
        Col(w, "ticks_us", n, i => f[i].TicksUs);
        Col(w, "update_us", n, i => f[i].UpdateUs);
        Col(w, "render_us", n, i => f[i].RenderUs);
        Col(w, "tick_count", n, i => f[i].TickCount);
        Col(w, "instr_us", n, i => f[i].InstrUs);
        if (s.OverheadAbFrames > 0)
            Col(w, "variant", n, i => f[i].Variant);

        if (s.Mode != PerfCollectionMode.Frames)
        {
            Col(w, "gc0", n, i => f[i].Gc0);
            Col(w, "gc1", n, i => f[i].Gc1);
            Col(w, "gc2", n, i => f[i].Gc2);
            Col(w, "entities", n, i => f[i].Entities);
        }

        if (s.Counters.GetValueOrDefault("memory"))
        {
            Col(w, "alloc_main_bytes", n, i => f[i].AllocBytes);
            Col(w, "alloc_total_bytes", n, i => f[i].AllocTotalBytes);
        }

        if (s.Counters.GetValueOrDefault("gpu"))
        {
            Col(w, "gpu_us", n, i => f[i].GpuUs);
            Col(w, "gpu_lights_us", n, i => c[i].GpuLightsUs);
            Col(w, "gpu_world_us", n, i => c[i].GpuWorldUs);
            Col(w, "gpu_postworld_us", n, i => c[i].GpuPostWorldUs);
            Col(w, "gpu_ui_us", n, i => c[i].GpuUiUs);
        }

        if (s.Counters.GetValueOrDefault("clyde"))
        {
            Col(w, "gl_draw_calls", n, i => f[i].GlDrawCalls);
            Col(w, "clyde_draw_calls", n, i => f[i].ClydeDrawCalls);
            Col(w, "batches", n, i => f[i].Batches);
            Col(w, "batched_vertices", n, i => c[i].BatchedVertices);
            Col(w, "texture_switches", n, i => f[i].TextureSwitches);
            Col(w, "shader_switches", n, i => f[i].ShaderSwitches);
            Col(w, "lights", n, i => f[i].Lights);
            Col(w, "shadow_lights", n, i => f[i].ShadowLights);
            Col(w, "occluders", n, i => f[i].Occluders);
            Col(w, "sprites_drawn", n, i => f[i].Sprites);
            Col(w, "sprites_queried", n, i => c[i].SpritesQueried);
            Col(w, "sprite_projections_reused", n, i => c[i].SpriteProjectionsReused);
            Col(w, "sprite_projections_updated", n, i => c[i].SpriteProjectionsUpdated);
            Col(w, "sprite_parallel_jobs", n, i => c[i].SpriteParallelJobs);
            Col(w, "flushes", n, i => c[i].Flushes);
            Col(w, "vbo_bytes", n, i => c[i].VboBytes);
            Col(w, "ebo_bytes", n, i => c[i].EboBytes);
            Col(w, "brk_texture", n, i => c[i].BrkTexture);
            Col(w, "brk_shader", n, i => c[i].BrkShader);
            Col(w, "brk_primitive", n, i => c[i].BrkPrimitive);
            Col(w, "brk_screen_uv", n, i => c[i].BrkScreenUv);
            Col(w, "brk_state", n, i => c[i].BrkState);
            Col(w, "brk_buffer_full", n, i => c[i].BrkBufferFull);
            Col(w, "brk_immediate", n, i => c[i].BrkImmediate);
            Col(w, "occ_upload_bytes", n, i => c[i].OccUploadBytes);
            Col(w, "shadow_depth_draws", n, i => c[i].ShadowDepthDraws);
            Col(w, "screen_copies", n, i => c[i].ScreenCopies);
            Col(w, "screen_copy_pixels", n, i => c[i].ScreenCopyPixels);
            Col(w, "post_shader_sprites", n, i => c[i].PostShaderSprites);
            Col(w, "viewports", n, i => c[i].Viewports);
        }

        if (s.Counters.GetValueOrDefault("clyde_stages"))
        {
            Col(w, "sprite_query_us", n, i => c[i].SpriteQueryUs);
            Col(w, "sprite_snapshot_us", n, i => c[i].SpriteSnapshotUs);
            Col(w, "sprite_process_us", n, i => c[i].SpriteProcessUs);
            Col(w, "sprite_parallel_us", n, i => c[i].SpriteParallelUs);
            Col(w, "sprite_sort_us", n, i => c[i].SpriteSortUs);
            Col(w, "flush_us", n, i => c[i].FlushUs);
            Col(w, "occ_build_us", n, i => c[i].OccBuildUs);
            Col(w, "occ_upload_us", n, i => c[i].OccUploadUs);
            Col(w, "shadow_depth_us", n, i => c[i].ShadowDepthUs);
            Col(w, "fov_depth_us", n, i => c[i].FovDepthUs);
            Col(w, "screen_copy_us", n, i => c[i].ScreenCopyUs);
            Col(w, "post_shader_us", n, i => c[i].PostShaderUs);
            Col(w, "present_us", n, i => c[i].PresentUs);
            Col(w, "render_cpu_us", n, i => c[i].RenderCpuUs);
        }

        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteSamples(Utf8JsonWriter w, PerfRunSnapshot s)
    {
        var p = s.Samples;
        var n = p.Length;
        w.WriteStartObject("samples");
        w.WriteNumber("count", n);
        w.WriteNumber("interval_ms", s.SampleIntervalMs);
        w.WriteStartObject("columns");
        ColD(w, "t_s", n, i => Math.Round(p[i].TimeSeconds, 4));
        Col(w, "phase", n, i => p[i].Phase);
        Col(w, "working_set_bytes", n, i => p[i].WorkingSet);
        Col(w, "private_bytes", n, i => p[i].PrivateBytes);
        Col(w, "managed_heap_bytes", n, i => p[i].ManagedHeapBytes);
        Col(w, "managed_committed_bytes", n, i => p[i].ManagedCommittedBytes);
        Col(w, "total_allocated_bytes", n, i => p[i].TotalAllocatedBytes);
        ColD(w, "gc_pause_total_ms", n, i => Math.Round(p[i].GcPauseTotalMs, 3));
        Col(w, "gc0", n, i => p[i].Gc0);
        Col(w, "gc1", n, i => p[i].Gc1);
        Col(w, "gc2", n, i => p[i].Gc2);
        ColD(w, "cpu_total_ms", n, i => Math.Round(p[i].CpuTotalMs, 2));
        ColD(w, "cpu_main_thread_ms", n, i => Math.Round(p[i].CpuMainThreadMs, 2));
        Col(w, "thread_count", n, i => p[i].ThreadCount);
        Col(w, "net_rx_bytes", n, i => p[i].NetBytesReceived);
        Col(w, "net_tx_bytes", n, i => p[i].NetBytesSent);
        Col(w, "net_rx_packets", n, i => p[i].NetPacketsReceived);
        Col(w, "net_tx_packets", n, i => p[i].NetPacketsSent);
        Col(w, "rtt_ms", n, i => p[i].RttMs);
        Col(w, "entities", n, i => p[i].Entities);
        w.WriteEndObject();

        w.WriteStartArray("threads");
        foreach (var t in s.Threads)
        {
            w.WriteStartArray();
            w.WriteNumberValue(t.SampleIndex);
            w.WriteNumberValue(t.OsThreadId);
            w.WriteNumberValue(Math.Round(t.CpuMs, 2));
            w.WriteBooleanValue(t.IsMain);
            w.WriteEndArray();
        }

        w.WriteEndArray();
        w.WriteString("threads_layout", "[sample_index, os_thread_id, cpu_ms_in_interval, is_main]");
        w.WriteEndObject();
    }

    private static void WriteProfile(Utf8JsonWriter w, PerfRunSnapshot s)
    {
        if (s.Tree == null || s.TreeStrings == null)
        {
            w.WriteNull("profile");
            return;
        }

        var tree = s.Tree;
        w.WriteStartObject("profile");
        w.WriteString("source", "ProfManager");
        w.WriteNumber("frames_aggregated", tree.FramesAggregated);
        w.WriteNumber("frames_overwritten", tree.FramesOverwritten);
        w.WriteStartArray("nodes");
        var nodes = tree.Nodes;
        for (var i = 1; i < nodes.Length; i++)
        {
            var n = nodes[i];
            w.WriteStartObject();
            w.WriteNumber("id", i);
            w.WriteNumber("parent", n.Parent);
            w.WriteString("name", s.TreeStrings.GetValueOrDefault(n.StringId, "?"));
            w.WriteBoolean("group", n.IsGroup);
            w.WriteNumber("depth", n.Depth);
            w.WriteNumber("total_ms", Math.Round(n.TotalSeconds * 1000, 4));
            w.WriteNumber("count", n.Count);
            w.WriteNumber("alloc_bytes", n.TotalAlloc);
            w.WriteNumber("max_frame_ms", Math.Round(n.MaxFrameSeconds * 1000, 4));
            if (n.ValueCount > 0)
                w.WriteNumber("value_avg", Math.Round(n.ValueSum / (double) n.ValueCount, 3));
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("spikes");
        foreach (var (frame, entries) in tree.Spikes)
        {
            w.WriteStartObject();
            w.WriteNumber("frame", frame);
            w.WriteStartArray("entries");
            foreach (var e in entries)
            {
                w.WriteStartArray();
                w.WriteNumberValue(e.Node);
                w.WriteNumberValue(Math.Round(e.Ms, 4));
                w.WriteEndArray();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>
    /// Informational local summary (the platform recomputes everything from raw frames using the same definitions).
    /// </summary>
    private static void WriteClientSummary(Utf8JsonWriter w, PerfRunSnapshot s)
    {
        var times = new List<double>();
        for (var i = 0; i < s.FrameCount; i++)
        {
            ref var f = ref s.Frames[i];
            if (f.Phase == PerfPhase.Measure && f.FrameUs > 0)
                times.Add(f.FrameUs / 1000.0);
        }

        w.WriteStartObject("client_summary");
        if (times.Count == 0)
        {
            w.WriteEndObject();
            return;
        }

        var sum = times.Sum();
        times.Sort();
        var slow = Math.Max(1, (int) Math.Ceiling(times.Count * 0.01));
        var slowAvg = times.Skip(times.Count - slow).Average();
        w.WriteNumber("frames", times.Count);
        w.WriteNumber("avg_fps", Math.Round(times.Count / (sum / 1000), 2));
        w.WriteNumber("p50_ms", Math.Round(Percentile(times, 0.50), 4));
        w.WriteNumber("p99_ms", Math.Round(Percentile(times, 0.99), 4));
        w.WriteNumber("low1_fps", Math.Round(1000 / slowAvg, 2));
        w.WriteEndObject();
    }

    /// <summary>Linear interpolation between closest ranks (Hyndman–Fan type 7) on a sorted list.</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0)
            return double.NaN;
        var h = (sorted.Count - 1) * p;
        var lo = (int) Math.Floor(h);
        var hi = Math.Min(sorted.Count - 1, lo + 1);
        return sorted[lo] + (h - lo) * (sorted[hi] - sorted[lo]);
    }

    private static void Col(Utf8JsonWriter w, string name, int n, Func<int, long> get)
    {
        w.WriteStartArray(name);
        for (var i = 0; i < n; i++)
            w.WriteNumberValue(get(i));
        w.WriteEndArray();
    }

    private static void ColD(Utf8JsonWriter w, string name, int n, Func<int, double> get)
    {
        w.WriteStartArray(name);
        for (var i = 0; i < n; i++)
            w.WriteNumberValue(get(i));
        w.WriteEndArray();
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, string value)
    {
        if (string.IsNullOrEmpty(value))
            w.WriteNull(name);
        else
            w.WriteString(name, value);
    }
}
