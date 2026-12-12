# Add only the SimBench driver to an isolated, unmodified 297 reference checkout.
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Reference)
$ErrorActionPreference = 'Stop'
if ((git -C $Reference rev-parse HEAD) -ne '309747c2037a34f7d15b8eedd8f996484d09a486') {
    throw 'Wrong reference for the RuCM 298 comparison'
}
if (git -C $Reference status --porcelain -- Robust.Benchmarks) { throw 'Reference already modified' }
if ($LASTEXITCODE) { throw 'Cannot inspect git status' }
$src = Join-Path $PSScriptRoot '../Robust.Benchmarks'
$dest = Join-Path $Reference 'Robust.Benchmarks'
$program = Get-Content "$src/Program.cs" -Raw
$i = $program.IndexOf('            if (args.Length')
$j = $program.IndexOf('            if (args.Length', $i + 1)
if ($i -lt 0 -or $j -le $i -or !$program.Substring($i,$j-$i).Contains('ClientCacheBench')) {
    throw 'Unexpected benchmark entry point'
}
$project = Join-Path $dest 'Robust.Benchmarks.csproj'
$xml = Get-Content $project -Raw
if (!$xml.Contains('</Project>')) { throw 'Unexpected benchmark project' }
New-Item -ItemType Directory -Path "$dest/SimBench" | Out-Null
Copy-Item "$src/SimBench/SimBenchContent.cs","$src/SimBench/SimBenchHarness.cs" "$dest/SimBench/"
$program.Remove($i,$j-$i) | Set-Content "$dest/Program.cs"
# NetListAsArray is used by the applied-entity counter. Use the reference's own pinned version.
$xml.Replace('</Project>', '<ItemGroup><PackageReference Include="SpaceWizards.NetSerializer" /></ItemGroup></Project>') |
    Set-Content $project
