using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Robust.Client.PerfLab;

/// <summary>
/// Benchmark scenario definition (JSON, schema "rucm.perf.scenario/1"). See docs/scenario-format.md.
/// </summary>
public sealed class PerfScenario
{
    [JsonPropertyName("schema")] public string Schema { get; set; } = "rucm.perf.scenario/1";
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("load_type")] public string LoadType { get; set; } = "";
    [JsonPropertyName("seed")] public int Seed { get; set; } = 1;
    [JsonPropertyName("warmup_s")] public float WarmupSeconds { get; set; } = 15;
    [JsonPropertyName("measure_s")] public float MeasureSeconds { get; set; } = 120;

    /// <summary>Maximum time allowed for setup before the run is aborted as failed.</summary>
    [JsonPropertyName("setup_timeout_s")] public float SetupTimeoutSeconds { get; set; } = 180;

    /// <summary>Scalable parameters (sprites, grids, occluders, lights, ...). Overridable with perf.params.</summary>
    [JsonPropertyName("params")] public Dictionary<string, double> Params { get; set; } = new();

    /// <summary>Server cvars the runner must apply when launching the reference server (informational for the client).</summary>
    [JsonPropertyName("server_cvars")] public Dictionary<string, string> ServerCvars { get; set; } = new();

    /// <summary>Client cvars applied by the runner on launch (resolution, vsync, fps cap...).</summary>
    [JsonPropertyName("client_cvars")] public Dictionary<string, string> ClientCvars { get; set; } = new();

    [JsonPropertyName("setup")] public List<PerfScenarioStep> Setup { get; set; } = new();

    [JsonPropertyName("camera")] public PerfScenarioCamera Camera { get; set; } = new();

    /// <summary>
    /// Client console commands repeated with the period of the last entry during warmup and measurement (time
    /// relative to warmup start), e.g. <c>incmd MoveRight Down</c> for predicted player input. Measurement branch.
    /// </summary>
    [JsonPropertyName("input_loop")] public List<PerfInputKeyframe> InputLoop { get; set; } = new();

    [JsonIgnore] public string ConfigSha256 { get; private set; } = "";
    [JsonIgnore] public string SourcePath { get; private set; } = "";

    public static PerfScenario Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var scenario = JsonSerializer.Deserialize<PerfScenario>(bytes, new JsonSerializerOptions
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidDataException("Empty scenario file");

        if (string.IsNullOrWhiteSpace(scenario.Id))
            throw new InvalidDataException("Scenario has no id");
        if (scenario.Schema != "rucm.perf.scenario/1")
            throw new InvalidDataException($"Unsupported scenario schema '{scenario.Schema}'");

        scenario.ConfigSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        scenario.SourcePath = path;
        return scenario;
    }

    /// <summary>Apply "a=1;b=2" overrides. Returns the list of errors (unknown names / bad numbers).</summary>
    public List<string> ApplyParamOverrides(string overrides)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(overrides))
            return errors;

        foreach (var part in overrides.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                errors.Add($"Malformed parameter override '{part}'");
                continue;
            }

            var name = part[..eq].Trim();
            var valueStr = part[(eq + 1)..].Trim();
            if (!Params.ContainsKey(name))
            {
                errors.Add($"Unknown scenario parameter '{name}'");
                continue;
            }

            if (!double.TryParse(valueStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                errors.Add($"Parameter '{name}' value '{valueStr}' is not a number");
                continue;
            }

            Params[name] = value;
        }

        return errors;
    }

    public double Param(string name, double fallback = 0) => Params.TryGetValue(name, out var v) ? v : fallback;
}

/// <summary>
/// One setup step. Exactly one action field is set.
/// </summary>
public sealed class PerfScenarioStep
{
    /// <summary>Console command executed on the server (forwarded through the client console).</summary>
    [JsonPropertyName("server")] public string? Server { get; set; }

    /// <summary>Console command executed locally on the client.</summary>
    [JsonPropertyName("client")] public string? Client { get; set; }

    /// <summary>Wait this many seconds.</summary>
    [JsonPropertyName("wait_s")] public float? WaitSeconds { get; set; }

    /// <summary>Wait until the local player is attached to an entity (optionally on a given map).</summary>
    [JsonPropertyName("wait_attached")] public bool? WaitAttached { get; set; }

    /// <summary>Wait until the local client sees at least this many entities (or the parameter named in wait_entities_param).</summary>
    [JsonPropertyName("wait_entities")] public int? WaitEntities { get; set; }

    /// <summary>Generator: deterministic placement of N spawns (N from a scenario parameter).</summary>
    [JsonPropertyName("place")] public PerfScenarioPlacement? Place { get; set; }

    /// <summary>Optional timeout for waits, seconds.</summary>
    [JsonPropertyName("timeout_s")] public float TimeoutSeconds { get; set; } = 60;
}

/// <summary>
/// Places <c>count</c> instances (taken from scenario parameter <see cref="CountParam"/>) using a seeded layout.
/// Every instance results in a server command built from <see cref="Command"/> with placeholders
/// {proto}, {x}, {y}, {i}, {map}.
/// </summary>
public sealed class PerfScenarioPlacement
{
    [JsonPropertyName("count_param")] public string CountParam { get; set; } = "";
    [JsonPropertyName("proto")] public string Proto { get; set; } = "";

    /// <summary>Command template, default "spawn {proto} {x} {y}".</summary>
    [JsonPropertyName("command")] public string Command { get; set; } = "spawn {proto} {x} {y}";

    /// <summary>Layout: "grid" (row-major, uniform spacing) or "random" (seeded uniform in area).</summary>
    [JsonPropertyName("layout")] public string Layout { get; set; } = "grid";
    [JsonPropertyName("origin_x")] public float OriginX { get; set; }
    [JsonPropertyName("origin_y")] public float OriginY { get; set; }
    [JsonPropertyName("width")] public float Width { get; set; } = 32;
    [JsonPropertyName("height")] public float Height { get; set; } = 32;

    /// <summary>Grid layout: spacing between instances. 0 = derive from area and count.</summary>
    [JsonPropertyName("spacing")] public float Spacing { get; set; }

    /// <summary>Round coordinates to integers (for commands that parse floats with the server's culture).</summary>
    [JsonPropertyName("snap")] public bool Snap { get; set; }

    /// <summary>Commands sent per frame (throttle so the server/network is not flooded).</summary>
    [JsonPropertyName("per_frame")] public int PerFrame { get; set; } = 20;
}

public sealed class PerfScenarioCamera
{
    /// <summary>Map coordinates of the camera keyframes. Linear interpolation, time relative to warmup start.</summary>
    [JsonPropertyName("keyframes")] public List<PerfCameraKeyframe> Keyframes { get; set; } = new();

    /// <summary>When true the path repeats with the period of the last keyframe time.</summary>
    [JsonPropertyName("loop")] public bool Loop { get; set; }

    /// <summary>When false, the camera is not overridden (follows the attached entity).</summary>
    [JsonPropertyName("override")] public bool Override { get; set; } = true;
}

public sealed class PerfInputKeyframe
{
    [JsonPropertyName("t")] public float T { get; set; }
    [JsonPropertyName("client")] public string Client { get; set; } = "";
}

public sealed class PerfCameraKeyframe
{
    [JsonPropertyName("t")] public float T { get; set; }
    [JsonPropertyName("x")] public float X { get; set; }
    [JsonPropertyName("y")] public float Y { get; set; }
    [JsonPropertyName("zoom")] public float Zoom { get; set; } = 1;
}

/// <summary>Deterministic layout generation (pure function of scenario + parameters, unit-tested).</summary>
public static class PerfPlacement
{
    public static List<(float X, float Y)> Generate(PerfScenarioPlacement p, int count, int seed)
    {
        var result = new List<(float, float)>(Math.Max(0, count));
        if (count <= 0)
            return result;

        if (p.Layout == "random")
        {
            // System.Random with an explicit seed is deterministic across runs of the same .NET major version.
            // We use our own xorshift to be independent of the runtime implementation.
            var state = (uint) seed * 2654435761u ^ 0x9E3779B9u;
            if (state == 0) state = 1;
            for (var i = 0; i < count; i++)
            {
                var x = p.OriginX + Next01(ref state) * p.Width;
                var y = p.OriginY + Next01(ref state) * p.Height;
                result.Add((Round(x), Round(y)));
            }

            return result;
        }

        // grid
        var spacing = p.Spacing;
        int cols;
        if (spacing <= 0)
        {
            cols = Math.Max(1, (int) Math.Ceiling(Math.Sqrt(count * (double) p.Width / Math.Max(0.001, p.Height))));
            spacing = p.Width / cols;
        }
        else
        {
            cols = Math.Max(1, (int) Math.Floor(p.Width / spacing));
        }

        for (var i = 0; i < count; i++)
        {
            var cx = i % cols;
            var cy = i / cols;
            result.Add((Round(p.OriginX + (cx + 0.5f) * spacing), Round(p.OriginY + (cy + 0.5f) * spacing)));
        }

        return result;

        static float Next01(ref uint s)
        {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            return (s & 0xFFFFFF) / (float) 0x1000000;
        }

        float Round(float v) => p.Snap ? MathF.Round(v) : MathF.Round(v * 100) / 100;
    }

    public static string Format(string template, string proto, float x, float y, int i)
    {
        return template
            .Replace("{proto}", proto)
            .Replace("{x}", x.ToString("0.##", CultureInfo.InvariantCulture))
            .Replace("{y}", y.ToString("0.##", CultureInfo.InvariantCulture))
            .Replace("{i}", i.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Camera position at time t (seconds since warmup start).</summary>
    public static (float X, float Y, float Zoom) CameraAt(PerfScenarioCamera cam, double t)
    {
        var k = cam.Keyframes;
        if (k.Count == 0)
            return (0, 0, 1);
        if (k.Count == 1)
            return (k[0].X, k[0].Y, k[0].Zoom);

        var end = k[^1].T;
        if (cam.Loop && end > 0)
            t %= end;

        if (t <= k[0].T)
            return (k[0].X, k[0].Y, k[0].Zoom);
        for (var i = 1; i < k.Count; i++)
        {
            if (t <= k[i].T)
            {
                var a = k[i - 1];
                var b = k[i];
                var f = (float) ((t - a.T) / Math.Max(1e-6, b.T - a.T));
                return (a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f, a.Zoom + (b.Zoom - a.Zoom) * f);
            }
        }

        return (k[^1].X, k[^1].Y, k[^1].Zoom);
    }
}
