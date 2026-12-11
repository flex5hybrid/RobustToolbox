param(
    [Parameter(Mandatory)] [string] $Engine,
    [Parameter(Mandatory)] [string] $Output,
    [string] $Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$buildRoot = [IO.Path]::GetFullPath($Output)
foreach ($side in 'Pulse','Server','Client','Trace') {
    $project = if ($side -in 'Pulse','Trace') { "$side.csproj" } else { 'Probe.csproj' }
    $binaries = if ($side -eq 'Client') { 'Client' } else { 'Server' }
    & $Dotnet build (Join-Path $PSScriptRoot $project) -c Release -o "$buildRoot/module/$side" --nologo -v:q `
        "-p:Side=$side" "-p:EngineBin=$Engine/bin/$binaries" "-p:PulseBin=$buildRoot/module/Pulse" `
        "-p:BaseIntermediateOutputPath=$buildRoot/obj/$side/"
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
