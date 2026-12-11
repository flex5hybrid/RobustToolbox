# RussianCM viewport input

This Windows probe loads the real RussianCM ScalingViewport in a native Clyde client. It samples a rendered landmark, moves and rotates the live eye while rendering is throttled, and dispatches a screen position through the UI and eye manager. An independent PixelToMapEvent subscriber offsets the texture coordinates. A second render exercises resizing and a different render scale. A click in a letterbox and a change of map must return nullspace.

Use a disposable checkout of RussianCM at `a4a1bf26418af2163ecfa587e31c06ac8c77eb42` and a compatible Release engine. Apply `ScalingViewport.patch` from the RussianCM root with `git apply` and build its Content.Client project. The control belongs to RussianCM. Both the probe and the companion patch are carried here so the control can be tested independently of where it is deployed.

```powershell
$probe = (Resolve-Path Tools/RussianCMViewportProbe).Path
$sdk = (Get-Command dotnet).Source
$client = Join-Path $RussianCM 'bin/Content.Client'
dotnet build "$probe/Viewport.csproj" -c Release "-p:ContentBin=$client" -o "$out/module"
python -B "$probe/run.py" --product $RussianCM --content "$client/Content.Client.dll" --probe "$out/module/Content.Client.RussianCMViewportProbe.dll" --dotnet $sdk --engine $Engine --output "$out/scene" --scale 1.35
```

Set `$RussianCM`, `$Engine` and `$out` to absolute paths. The source product and output must support hard links on the same volume. The output must be new. A successful run has two VIEWPORT_PASS records. For the negative control use the unpatched Content.Client assembly in the same scene.
