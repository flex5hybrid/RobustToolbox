# Compare two built Windows x64 checkouts using identical sandboxed content.
# Example: ./Compare.ps1 -Baseline C:/src/base -Candidate C:/src/candidate -Output D:/bench
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Baseline,
    [Parameter(Mandatory)] [string] $Candidate,
    [Parameter(Mandatory)] [string] $Output,
    [switch] $Profile,
    [int] $VisibleProcessors = 4
)

$ErrorActionPreference = 'Stop'
if ($VisibleProcessors -lt 1) { throw 'VisibleProcessors must be at least one.' }
$runRoot = Join-Path $Output ('clyde-' + [guid]::NewGuid().ToString('N'))
$module = Join-Path $runRoot 'module'
New-Item -ItemType Directory -Path $module -Force | Out-Null
$trees = @{ A = (Resolve-Path $Baseline).Path; B = (Resolve-Path $Candidate).Path }
$clientBin = Join-Path $trees.A 'bin/Client'
$project = Join-Path $PSScriptRoot 'FrameProbe.csproj'
dotnet build $project -c Release -o $module "-p:EngineBin=$clientBin"
if ($LASTEXITCODE -ne 0) { throw 'Building the scene against the baseline failed.' }

foreach ($variant in 'A','B') {
    $source = $trees[$variant]
    $target = Join-Path $runRoot $variant
    $engine = Join-Path $target 'engine'
    $bin = Join-Path $engine 'bin/Client'
    $content = Join-Path $target 'bin/Content.Client'
    New-Item -ItemType Directory -Path $bin,$content,(Join-Path $target 'Resources') -Force | Out-Null
    New-Item -ItemType Junction -Path (Join-Path $engine 'Resources') -Target (Join-Path $source 'Resources') | Out-Null
    robocopy (Join-Path $source 'bin/Client') $bin /E /XD user_data /R:1 /W:0 /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -gt 7) { throw "Copying the $variant client failed (robocopy $LASTEXITCODE)." }
    Copy-Item -LiteralPath (Join-Path $module 'Content.Client.ClydeFrameProbe.dll') -Destination $content
    $version = (Get-Item (Join-Path $bin 'Robust.Client.dll')).VersionInfo.ProductVersion
    Write-Output "$variant $version"
}

$originalProcessors = $env:DOTNET_PROCESSOR_COUNT
try {
    $env:DOTNET_PROCESSOR_COUNT = "$VisibleProcessors"
    foreach ($round in 'A1','B1','B2','A2','A3','B3','B4','A4') {
        $engine = Join-Path $runRoot ($round[0] + '/engine')
        $log = Join-Path $runRoot ($round + '.log')
        $err = Join-Path $runRoot ($round + '.err')
        $arguments = @('--self-contained','--cvar','display.vsync=false','--cvar','display.max_fps=0',
            '--cvar','display.width=1280','--cvar','display.height=720','--cvar',"prof.enabled=$($Profile.IsPresent.ToString().ToLowerInvariant())")
        $process = Start-Process -FilePath (Join-Path $engine 'bin/Client/Robust.Client.exe') -WorkingDirectory $engine `
            -ArgumentList $arguments -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError $err -PassThru
        if (!$process.WaitForExit(120000)) {
            $process.Kill()
            $process.WaitForExit()
            throw "Timed out on $round. See $log"
        }
        $result = Select-String -LiteralPath $log -Pattern 'FrameProbe RESULT'
        if ($process.ExitCode -ne 0 -or !$result -or !(Select-String -LiteralPath $log -SimpleMatch 'Center marker RGBA 42,190,80,255')) {
            throw "$round failed. See $log and $err"
        }
        foreach ($line in $result) { Write-Output "$round $($line.Line)" }
    }
} finally {
    $env:DOTNET_PROCESSOR_COUNT = $originalProcessors
}
Write-Output "Logs: $runRoot"
