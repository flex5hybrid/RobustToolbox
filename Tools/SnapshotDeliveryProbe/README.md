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
