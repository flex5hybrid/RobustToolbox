[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Engine, [Parameter(Mandatory)] [string] $Output)
$ErrorActionPreference = 'Stop'
$root = Join-Path (Resolve-Path $Output) ('plane-' + [guid]::NewGuid().ToString('N'))
$engineRoot = Join-Path $root 'engine'
$clientBin = Join-Path (Resolve-Path $Engine) 'bin/Client'
$contentBin = Join-Path $root 'bin/Content.Client'
New-Item -ItemType Directory -Path $contentBin,$engineRoot,(Join-Path $root 'Resources') | Out-Null
dotnet build (Join-Path $PSScriptRoot 'PlaneViewportProbe.csproj') -c Release "-p:EngineBin=$clientBin" -o $contentBin
if ($LASTEXITCODE) { exit $LASTEXITCODE }
New-Item -ItemType Junction -Path (Join-Path $engineRoot 'Resources') -Target (Join-Path $Engine 'Resources') | Out-Null
New-Item -ItemType Directory -Path (Join-Path $engineRoot 'bin') | Out-Null
robocopy $clientBin (Join-Path $engineRoot 'bin/Client') /E /XD user_data /R:1 /W:0 /NFL /NDL /NJH /NJS | Out-Null
if ($LASTEXITCODE -gt 7) { throw "Copy failed ($LASTEXITCODE)" }
Push-Location $engineRoot
try {
    dotnet bin/Client/Robust.Client.dll --self-contained --cvar display.max_fps=90 *> (Join-Path $root 'client.log')
} finally { Pop-Location }
$checks = @(Select-String -LiteralPath (Join-Path $root 'client.log') -Pattern 'PLANE_RESULT')
$checks.Line
if ($LASTEXITCODE -ne 0 -or $checks.Length -ne 3 -or $checks.Line -match 'pass=False') {
    throw "Plane viewport failed. See $root/client.log"
}
