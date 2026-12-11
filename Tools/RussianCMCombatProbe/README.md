# Savannah combat soak

The Windows runner creates a disposable RussianCM product with a loopback server and real headless clients. It loads Savannah in Sandbox at 30 TPS. The server places a Gauss sentry and alternating Warrior and Drone targets; the fixture records positive damage changes and replaces dead targets. With the pilot module, a client controls a human through a mind and issues predictive shooting events to the normal content handler. Server-side gun-fired events count accepted shots. Attempts, accepted shots, positive damage samples and deaths have different meanings. An incapacitated pilot is relieved through the content mind system.

Use the Release product for RussianCM `a4a1bf26418af2163ecfa587e31c06ac8c77eb42`. From its root apply the companion `Locale.patch` with `git apply`. The two Fluent duplicate definitions produce startup errors on the original revision. The viewport patch and compiled content client can be supplied separately.

```powershell
$probe = (Resolve-Path Tools/RussianCMCombatProbe).Path
$sdk = (Get-Command dotnet).Source
dotnet build "$probe/Combat.csproj" -c Release "-p:ContentBin=$Product/bin/Content.Server" "-p:BaseIntermediateOutputPath=$out/obj-server/" -o "$out/server"
dotnet build "$probe/Pilot.csproj" -c Release "-p:ContentBin=$Product/bin/Content.Client" "-p:BaseIntermediateOutputPath=$out/obj-client/" -o "$out/client"
python -B "$probe/run.py" --product $Product --engine $Engine --content-client "$Product/bin/Content.Client/Content.Client.dll" --module "$out/server/Content.Server.RussianCMCombatProbe.dll" --pilot "$out/client/Content.Client.RussianCMCombatPilot.dll" --dotnet $sdk --output "$out/battle" --minutes 45 --observers 2 --record-seconds 120 --low-latency
```

Use absolute paths. Staging uses hard links when possible and copies across volumes. Resources are shared through directory junctions. Engine and content DLL overlays replace links in the new product. Omitting the pilot runs the sentry from the server with a real observing client. Every 30 seconds the runner checks that shots and damage continue to advance. Success also requires a dead target, at least one confirmed client-originated shot in pilot mode, clean logs and a normal server shutdown. The output includes both executable hashes and gameplay logs.
