using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Robust.Benchmarks.ClientCache;

internal static class ClientCacheBench
{
    public static int Run(string[] args)
    {
        if (args.Length is < 4 or > 5
            || !int.TryParse(args[2], out var entities) || entities is < 1 or > 100_000
            || !int.TryParse(args[3], out var samples) || samples < 1
            || (args.Length == 5 && (!int.TryParse(args[4], out var count) || count < 0)))
        {
            Console.Error.WriteLine("RT-COA Bench: --rt-coa SCENARIO ENTITIES SAMPLES [WARMUP=200]");
            Console.Error.WriteLine("Scenarios: clyde, ecs, sprites, movement, lights, occluders, battle, network, resync, rollback-lookup, churn, camera, session");
            Console.Error.WriteLine("Storage layouts: storage-{dictionary,sparse,paged,dense,soa,aosoa,archetype}");
            return 2;
        }

        var scenario = args[1];
        var warmup = args.Length == 5 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 200;
        Sample[] results;

        switch (scenario)
        {
            case "network":
            case "resync":
            case "rollback-lookup":
            case "state-history":
                results = Measure(new NetworkWorkload(entities).GetStep(scenario), warmup, samples);
                break;
            case "clyde":
            case "clyde-rotated":
            case "clyde-nested":
            case "clyde-nested-moving":
            case "clyde-parity":
            case "clyde-lights":
            case "clyde-light-parity":
            case "ecs":
            case "sprites":
            case "movement":
            case "lights":
            case "occluders":
            case "battle":
            case "churn":
            case "camera":
            case "session":
                results = SceneWorkload.Run(scenario, entities, warmup, samples);
                break;
            case "storage-dictionary":
            case "storage-sparse":
            case "storage-paged":
            case "storage-dense":
            case "storage-soa":
            case "storage-aosoa":
            case "storage-archetype":
                results = Measure(new StorageLayoutWorkload(entities).GetStep(scenario), warmup, samples);
                break;
            default:
                Console.Error.WriteLine($"RT-COA Bench: unknown scenario '{scenario}'");
                return 2;
        }

        Console.WriteLine(FormattableString.Invariant(
            $"# RT-COA Bench | scenario={scenario} | entities={entities} | warmup={warmup} | runtime={RuntimeInformation.FrameworkDescription} | arch={RuntimeInformation.ProcessArchitecture} | processors={Environment.ProcessorCount}"));
        Console.WriteLine("iteration,cpu_elapsed_ns,thread_allocated_bytes,work,checksum");
        for (var i = 0; i < results.Length; i++)
        {
            var sample = results[i];
            Console.WriteLine(FormattableString.Invariant(
                $"{i},{sample.Nanoseconds:F2},{sample.AllocatedBytes},{sample.Work},{sample.Checksum}"));
        }

        return 0;
    }

    internal static Sample[] Measure(Func<int, (long Work, long Checksum)> step, int warmup, int samples)
    {
        for (var i = 0; i < warmup; i++)
            step(i);

        var results = new Sample[samples];
        var nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

        for (var i = 0; i < results.Length; i++)
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var (work, checksum) = step(i);
            var elapsed = Stopwatch.GetTimestamp() - start;
            results[i] = new(elapsed * nsPerTick, GC.GetAllocatedBytesForCurrentThread() - allocated, work, checksum);
        }

        return results;
    }

    internal readonly record struct Sample(double Nanoseconds, long AllocatedBytes, long Work, long Checksum);
}
