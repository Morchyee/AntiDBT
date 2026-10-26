param([string]$Output = 'docs/research/phase5.6/evidence/automation')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$out = Join-Path $root $Output
New-Item -ItemType Directory -Force $out | Out-Null
$results = [Collections.Generic.List[object]]::new()
function Invoke-Check([string]$Name, [string[]]$CommandArguments, [int]$Timeout = 180) {
    $psi = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($arg in $CommandArguments) { $psi.ArgumentList.Add($arg) }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $finished = $process.WaitForExit($Timeout * 1000)
    if (-not $finished) { $process.Kill($true); $process.WaitForExit() }
    $text = $stdout.GetAwaiter().GetResult() + "`n" + $stderr.GetAwaiter().GetResult()
    [IO.File]::WriteAllText((Join-Path $out "$Name.log"), $text)
    $result = [pscustomobject]@{ name=$Name; arguments=$CommandArguments; exitCode=$process.ExitCode; timedOut=(-not $finished); seconds=$clock.Elapsed.TotalSeconds; passed=($finished -and $process.ExitCode -eq 0) }
    $results.Add($result)
    $results | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $out 'summary.json') -Encoding utf8
    Write-Host "$Name exit=$($result.exitCode) timeout=$($result.timedOut) seconds=$([Math]::Round($result.seconds, 3))"
}
Invoke-Check 'Solution.Build' @('build','AntiDbt.sln','-c','Release','-m:1','-p:UseSharedCompilation=false') 300
foreach ($suite in @('CloudSpeech.Tests','Core.Tests','Diagnostics','Domestic.Tests','IndependentAcceptance','Language.Tests','Providers.Multi.Tests','Providers.Tests','Quality.Tests','Windows.Tests')) {
    Invoke-Check $suite @('run','--project',"tests/AntiDbt.$suite",'-c','Release')
}
Invoke-Check 'CloudSpeech.NativeSmoke' @('run','--project','tests/AntiDbt.CloudSpeech.Tests','-c','Release','--no-build','--','--native-smoke')
Invoke-Check 'Providers.Multi.Localhost' @('run','--project','tests/AntiDbt.Providers.Multi.Tests','-c','Release','--no-build','--','--localhost')
Invoke-Check 'Domestic.Offline' @('run','--project','tests/AntiDbt.Domestic.Tests','-c','Release','--no-build','--','--offline')
Invoke-Check 'Desktop.Smoke' @('src/AntiDbt.Desktop/bin/Release/net10.0-windows/antiDBT.dll','--smoke-test',(Join-Path $out 'desktop-smoke')) 90
if (@($results | Where-Object { -not $_.passed }).Count) { exit 1 }
