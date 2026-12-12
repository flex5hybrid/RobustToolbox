using System;
using System.Numerics;
using System.Collections.Generic;
using System.Diagnostics;
using Stopwatch = System.Diagnostics.Stopwatch;
using Robust.Client.Timing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Robust.Client.Physics;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.UnitTesting;

namespace Robust.Benchmarks.SimBench;

/// <summary>
/// Client simulation benchmark ("simbench").
/// Runs an in-process headless server and client connected through the integration net manager (messages are
/// really serialized and deserialized). Server and client are ticked in lockstep; the client's frame phases are
/// timed from inside the client's game loop thread:
///   input  = network receive + MsgState deserialization (GameController.Input)
///   tick   = GameController.Tick (state apply, prediction reset, re-prediction, entity system tick)
///   update = GameController.Update (frame update of entity systems)
/// Usage: Robust.Benchmarks simbench --scenario name [--key value ...] --out results.jsonl
/// </summary>
public sealed class SimBenchHarness : RobustIntegrationTest
{
    public static int Run(string[] args)
    {
        var opts = ParseArgs(args);
        if (opts.TryGetValue("affinity", out var aff))
        {
            // Pin the benchmark (server, client and worker threads) to a fixed set of logical CPUs.
            Process.GetCurrentProcess().ProcessorAffinity = (IntPtr)Convert.ToInt64(aff, 16);
        }
        var harness = new SimBenchHarness();
        try
        {
            try
            {
                harness.Execute(opts).GetAwaiter().GetResult();
            }
            finally
            {
                harness.OneTimeTearDown().GetAwaiter().GetResult();
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--"))
                continue;
            var key = a[2..];
            var val = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "true";
            if (key is "cvar" or "scvar" && d.TryGetValue(key, out var prev))
                val = prev + ";" + val;
            d[key] = val;
        }
        return d;
    }

    private static int I(Dictionary<string, string> o, string k, int def)
        => o.TryGetValue(k, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : def;

    private static float F(Dictionary<string, string> o, string k, float def)
        => o.TryGetValue(k, out var v) ? float.Parse(v, CultureInfo.InvariantCulture) : def;

    private static bool B(Dictionary<string, string> o, string k, bool def)
        => o.TryGetValue(k, out var v) ? v is "1" or "true" : def;

    /// <summary>Named scenario presets. Individual keys can override any value.</summary>
    private static void ApplyPreset(string name, Dictionary<string, string> o)
    {
        void Def(string k, string v)
        {
            if (!o.ContainsKey(k))
                o[k] = v;
        }

        switch (name)
        {
            case "idle":
                Def("entities", "1000");
                break;
            case "static-1k": Def("entities", "1000"); Def("movers", "50"); break;
            case "static-3k": Def("entities", "3000"); Def("movers", "150"); break;
            case "static-5k": Def("entities", "5000"); Def("movers", "250"); break;
            case "static-10k": Def("entities", "10000"); Def("movers", "500"); break;
            case "movers":
                Def("entities", "5000"); Def("movers", "2000");
                break;
            case "spawn-churn":
                Def("entities", "3000"); Def("spawn_churn", "40");
                break;
            case "comp-churn":
                Def("entities", "3000"); Def("comp_churn", "200"); Def("data_dirty", "300");
                break;
            case "events":
                Def("entities", "3000"); Def("events", "5000"); Def("broadcast_events", "2000");
                break;
            case "physics":
                Def("entities", "1000"); Def("bodies", "1500");
                break;
            case "physics-predicted":
                Def("entities", "1000"); Def("bodies", "600"); Def("predict_bodies", "1");
                break;
            case "hierarchy":
                Def("entities", "1000"); Def("hier_roots", "100"); Def("hier_depth", "4"); Def("hier_fanout", "2");
                break;
            case "state-heavy":
                Def("entities", "5000"); Def("movers", "1500"); Def("data_dirty", "1500"); Def("comp_churn", "100");
                break;
            case "prediction":
                Def("entities", "3000"); Def("movers", "300"); Def("pred_dirty", "300"); Def("client_scans", "4");
                Def("lag", "0.15");
                break;
            case "high-latency":
                Def("entities", "3000"); Def("movers", "300"); Def("pred_dirty", "100"); Def("client_scans", "2");
                Def("lag", "0.35");
                break;
            case "catchup":
                // The client falls behind and has to apply several states at once.
                Def("entities", "3000"); Def("movers", "300"); Def("data_dirty", "200"); Def("pred_dirty", "100");
                Def("catchup_every", "30"); Def("catchup_ticks", "4"); Def("lag", "0.1");
                break;
            case "insurgency":
                // Approximation of a busy RuCM round as seen by one client: ~6k entities in range, many moving mobs and
                // projectiles, frequent state changes, predicted local interactions, ~120 ms ping.
                Def("entities", "6000"); Def("movers", "600"); Def("data_dirty", "400"); Def("comp_churn", "60");
                Def("spawn_churn", "6"); Def("hier_roots", "80"); Def("hier_depth", "2"); Def("hier_fanout", "3");
                Def("bodies", "300"); Def("pred_dirty", "60"); Def("events", "1500"); Def("broadcast_events", "200");
                Def("client_scans", "3"); Def("lag", "0.12");
                break;
            default:
                if (name != "custom")
                    throw new ArgumentException($"Unknown scenario {name}");
                break;
        }
    }

    private sealed class LoopProbe
    {
        public long InStart, InEnd, TickEnd, UpdEnd;
        public long AllocStart, AllocIn, AllocTick;
        public readonly List<long> AllocInput = new(), AllocTickPhase = new();
        public readonly List<double> Input = new(), Tick = new(), Update = new(), Total = new();
        public readonly List<long> Alloc = new();
        public readonly List<int> Applied = new(), Predicted = new();
        public bool Recording;
        public Action? SampleTick;
        public uint LastProcessed;
        public uint CurTickAfter;
        public IClientGameTiming Timing = default!;

        public void PreInput(object? s, FrameEventArgs e)
        {
            InStart = Stopwatch.GetTimestamp();
            AllocStart = GC.GetAllocatedBytesForCurrentThread();
            LastProcessed = Timing.LastProcessedTick.Value;
        }

        public void PostInput(object? s, FrameEventArgs e)
        {
            InEnd = Stopwatch.GetTimestamp();
            AllocIn = GC.GetAllocatedBytesForCurrentThread();
        }

        public void PostTick(object? s, FrameEventArgs e)
        {
            TickEnd = Stopwatch.GetTimestamp();
            AllocTick = GC.GetAllocatedBytesForCurrentThread();
            CurTickAfter = Timing.CurTick.Value;
            SampleTick?.Invoke();
        }

        public void PostUpdate(object? s, FrameEventArgs e)
        {
            UpdEnd = Stopwatch.GetTimestamp();
            if (!Recording)
                return;
            var alloc = GC.GetAllocatedBytesForCurrentThread() - AllocStart;
            var f = 1000.0 / Stopwatch.Frequency;
            Input.Add((InEnd - InStart) * f);
            Tick.Add((TickEnd - InEnd) * f);
            Update.Add((UpdEnd - TickEnd) * f);
            Total.Add((UpdEnd - InStart) * f);
            Alloc.Add(alloc);
            AllocInput.Add(AllocIn - AllocStart);
            AllocTickPhase.Add(AllocTick - AllocIn);
            Applied.Add((int)(Timing.LastProcessedTick.Value - LastProcessed));
            Predicted.Add((int)(CurTickAfter - Timing.LastProcessedTick.Value));
        }
    }

    private static void InstallProbe(object integrationInstance, LoopProbe probe)
    {
        var instType = typeof(RobustIntegrationTest).GetNestedType("IntegrationInstance", BindingFlags.NonPublic | BindingFlags.Public)!;
        var loopField = instType.GetField("GameLoop", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var loop = loopField.GetValue(integrationInstance)!;
        var loopType = loop.GetType();

        Delegate? Get(string name) => (Delegate?)loopType.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(loop);
        void Set(string name, Delegate? d) => loopType.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(loop, d);

        Set("Input", Delegate.Combine(new EventHandler<FrameEventArgs>(probe.PreInput), Get("Input"), new EventHandler<FrameEventArgs>(probe.PostInput)));
        Set("Tick", Delegate.Combine(Get("Tick"), new EventHandler<FrameEventArgs>(probe.PostTick)));
        Set("Update", Delegate.Combine(Get("Update"), new EventHandler<FrameEventArgs>(probe.PostUpdate)));
    }

    private async Task Execute(Dictionary<string, string> o)
    {
        var scenario = o.TryGetValue("scenario", out var sc) ? sc : "custom";
        ApplyPreset(scenario, o);

        var cfg = new SimBenchConfig
        {
            Entities = I(o, "entities", 1000),
            Movers = I(o, "movers", 0),
            HierRoots = I(o, "hier_roots", 0),
            HierDepth = I(o, "hier_depth", 0),
            HierFanout = I(o, "hier_fanout", 1),
            Bodies = I(o, "bodies", 0),
            PredictBodies = B(o, "predict_bodies", false),
            DataDirty = I(o, "data_dirty", 0),
            CompChurn = I(o, "comp_churn", 0),
            SpawnChurn = I(o, "spawn_churn", 0),
            PredDirty = I(o, "pred_dirty", 0),
            Events = I(o, "events", 0),
            BroadcastEvents = I(o, "broadcast_events", 0),
            ClientScans = I(o, "client_scans", 0),
            Area = F(o, "area", 100f),
        };
        SimBenchConfig.Current = cfg;

        var warmup = I(o, "warmup", 150);
        var ticks = I(o, "ticks", 900);
        var tickrate = I(o, "tickrate", 30);
        var lag = F(o, "lag", 0f);
        var pvs = B(o, "pvs", false);
        var catchupEvery = I(o, "catchup_every", 0);
        var catchupTicks = I(o, "catchup_ticks", 0);
        var variant = o.TryGetValue("variant", out var vv) ? vv : "default";
        var rep = I(o, "rep", 0);
        var outPath = o.TryGetValue("out", out var op) ? op : null;
        var rawDir = o.TryGetValue("raw", out var rd) ? rd : null;

        var clientCVars = new List<(string, string)>();
        if (o.TryGetValue("cvar", out var cv))
        {
            foreach (var pair in cv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                clientCVars.Add((pair[..eq], pair[(eq + 1)..]));
            }
        }

        ProgramShared.PathOffset = o.TryGetValue("path_offset", out var po) ? po : "";
        var sOpts = new ServerIntegrationOptions { Pool = false, FailureLogLevel = null };
        var cOpts = new ClientIntegrationOptions { Pool = false, FailureLogLevel = null };
        sOpts.CVarOverrides[CVars.NetTickrate.Name] = tickrate.ToString();
        sOpts.CVarOverrides[CVars.NetPVS.Name] = pvs.ToString();
        sOpts.CVarOverrides[CVars.NetPvsPriorityRange.Name] = "200";
        sOpts.CVarOverrides[CVars.NetMaxUpdateRange.Name] = "200";
        sOpts.CVarOverrides["net.pvs_entity_budget"] = "100000";
        sOpts.CVarOverrides["net.pvs_entity_enter_budget"] = "100000";
        foreach (var (k, v) in clientCVars)
            cOpts.CVarOverrides[k] = v;
        if (o.TryGetValue("scvar", out var scv))
        {
            foreach (var pair in scv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                sOpts.CVarOverrides[pair[..eq]] = pair[(eq + 1)..];
            }
        }

        var server = StartServer(sOpts);
        var client = StartClient(cOpts);
        await Task.WhenAll(client.WaitIdleAsync(), server.WaitIdleAsync());

        var sEnt = server.ResolveDependency<IEntityManager>();
        var cEnt = client.ResolveDependency<IEntityManager>();
        var sPlayers = server.ResolveDependency<ISharedPlayerManager>();
        var cCfg = client.ResolveDependency<IConfigurationManager>();

        // Populate the world before the client connects (it receives it in its first full state).
        EntityUid player = default;
        await server.WaitPost(() =>
        {
            var mapUid = sEnt.System<SharedMapSystem>().CreateMap(out var mapId);
            sEnt.System<SimBenchServerSystem>().Populate(mapId, mapUid);
            player = sEnt.Spawn(null, new MapCoordinates(default, mapId));
        });

        var netMan = client.ResolveDependency<IClientNetManager>();
        client.SetConnectTarget(server);
        await client.WaitPost(() => netMan.ClientConnect(null!, 0, null!));
        for (var i = 0; i < 10; i++)
        {
            await server.WaitRunTicks(1);
            await client.WaitRunTicks(1);
        }

        await server.WaitPost(() =>
        {
            var session = sPlayers.Sessions.First();
            sPlayers.JoinGame(session);
            sPlayers.SetAttachedEntity(session, player);
        });

        // Client side settings that integration tests force after construction.
        await client.WaitPost(() =>
        {
            // Integration instances force the lag bias to 0 after applying overrides; restore the requested value.
            // Other client cvars were applied as overrides before startup.
            cCfg.SetCVar(CVars.NetPredictLagBias, lag);
            foreach (var (key, expected) in clientCVars)
            {
                if (bool.TryParse(expected, out var enabled) && !Equals(cCfg.GetCVar(key), enabled))
                    throw new InvalidOperationException($"Ineffective SimBench override {key}={expected}");
            }
        });

        for (var i = 0; i < 30; i++)
        {
            await server.WaitRunTicks(1);
            await client.WaitRunTicks(1);
        }

        if (cfg.PredictBodies)
        {
            await client.WaitPost(() =>
            {
                var phys = cEnt.System<PhysicsSystem>();
                var q = cEnt.EntityQueryEnumerator<PhysicsComponent, SimBenchDataComponent>();
                while (q.MoveNext(out var uid, out _, out _))
                    phys.UpdateIsPredicted(uid);
            });
        }

        var probe = new LoopProbe { Timing = client.ResolveDependency<IClientGameTiming>() };
        await client.WaitPost(() => InstallProbe(client, probe));

        // Count applied, uncompressed state only. The UDP relay measures actual traffic separately.
        long stateBytes = 0, stateEntities = 0, stateSpan = 0, stateCount = 0, fullCount = 0;
        await client.WaitPost(() =>
        {
            client.ResolveDependency<Robust.Client.GameStates.IClientGameStateManager>().GameStateApplied += args =>
            {
                if (!probe.Recording)
                    return;
                var state = args.AppliedState;
                stateCount++;
                stateBytes += state.PayloadSize;
                stateEntities += state.EntityStates.Span.Length;
                if (state.FromSequence.Value == 0)
                    fullCount++;
                else
                    stateSpan += state.ToSequence.Value - state.FromSequence.Value;
            };
        });

        var gc0 = new int[3];
        var gc1 = new int[3];
        var sw = new Stopwatch();
        using var process = Process.GetCurrentProcess();
        double? serverCpu = null, clientCpu = null;
        var cpuStart = TimeSpan.Zero;

        // Warmup + measurement in lockstep. In catch-up mode the server occasionally runs several ticks while the
        // client is stalled, so the client must apply multiple states in one tick.
        var total = checked(warmup + ticks);
        var minSeconds = I(o, "min-seconds", 0);
        var nextSample = 0d;
        var samples = new List<object>();
        // Wall time of one server tick as seen by the harness (includes the integration instance hand-off, which is
        // the same for every variant). In-process the server shares the process-wide SimOptions with the client.
        var serverStep = new List<double>();
        var cEntityCount = 0;
        for (var i = 0; i < total || sw.Elapsed.TotalSeconds < minSeconds; i++)
        {
            if (i == warmup)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                for (var g = 0; g < 3; g++)
                    gc0[g] = GC.CollectionCount(g);
                await server.WaitPost(() => serverCpu = ThreadCpuMs());
                await client.WaitPost(() => clientCpu = ThreadCpuMs());
                probe.Recording = true;
                sw.Start();
                cpuStart = process.TotalProcessorTime;
            }

            var serverTicks = catchupEvery > 0 && i % catchupEvery == 0 ? 1 + catchupTicks : 1;
            var serverStart = Stopwatch.GetTimestamp();
            await server.WaitRunTicks(serverTicks);
            if (probe.Recording)
                serverStep.Add(Stopwatch.GetElapsedTime(serverStart).TotalMilliseconds / serverTicks);
            await client.WaitRunTicks(1);
            if (minSeconds > 0 && probe.Recording && sw.Elapsed.TotalSeconds >= nextSample)
            {
                process.Refresh();
                samples.Add(new
                {
                    seconds = sw.Elapsed.TotalSeconds,
                    ticks = probe.Tick.Count,
                    rss = process.WorkingSet64,
                    heap = GC.GetTotalMemory(false),
                    gen2 = GC.CollectionCount(2) - gc0[2],
                    lastProcessed = probe.Timing.LastProcessedTick.Value,
                });
                nextSample += 10;
            }
        }

        probe.Recording = false;
        sw.Stop();
        var cpuElapsed = process.TotalProcessorTime - cpuStart;
        await client.WaitPost(() => clientCpu = ThreadCpuMs() - clientCpu);
        await server.WaitPost(() => serverCpu = ThreadCpuMs() - serverCpu);
        process.Refresh();
        var workingSet = process.WorkingSet64;
        for (var g = 0; g < 3; g++)
            gc1[g] = GC.CollectionCount(g);

        // Settle: with the server paused, let the client apply every state up to the server's last tick so the
        // fingerprint does not depend on whether the final state message arrived before the last client tick.
        uint serverTick = 0;
        await server.WaitPost(() => serverTick = server.ResolveDependency<IGameTiming>().CurTick.Value);
        var settleTicks = 0;
        while (settleTicks < 60 && probe.Timing.LastProcessedTick.Value + 1 < serverTick)
        {
            await client.WaitRunTicks(1);
            settleTicks++;
        }

        await client.WaitPost(() => cEntityCount = cEnt.EntityCount);

        // Equivalence fingerprints: the client's final simulation state and the results of spatial queries.
        // These must be identical between engine variants that claim to preserve simulation results.
        ulong stateHash = 0, lookupHash = 0;
        await client.WaitPost(() => (stateHash, lookupHash) = Fingerprint(cEnt));
        // Keep the original post-FrameUpdate hashes. For R3, also sample the same
        // simulation boundary before interpolation and the actual rendered positions.
        // This extra tick is outside the measurement and only used for equivalence.
        var lagAtFingerprint = (long)serverTick - 1 - probe.Timing.LastProcessedTick.Value;
        var boundary = new Dictionary<string, object>();
        if (B(o, "boundary", false))
        {
            await server.WaitRunTicks(1);
            await server.WaitPost(() => serverTick = server.ResolveDependency<IGameTiming>().CurTick.Value);
            probe.SampleTick = () =>
            {
                if (probe.Timing.LastProcessedTick.Value + 1 != serverTick)
                    return;
                var before = Fingerprint(cEnt);
                boundary["tick"] = serverTick - 1;
                boundary["simulation"] = before.State.ToString("x16");
                boundary["lookup"] = before.Lookup.ToString("x16");
            };
            for (var i = 0; i < 60 && boundary.Count == 0; i++)
                await client.WaitRunTicks(1);
            probe.SampleTick = null;
            if (boundary.Count == 0)
                throw new InvalidOperationException("Client did not reach the verification tick");
            await client.WaitPost(() =>
            {
                var sys = cEnt.System<Robust.Client.GameObjects.TransformSystem>();
                // Resolve the optional R3 reader once, so this same harness builds against 297.
                var readPose = sys.GetType().GetMethod("GetRenderWorldPositionRotation", [typeof(TransformComponent)])?
                    .CreateDelegate<Func<TransformComponent, (Vector2, Angle)>>(sys);
                boundary["visual"] = Fingerprint(cEnt, readPose).State.ToString("x16");
            });
        }
        var sEntityCount = 0;
        await server.WaitPost(() => sEntityCount = sEnt.EntityCount);

        // Retained managed heap of the whole process (server + client) after a full blocking collection.
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        var heapAfter = GC.GetTotalMemory(true);

        var result = new Dictionary<string, object?>
        {
            ["schema"] = "rucm.simbench/1",
            ["scenario"] = scenario,
            ["variant"] = variant,
            ["rep"] = rep,
            ["timestamp"] = DateTime.UtcNow.ToString("O"),
            ["params"] = o.Where(p => p.Key is not ("out" or "raw" or "variant" or "rep" or "scenario"))
                .ToDictionary(p => p.Key, p => p.Value),
            ["sim_options"] = ReadSimOptions(client.ResolveDependency<Robust.Shared.Profiling.ProfManager>()),
            ["state_hash"] = stateHash.ToString("x16"),
            ["settle_ticks"] = settleTicks,
            ["fingerprint_lag"] = lagAtFingerprint,
            ["boundary"] = boundary,
            ["lookup_hash"] = lookupHash.ToString("x16"),
            ["ticks"] = probe.Tick.Count,
            ["client_entities"] = cEntityCount,
            ["server_entities"] = sEntityCount,
            ["input_ms"] = Summary(probe.Input),
            ["tick_ms"] = Summary(probe.Tick),
            ["update_ms"] = Summary(probe.Update),
            ["total_ms"] = Summary(probe.Total),
            ["server_step_ms"] = Summary(serverStep),
            ["alloc_bytes_per_tick"] = probe.Alloc.Average(),
            ["alloc_input_bytes_per_tick"] = probe.AllocInput.Average(),
            ["alloc_tick_bytes_per_tick"] = probe.AllocTickPhase.Average(),
            ["alloc_bytes_p99"] = Percentile(probe.Alloc.Select(a => (double)a).OrderBy(a => a).ToArray(), 0.99),
            ["heap_after_bytes"] = heapAfter,
            ["gc_gen0"] = gc1[0] - gc0[0],
            ["gc_gen1"] = gc1[1] - gc0[1],
            ["gc_gen2"] = gc1[2] - gc0[2],
            ["applied_mean"] = probe.Applied.Average(),
            ["predicted_ticks_mean"] = probe.Predicted.Average(),
            ["wall_s"] = sw.Elapsed.TotalSeconds,
            ["stability"] = samples,
            ["applied_states"] = stateCount,
            ["applied_full"] = fullCount,
            ["applied_payload_bytes"] = stateBytes,
            ["applied_entity_states"] = stateEntities,
            ["delta_tick_span"] = stateSpan,
            ["process_cpu_s"] = cpuElapsed.TotalSeconds,
            ["client_thread_cpu_ms"] = clientCpu,
            ["server_thread_cpu_ms"] = serverCpu,
            ["process_rss_bytes"] = workingSet,
        };

        var json = JsonSerializer.Serialize(result);
        Console.WriteLine(json);
        if (outPath != null)
            await File.AppendAllTextAsync(outPath, json + "\n");

        if (rawDir != null)
        {
            Directory.CreateDirectory(rawDir);
            var sb = new StringBuilder("input_ms,tick_ms,update_ms,total_ms,alloc_bytes,applied,predicted\n");
            for (var i = 0; i < probe.Tick.Count; i++)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"{probe.Input[i]:F4},{probe.Tick[i]:F4},{probe.Update[i]:F4},{probe.Total[i]:F4},{probe.Alloc[i]},{probe.Applied[i]},{probe.Predicted[i]}\n");
            }
            await File.WriteAllTextAsync(Path.Combine(rawDir, $"{scenario}_{variant}_{rep}.csv"), sb.ToString());
        }

    }

    // Main loop thread CPU only. Workers and GC are included in process_cpu_s.
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr handle, out long creation, out long exit,
        out long kernel, out long user);

    private static double? ThreadCpuMs()
    {
        if (OperatingSystem.IsWindows() &&
            GetThreadTimes(new IntPtr(-2), out _, out _, out var kernel, out var user))
            return (kernel + user) / 10000d;
        return null;
    }

    private static ulong Mix(ulong h, ulong v)
    {
        h ^= v + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
        return h;
    }

    private static (ulong State, ulong Lookup) Fingerprint(IEntityManager ents, Func<TransformComponent, (Vector2, Angle)>? readPose = null)
    {
        var xformSys = ents.System<SharedTransformSystem>();
        var lookup = ents.System<EntityLookupSystem>();
        var rows = new List<(int Net, ulong H)>();
        var q = ents.AllEntityQueryEnumerator<TransformComponent, MetaDataComponent>();
        MapId map = MapId.Nullspace;
        while (q.MoveNext(out var uid, out var xform, out var meta))
        {
            if (meta.NetEntity.Id <= 0)
                continue; // client-side entities
            var (pos, rot) = readPose?.Invoke(xform) ?? xformSys.GetWorldPositionRotation(xform);
            ulong h = 0;
            h = Mix(h, (ulong)BitConverter.SingleToInt32Bits(pos.X));
            h = Mix(h, (ulong)BitConverter.SingleToInt32Bits(pos.Y));
            h = Mix(h, (ulong)BitConverter.DoubleToInt64Bits(rot.Theta));
            h = Mix(h, (ulong)xform.ParentUid.Id);
            if (ents.TryGetComponent(uid, out SimBenchDataComponent? data))
            {
                h = Mix(h, (ulong)data.Value);
                h = Mix(h, (ulong)BitConverter.SingleToInt32Bits(data.Phase));
                map = xform.MapID;
            }
            h = Mix(h, ents.HasComponent<SimBenchChurnComponent>(uid) ? 1UL : 2UL);
            rows.Add((meta.NetEntity.Id, h));
        }

        rows.Sort((a, b) => a.Net.CompareTo(b.Net));
        ulong state = 0;
        foreach (var (net, h) in rows)
            state = Mix(Mix(state, (ulong)net), h);

        ulong lk = 0;
        if (map != MapId.Nullspace)
        {
            var area = SimBenchConfig.Current.Area;
            var found = new HashSet<EntityUid>();
            var nets = new List<int>();
            for (var i = 0; i < 256; i++)
            {
                var x = (i * 37 % 97) / 97f * area - area / 2;
                var y = (i * 53 % 89) / 89f * area - area / 2;
                var size = 1f + i % 7;
                found.Clear();
                lookup.GetEntitiesIntersecting(map, new Box2(x, y, x + size, y + size), found);
                nets.Clear();
                foreach (var e in found)
                    nets.Add(ents.GetNetEntity(e).Id);
                nets.Sort();
                lk = Mix(lk, (ulong)nets.Count);
                foreach (var n in nets)
                    lk = Mix(lk, (ulong)n);
            }
        }

        return (state, lk);
    }

    /// <summary>
    /// Reads the Simulation Enhanced switches through reflection so the harness also builds against stock engines.
    /// </summary>
    private static Dictionary<string, object?> ReadSimOptions(object prof)
    {
        var d = new Dictionary<string, object?>();
        var opts = typeof(IEntityManager).Assembly.GetType("Robust.Shared.SimulationEnhanced.SimOptions");
        if (opts == null)
        {
            d["engine"] = "stock";
            return d;
        }

        foreach (var f in opts.GetFields(BindingFlags.Public | BindingFlags.Static))
            d[f.Name] = f.GetValue(null);
        d["ProfilerZeroCost"] = prof.GetType().GetProperty("ZeroCostGuards")?.GetValue(prof);
        return d;
    }

    private static Dictionary<string, double> Summary(List<double> values)
    {
        var arr = values.OrderBy(v => v).ToArray();
        var mean = arr.Average();
        var sd = Math.Sqrt(arr.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, arr.Length - 1));
        return new Dictionary<string, double>
        {
            ["mean"] = mean,
            ["sd"] = sd,
            ["p50"] = Percentile(arr, 0.50),
            ["p90"] = Percentile(arr, 0.90),
            ["p95"] = Percentile(arr, 0.95),
            ["p99"] = Percentile(arr, 0.99),
            ["max"] = arr[^1],
        };
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0)
            return double.NaN;
        var idx = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(idx);
        var hi = Math.Min(sorted.Length - 1, lo + 1);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }
}
