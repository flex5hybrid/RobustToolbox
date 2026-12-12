using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Robust.Shared.Maths;
using Robust.Shared3D;

// Offline diagnostic. Time both paths at the same poses. Compare camera rays outside
// the measured character steps. The candidate count is for a separate box probe at
// each pose, not the number of per-axis Resolve calls inside the controller.
internal static class SpatialProbe
{
    private const int Players = 8;
    private const int Cycle = 1200;

    public static void Run(string[] paths)
    {
        if (paths.Length == 0)
            throw new ArgumentException("Supply at least one world JSON file.");
        Console.WriteLine("world;colliders;build_us;build_alloc_bytes;linear_us;indexed_us;linear_p99_us;" +
                          "indexed_p99_us;steps_to_amortize;nearby_mean;nearby_p99;ray_hits;pose_checks");
        foreach (var path in paths)
            Measure(path);
    }

    private static void Measure(string path)
    {
        var world = WorldDefinition3DLoader.Load(File.ReadAllBytes(path));
        var boxes = world.CollisionBounds.ToArray();
        var builds = new double[11];
        var allocations = new long[builds.Length];
        for (var i = 0; i < builds.Length; i++)
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var result = new StaticCollisionIndex3D(boxes);
            builds[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            allocations[i] = GC.GetAllocatedBytesForCurrentThread() - bytes;
            GC.KeepAlive(result);
        }
        Array.Sort(builds);
        Array.Sort(allocations);

        var tree = world.CollisionBounds;
        var linear = new KinematicCharacter3D[Players];
        var indexed = new KinematicCharacter3D[Players];
        var inputs = new CharacterInput3D[Players];
        for (var i = 0; i < Players; i++)
        {
            var spawn = world.GetPlayerSpawnPosition(i + 1);
            linear[i] = new KinematicCharacter3D(spawn, boxes);
            indexed[i] = new KinematicCharacter3D(spawn, tree);
        }

        var a = new double[Cycle];
        var b = new double[Cycle];
        var counts = new int[Cycle * Players];
        var ids = new List<int>();
        var hits = 0;
        for (var step = -Cycle; step < Cycle; step++)
        {
            for (var i = 0; i < Players; i++)
            {
                var phase = (step + Cycle + 37 * i) % Cycle;
                var movement = (phase / 240) switch
                {
                    0 => Vector2.UnitY,
                    1 => Vector2.UnitX,
                    2 => -Vector2.UnitY,
                    3 => -Vector2.UnitX,
                    _ => Vector2.Zero
                };
                inputs[i] = new CharacterInput3D(movement, phase is 60 or 660);
            }

            var slot = step < 0 ? 0 : step;
            if (step % 2 == 0)
            {
                a[slot] = Advance(linear, inputs);
                b[slot] = Advance(indexed, inputs);
            }
            else
            {
                b[slot] = Advance(indexed, inputs);
                a[slot] = Advance(linear, inputs);
            }

            for (var i = 0; i < Players; i++)
            {
                var body = indexed[i];
                if (body.Position != linear[i].Position || body.Velocity != linear[i].Velocity ||
                    body.IsGrounded != linear[i].IsGrounded)
                    throw new InvalidDataException($"Movement differed at {step}, player {i+1}.");
                if (step < 0)
                    continue;

                var bounds = body.Bounds;
                var pad = new Vector3(.05f);
                tree.Query(new Box3(bounds.Min - pad, bounds.Max + pad), ids);
                counts[step * Players + i] = ids.Count;
                var angle = (step + 37 * i) * (2 * MathF.PI / Cycle);
                var ray = new Ray3(body.Position, new Vector3(MathF.Cos(angle), MathF.Sin(angle), .22f));
                var distance = 3.5f;
                var hit = false;
                foreach (var box in boxes)
                {
                    if (ray.TryIntersect(box, out var entry) && entry <= distance)
                    {
                        distance = entry;
                        hit = true;
                    }
                }
                if (tree.TryRayCast(ray, 3.5f, out var indexedDistance) != hit || indexedDistance != distance)
                    throw new InvalidDataException($"Ray differed at {step}, player {i+1}.");
                if (hit)
                    hits++;
            }
        }
        Array.Sort(a);
        Array.Sort(b);
        Array.Sort(counts);
        var savings = a.Average() - b.Average();
        var steps = savings > 0 ? Math.Ceiling(builds[5] / savings).ToString(CultureInfo.InvariantCulture) : "";
        var p99 = Cycle * 99 / 100 - 1;
        var name = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path))!).Name;
        Console.WriteLine(FormattableString.Invariant(
            $"{name};{boxes.Length};{builds[5]};{allocations[5]};{a.Average():F4};{b.Average():F4};{a[p99]};{b[p99]};{steps};{counts.Average():F3};{counts[counts.Length * 99 / 100 - 1]};{hits};{counts.Length}"));
    }

    private static double Advance(KinematicCharacter3D[] bodies, CharacterInput3D[] inputs)
    {
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < Players; i++)
            bodies[i].Step(inputs[i], AuthoritativeWorld3D.FixedDelta);
        return Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    }
}
