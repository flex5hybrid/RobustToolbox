# Robust.Client3D

`Robust.Client3D` is the visual client for the server-authoritative 3D multiplayer slice.
On startup, `Robust.Server3D` builds a version 1 dependency manifest from its packaged
world JSON. The protocol v3 Hello sends the world's digest, the package identity and an
ordinal-sorted list of dependencies with their paths, sizes and SHA-256 digests. Both
programs ship with the same `Worlds` and `Assets/Models` layouts in build and publish output.

The world definition provides player spawn points, static object transforms, model resource
paths and collision boxes. The server simulation, client prediction and third-person camera
all use the same collision bounds. For a static glTF or GLB model, the renderer draws all triangle
primitives of the first mesh in file order. Each primitive uses its own base-color factor and
texture. Images can be external, data URIs or buffer views. Objects without a model use procedural cubes.

Build and test from the RobustToolbox directory:

```powershell
dotnet build Robust.Server3D\Robust.Server3D.csproj
dotnet build Robust.Client3D\Robust.Client3D.csproj
dotnet test Robust.Client3D.Tests\Robust.Client3D.Tests.csproj
```

Start the authoritative server:

```powershell
bin\Server3D\Robust.Server3D.exe
```

The default resource is `Worlds/bootstrap-world3d.json`. A different packaged world can be
selected with `--world=Worlds/<name>.json`.

A model path is relative to the package root. External glTF and GLB buffer and image URIs
are relative to the model. Embedded data contributes to the model digest. When deploying a
custom scene, install its JSON and all referenced files in both packages with identical
path casing. The client verifies those files during connection and uploads the verified
bytes. A mismatch reports the path, byte lengths and hashes before the client opens a window.

Then start one or more clients:

```powershell
bin\Client3D\Robust.Client3D.exe
```

The client connects to `127.0.0.1:12133` by default. Override the endpoint with
`--host=<address>` and `--port=<port>`.

Controls:

- `WASD` moves relative to the camera.
- Mouse movement rotates the third-person camera.
- `Space` jumps.
- `Escape` exits.

The local player is orange and client-predicted. Remote players are blue and use delayed
snapshot interpolation with capped extrapolation. The bootstrap glTF pyramid is rendered
in gold so it is visually obvious that model geometry came from an asset rather than the
procedural cube path.

For an automated network smoke run, keep `Robust.Server3D` running and use:

```powershell
bin\Client3D\Robust.Client3D.exe --autoplay --frames=180 --screenshot=bin\Client3D\network-smoke.bmp
```

The previous hard-coded local room is still available for regression checks:

```powershell
bin\Client3D\Robust.Client3D.exe --offline
```
