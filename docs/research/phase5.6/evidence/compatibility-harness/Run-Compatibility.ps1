param(
    [string]$BaselineRoot = 'E:/AntiDBT-OC-compat-v055',
    [int]$Repetitions = 3,
    [string]$EvidenceDirectory = ''
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../../../..").Path
$evidence = if ($EvidenceDirectory) { [IO.Path]::GetFullPath($EvidenceDirectory) } else { Join-Path $root 'docs/research/phase5.6/evidence/compatibility' }
New-Item -ItemType Directory -Force $evidence | Out-Null
$project = Join-Path $PSScriptRoot 'CompatibilityHarness.csproj'
$buildRoot = Join-Path $root 'artifacts/phase56-compat'
$metadata = [ordered]@{
    currentHead = (& git -C $root rev-parse HEAD)
    baselineTag = 'v0.5.5'
    baselineHead = (& git -C $BaselineRoot rev-parse HEAD)
    sdk = (& dotnet --version)
    repetitions = $Repetitions
    flags = @('EnableContextAwareTranslation=false','EnableContextualRevision=false (when present)','EnableSessionMemory=false (when present)','EnableSemanticBoundaries=false (when present)','EnableAdaptiveEnergy=false (when present)')
    sources = @{}
}
foreach ($pair in @(@('baseline', $BaselineRoot), @('current', $root))) {
    $label, $sourceRoot = $pair
    $core = Join-Path $buildRoot "$label/sources"
    New-Item -ItemType Directory -Force $core | Out-Null
    Copy-Item (Join-Path $sourceRoot 'src/AntiDbt.Core/*.cs') $core -Force
    $metadata.sources[$label] = @(Get-ChildItem $core -Filter '*.cs' | Sort-Object Name | ForEach-Object {
        @{ name = $_.Name; sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    })
    $bin = Join-Path $buildRoot "$label/bin"
    $obj = (Join-Path $buildRoot "$label/obj") + '/'
    & dotnet build $project "-p:CoreRoot=$core" "-p:BaseIntermediateOutputPath=$obj" -o $bin --nologo 2>&1 |
        Tee-Object -FilePath (Join-Path $evidence "$label-build.log")
    if ($LASTEXITCODE -ne 0) { throw "$label build failed: $LASTEXITCODE" }
    for ($iteration = 1; $iteration -le $Repetitions; $iteration++) {
        & dotnet (Join-Path $bin 'CompatibilityHarness.dll') (Join-Path $evidence "$label-$iteration.json") 2>&1 |
            Tee-Object -FilePath (Join-Path $evidence "$label-$iteration.log")
        if ($LASTEXITCODE -ne 0) { throw "$label scenario failure: $LASTEXITCODE" }
    }
}
$metadata.harness = @(Get-ChildItem $PSScriptRoot -File | Sort-Object Name | ForEach-Object {
    @{ name = $_.Name; sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
})
$metadata | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $evidence 'metadata.json') -Encoding utf8
$comparisons = @()
for ($iteration = 1; $iteration -le $Repetitions; $iteration++) {
    $baseline = Get-Content (Join-Path $evidence "baseline-$iteration.json") -Raw | ConvertFrom-Json
    $current = Get-Content (Join-Path $evidence "current-$iteration.json") -Raw | ConvertFrom-Json
    foreach ($scenario in $baseline.scenarios.PSObject.Properties.Name) {
        $a = $baseline.scenarios.$scenario | ConvertTo-Json -Depth 30 -Compress
        $b = $current.scenarios.$scenario | ConvertTo-Json -Depth 30 -Compress
        $comparisons += [pscustomobject]@{ iteration = $iteration; scenario = $scenario; equal = ($a -ceq $b) }
    }
}
$comparisons | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $evidence 'comparison.json') -Encoding utf8
$comparisons | Format-Table -AutoSize | Out-String | Tee-Object -FilePath (Join-Path $evidence 'comparison.log')
Get-ChildItem $evidence -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object Name | ForEach-Object {
    ((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $_.Name)
} | Set-Content (Join-Path $evidence 'SHA256SUMS.txt') -Encoding utf8
