param(
    [string]$Baseline = 'd1f38a6',
    [string]$Output = 'docs/research/phase5.6/perf-audit',
    [int]$Warmup = 3,
    [int]$Rounds = 15
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$outputPath = [IO.Path]::GetFullPath((Join-Path $root $Output))
[IO.Directory]::CreateDirectory($outputPath) | Out-Null
function GitText([string[]]$GitArgs) {
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    $start.WorkingDirectory = $root
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($arg in $GitArgs) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    $text = $process.StandardOutput.ReadToEnd()
    $errorText = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "git $GitArgs failed: $errorText" }
    return $text
}
$baselineHash = (GitText @('rev-parse', $Baseline)).Trim()
$currentHash = (GitText @('rev-parse', 'HEAD')).Trim()
$paths = (GitText @('ls-tree', '-r', '--name-only', $baselineHash, '--', 'src/AntiDbt.Core')).Split("`n", [StringSplitOptions]::RemoveEmptyEntries) | Where-Object { $_.EndsWith('.cs') }
$paths += 'src/AntiDbt.Windows/AudioSources.cs'
$manifest = [Collections.Generic.List[object]]::new()
foreach ($variant in @('baseline', 'current')) {
    $folder = Join-Path $PSScriptRoot ".generated/$variant"
    [IO.Directory]::CreateDirectory($folder) | Out-Null
    # Exact complete source files: no rewritten namespaces or hand-written old implementations.
    # New Core source files such as ConnectionTimeline only exist in the working tree.
    $snapshotPaths = $paths
    if ($variant -eq 'current') {
        $snapshotPaths = @(Get-ChildItem (Join-Path $root 'src/AntiDbt.Core') -File -Filter '*.cs' |
            ForEach-Object { "src/AntiDbt.Core/$($_.Name)" }) + 'src/AntiDbt.Windows/AudioSources.cs'
    }
    foreach ($path in $snapshotPaths) {
        $destination = Join-Path $folder $path
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        if ($variant -eq 'baseline') {
            [IO.File]::WriteAllText($destination, (GitText @('show', "${baselineHash}:$path")), [Text.UTF8Encoding]::new($false))
        } else {
            [IO.File]::Copy((Join-Path $root $path), $destination, $true)
        }
        $manifest.Add([ordered]@{ variant = $variant; path = $path; sha256 = (Get-FileHash $destination -Algorithm SHA256).Hash })
    }
    $project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <AssemblyName>Phase56Perf_$variant</AssemblyName>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="NAudio.Wasapi" Version="2.3.0" /></ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $folder 'Snapshot.csproj'), $project, [Text.UTF8Encoding]::new($false))
}
[ordered]@{
    baselineCommit = $baselineHash
    currentHead = $currentHash
    currentSource = 'working-tree byte-for-byte snapshot; per-file SHA256 below'
    optimizationCommit = (GitText @('rev-parse', '76ebbee')).Trim()
    sourceFiles = $manifest
    command = "pwsh -NoProfile -File tests/AntiDbt.Phase56.Perf/Run-PerfAudit.ps1 -Baseline $Baseline -Output $Output -Warmup $Warmup -Rounds $Rounds"
} | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $outputPath 'source-manifest.json') -Encoding utf8
& dotnet --info 2>&1 | Tee-Object (Join-Path $outputPath 'dotnet-info.log')
if ($LASTEXITCODE -ne 0) { throw 'dotnet --info failed' }
& dotnet build (Join-Path $PSScriptRoot 'AntiDbt.Phase56.Perf.csproj') -c Release --nologo 2>&1 | Tee-Object (Join-Path $outputPath 'build.log')
if ($LASTEXITCODE -ne 0) { throw 'Isolated Release build failed' }
# Disable tier promotion/PGO for both exact-source assemblies, avoiding tier transitions between measured rounds.
$oldTier = $env:DOTNET_TieredCompilation
$oldPgo = $env:DOTNET_TieredPGO
try {
    $env:DOTNET_TieredCompilation = '0'
    $env:DOTNET_TieredPGO = '0'
    & dotnet (Join-Path $PSScriptRoot 'bin/Release/net10.0-windows/AntiDbt.Phase56.Perf.dll') $outputPath $Warmup $Rounds 2>&1 | Tee-Object (Join-Path $outputPath 'run.log')
    if ($LASTEXITCODE -ne 0) { throw 'Performance experiment failed' }
} finally {
    $env:DOTNET_TieredCompilation = $oldTier
    $env:DOTNET_TieredPGO = $oldPgo
}
