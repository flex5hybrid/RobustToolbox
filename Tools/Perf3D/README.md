# Standalone 3D v2 experiments

Build on an x64 .NET 10 host with Python 3.10+ and an initialized checkout. A graphics run requires SDL3, OpenGL 3.3 and a live display. All traffic stays on loopback. Paths below assume the repository root. Always use separate output directories and disposable Release builds. The scene generator adds content-addressed worlds and test assets under the chosen bin directories.

```powershell
dotnet build Robust.Server3D -c Release
dotnet build Robust.Client3D -c Release
dotnet build Tools/Perf3D/Load3D -c Release
dotnet test Robust.Shared.Maths3D.Tests -c Release
dotnet test Robust.Client3D.Tests -c Release
dotnet test Robust.Server3D.Tests -c Release
python Tools/Perf3D/test_lab.py
python Tools/Perf3D/check_3d.py .
```

For the independent spatial build fix, initialize submodules, build RobustToolbox.slnx in Release and run dotnet test on the solution. Source generator analyzer tests may need NuGet access to fetch their reference assemblies.

## Single runs

```powershell
python Tools/Perf3D/lab.py S0 runs/empty --players 0
python Tools/Perf3D/lab.py S1 runs/32 --players 32 --machine host-A
python Tools/Perf3D/lab.py S2 runs/delay --variant delay
python Tools/Perf3D/lab.py S2 runs/pause --variant slow
python Tools/Perf3D/lab.py S3 runs/physics --size 8192 --variant dense --seed 41
python Tools/Perf3D/lab.py S4 runs/visible --size 1024 --stationary --swap 1
python Tools/Perf3D/lab.py S4 runs/sparse --size 1024 --stationary --variant sparse --swap 1
python Tools/Perf3D/lab.py S5 runs/paths --size 64 --preload
python Tools/Perf3D/lab.py S5 runs/shared --size 64 --variant repeat
python Tools/Perf3D/lab.py S6 runs/hour
python Tools/Perf3D/lab.py S6 runs/retained --gc-probe
python Tools/Perf3D/lab.py S5 runs/resources --size 64 --reloads 100
```

* The v2 server is authoritative at 120 Hz, with snapshots every six steps. Inputs are synthetic and cyclic. The binary input log is little-endian `<iiqff?i` (step, player, timestamp, X, Y, jump, sequence). ready.json supplies the clock frequency. The cycle uses zero-based phases 0–1199 offset by 37 per player. Each cardinal direction and the idle segment last 240 steps. Jumps use phases 60 and 660. Verify the generator late count, CPU time, final ACKs and gaps on each peer before using timings.
* S2 changes slot zero only. The relay uses a FIFO byte stream with nominal 40 ms per direction. The slow reader pauses two seconds at t=1,31,61,… . A full outbound queue on the server explicitly closes that session. No snapshots are replaced. Compare the remaining seven clients via latency.py.
* S3 adds colliders to the eight bootstrap surfaces. S4 adds models at y=-3 in front of the fixed camera. The sparse layout moves nine of every ten generated models sideways by 50 units. Use --stationary with --swap 1 for the presentation comparison. Use --swap 0 separately to measure unconstrained CPU submission. The first client in a group can have a different player ID if connection order changes. Use verify.py for fixed identical camera and player order.
* S5 measures distinct resource paths with identical glTF bytes and separately one repeated path. A fresh process does not imply a cold OS cache. --preload reads files before starting the process. Keep the disk cache state unknown unless independently verified. Timing of scene creation after --reloads is warm. Track primary loads without reloads.
* S6 reconnects one peer after each completed minute except the end. Run each build twice for one hour. Compare the two ten-minute windows in summary.json and regular GC counts. Only the separate --gc-probe run requests a full collection each minute. Periodic heap_bytes is the size including fragmentation at the most recently completed GC. No measurement is emitted before the first collection. Use heap_gc_index to identify repeated samples and heap_fragmented_bytes to inspect fragmentation. For S6, apply the same Perf3D.cs on each build before measuring. Do not mix earlier GetTotalMemory estimates with the new samples. The probe reads heap size minus fragmentation from the completed blocking GC after draining finalizers. A negative heap estimate invalidates the run and its corresponding window comparison. A retained-heap increase over 5% needs investigation with a heap profiler. The GL balance covers mesh buffers, vertex arrays and textures. It cannot prove the OS or driver released all memory.
* --no-trace disables the event channel. Compare external intervals and ACKs with and without tracing. Use capture.py only for separate EventPipe diagnostics. It needs dotnet-trace and dotnet-counters on PATH. Wall-clock samples include blocked threads. Counter values and event durations cannot be summed as CPU utilization.

## Compare checkouts

Both roots must contain bin/Server3D and bin/Client3D built with equivalent instrumentation, assets, SDK, runtime and settings. For an exported build, add its revision in revision.txt at its root. Keep the same Load3D binary for network experiments. Override it using RT3D_LOADER when needed. For deterministic offline replay, build the driver separately against each revision. Avoid simultaneous benchmarks, builds and soaks for acceptance. For separate logical CPU groups on Windows or Linux, set disjoint RT3D_SERVER_MASK, RT3D_LOAD_MASK and optionally RT3D_CLIENT_MASK environment variables. Masks accept decimal or hexadecimal values. On a 12-thread host, for example, use 0x03f for the server and 0xfc0 for the generator, verifying core topology first. Omitted roles inherit the current affinity. The harness records requested masks in the manifest.

```powershell
python Tools/Perf3D/matrix.py ../A ../B runs/pilot --machine host-A --pilot
python Tools/Perf3D/matrix.py ../A ../B runs/broadcast --machine host-A --case S1-32 --metric send_tick_us:p50
python Tools/Perf3D/matrix.py ../A ../B runs/full --machine host-A
python Tools/Perf3D/table.py runs/pilot.csv runs/pilot
python Tools/Perf3D/phases.py runs/phases.csv runs/pilot/S1-32/AB-1-0 runs/pilot/S1-32/AB-1-1
python Tools/Perf3D/latency.py runs/pilot/S2-delay/AB-1-0 runs/pilot/S2-delay/AB-1-1 runs/delay.svg
python Tools/Perf3D/compat.py ../original ../B runs/mixed
python Tools/Perf3D/verify.py pixels ../A ../B runs/pixels
python Tools/Perf3D/verify.py replay ../A/load/Load3D.dll ../B/load/Load3D.dll runs/replay --world runs/physics/world.json
python Tools/Perf3D/capture.py ../B runs/cpu --players 32
python Tools/Perf3D/capture.py ../B runs/client-cpu --role client --players 8
dotnet run -c Release --project Tools/Perf3D/Benchmarks -- --filter "*" --job Short
dotnet run -c Release --project Tools/Perf3D/Benchmarks -- --spatial runs/physics/world.json
```

The optional --spatial mode takes one or more world files. It compares linear and indexed character steps for eight bodies in alternating order after one cycle of warm-up. It checks positions, velocities, grounding and nearest camera hits. Each measured pose has an additional query over the player box expanded by 0.05 per side. These counts describe the neighborhood, not actual per-axis calls. Index build time and thread allocations are medians of eleven constructions. The amortization estimate is median build time divided by the mean savings per eight-body step, rounded up. Blank means no measured saving. Repeat on a quiet host before selecting a threshold.

The matrix has 32 cases. Use repeated --case arguments for a subset. The pilot has one short pair per case. The full run uses 30 seconds warm-up and 180 measured seconds for S0–S4, seven A/A controls, then seven alternating A/B and B/A pairs. S5 has ten controls and ten comparisons in each cache mode. Seeds rotate through 17, 41 and 73. A case halts comparisons as soon as the maximum absolute A/A variation exceeds 5%. Stabilize the machine and start a fresh series. Rerunning the same command resumes completed samples when the plan matches. Preserve failed attempts separately.

The default primary metrics are tick work p99 (S0/S1), other peer interval p99 (S2), step p99 (S3), CPU draw p50 (S4) and first-frame time (S5). Select a different primary before the first run. Percentiles use nearest rank. Per-pair benefit is 100 × (A − B) / A. A zero denominator retains only the absolute difference. Numerical gates include median benefit ≥10%, above noise, six wins out of seven for S0–S4, work p99 ≤1/120 s, missed deadlines <1%, no observed loss and ≤5% median regressions in p99 tick, p99 frame, bytes/tick and traffic. A numeric pass still requires review of raw traces, correctness, generator delays, normal VSync, S0, neighboring cases, S6 and rollback.

## Evidence

[Local diagnostic results and limitations](RESULTS.md)

manifest.json records the machine label, revision, assembly and input hashes. events.csv contains process-local monotonic timestamps in microseconds, tick, frame, player, phase, bytes and raw value. A clock file maps timestamps to the host counter. Join sequence markers to frames. Per-peer CSV files carry snapshot tick, highest processed ACK, age of a newly confirmed input and receive interval. The server tick measurement ends after publishing the required snapshot. For the asynchronous writer also inspect send_queue, write_us, traffic, ACK and interval. A shorter publishing time can hide latency at the receiver.

phases.py sums event durations and divides by total measured tick, frame or startup duration. The phase timestamp determines inclusion at window boundaries. Encode is part of broadcast, draw is part of CPU, and decode is part of load. Never add nested or concurrent times to estimate utilization.

verify.py compares exact binary player states (`<iifffffff?Q`) at every step and outputs the first discrepancy. Pixel verification compares RGB24 bytes and writes changed pixel counts per 80×80 tile. compat.py launches real graphical clients from both builds and compares forwarded snapshot objects on common ticks after repeated disconnects. These are local diagnostics. Do not commit generated outputs, absolute paths, private machine data or raw EventPipe files.

### Required evidence

Both sides of every control and comparison must report the primary metric, tick p99, allocated bytes per tick and traffic. S4 and S5 also require frame p99 because they start the graphical client. Percentiles need positive sample counts. An empty write trace counts as zero traffic only for a zero-player case. A missing loader report when peers are expected fails transport validation. Check the process exit code and pairs.json. A full campaign exits nonzero for incomplete, unstable, failed or manual-review results. Pilot runs are diagnostic only.
