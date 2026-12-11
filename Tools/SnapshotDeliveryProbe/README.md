# Snapshot delivery over UDP

The probe starts a server and two headless clients on loopback with 600 moving entities at 30 ticks per second. One client connects directly. A seeded relay delays datagrams in the other connection by 32–48 ms in each direction and drops 1% in expectation. Each client issues a sequenced predictive event every six ticks.

Build the Release server and client and choose a new output directory. In PowerShell from the repository root run

```powershell
dotnet build Robust.Server -c Release
dotnet build Robust.Client -c Release
$engine = (Get-Location).Path
$sdk = (Get-Command dotnet).Source
$out = Join-Path ([System.IO.Path]::GetTempPath()) ("snapshot-" + [guid]::NewGuid())
./Tools/SnapshotDeliveryProbe/Build.ps1 -Engine $engine -Output $out -Dotnet $sdk
python -B Tools/SnapshotDeliveryProbe/run.py --engine $engine --modules "$out/module" --dotnet $sdk --output "$out/udp"
```

The runner measures 750 ticks after warmup in each of four new sessions with budgets 0, 32768, 32768 and 0 bytes. The JSON result includes confirmed inputs, send rejections, admitted and applied states, encoded bytes, held movement updates, the p95 submission-to-admission interval, the p99 interval between applications and the p95 from input issue to cumulative confirmation. All three EventPipe traces use the same host clock. Encoded byte counts exclude UDP headers and retransmissions. Each run also retains the CSVs and process logs.

For a revision comparison, build the release client and server in both checkouts. Use the same probe modules and relay for both. The following command runs two ABBA blocks, seeds 297 and 298. Both arms use a zero byte budget.

```powershell
python -B Tools/SnapshotDeliveryProbe/run.py --engine $engine --baseline-engine $baseline --modules "$out/module" --dotnet $sdk --output "$out/comparison" --repeat 2
```

A uses baseline defaults. B enables `net.fragment_movement=true` on the server and `net.prompt_input=true`, `net.buffer_size=0`, `net.predict_lag_bias=0`, `net.predict_tick_bias=2` on the client. Interpolation remains enabled. The two-tick prediction bias allows commands to reach the authoritative simulation on time. The server sends compressed transform-only snapshots in bounded MTU-sized datagrams with one XOR recovery part after a client advertises support for applied acknowledgements and recovery. Critical snapshots use the existing transport. The client schedules simulation against the observed snapshot phase. Confirmation is traced after applying authoritative state.

The slow relay uses a separate sender and a high-resolution monotonic clock. The report includes scheduling overshoot and packet drops. Compare controls and candidates on the same host without other builds or tests running. Preserve all ABBA rows, both clients and input coverage. Revert the profile with the original CVars; both features default to false.
