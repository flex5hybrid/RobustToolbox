[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet("297","298","render")] [string] $Suite)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$previous = $env:RUCM_PROTOCOL_TARGET
try {
    if ($Suite -eq 'render') {
        $project = 'Robust.Client.IntegrationTests'
        $filters = 'RenderPoseLerpTest','SpritePoseIndexTest','RenderedViewportInputTest','SpriteBoundsTest'
    } else {
        $project = 'Robust.Shared.IntegrationTests'
        $filters = 'RuCMNetworkCompatibilityTest'
        $env:RUCM_PROTOCOL_TARGET = $Suite
    }
    $filter = ($filters | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
    dotnet test $project -c Release --filter $filter --results-directory $root --logger 'trx;LogFileName=checks.trx'
    if ($LASTEXITCODE) { throw "Failed $Suite checks" }
    [xml] $result = Get-Content (Join-Path $root 'checks.trx') -Raw
    foreach ($class in $filters) {
        $testIds = @($result.TestRun.TestDefinitions.UnitTest |
            Where-Object { $_.TestMethod.className -like "*.$class" } |
            ForEach-Object { $_.id })
        $passes = @($result.TestRun.Results.UnitTestResult |
            Where-Object { $_.testId -in $testIds -and $_.outcome -eq 'Passed' })
        if ($passes.Count -lt 1 -or $passes.Count -ne $testIds.Count -or
            ($Suite -ne 'render' -and $passes.Count -lt 4)) { throw "Missing $class coverage" }
    }
} finally {
    $env:RUCM_PROTOCOL_TARGET = $previous
}
