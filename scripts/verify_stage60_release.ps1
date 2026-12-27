[CmdletBinding()]
param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$reportDir = Join-Path $Root 'artifacts\stage60-wip4'
$project = Join-Path $Root 'src\TiyaPos.Desktop\TiyaPos.Desktop.csproj'
$report = Join-Path $reportDir 'result.txt'
$binlog = Join-Path $reportDir 'build.binlog'
$exitCode = 1
$status = 'NOT VERIFIED'
$timings = [System.Collections.Generic.List[string]]::new()
$timingPath = Join-Path $reportDir 'timings.csv'
function Measure-Stage([string]$Name, [scriptblock]$Action) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { & $Action } finally {
        $watch.Stop()
        $timings.Add(('{0},{1}' -f $Name, $watch.ElapsedMilliseconds))
        Write-Host ('STAGE60 TIMING {0}: {1} ms' -f $Name, $watch.ElapsedMilliseconds)
    }
}
function Invoke-Dotnet([string]$Name, [string[]]$Arguments) {
    $stdout = Join-Path $reportDir "$Name.stdout.txt"
    $stderr = Join-Path $reportDir "$Name.stderr.txt"
    $nativeArguments = $Arguments | ForEach-Object { $_ -replace '^"|"
}
try {
    New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
    if ($env:OS -ne 'Windows_NT') { throw 'Windows required' }
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Desktop project missing' }
    if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '.NET SDK missing' }
    $sdkText = & dotnet.exe --list-sdks
    if ($LASTEXITCODE -ne 0) { throw 'Cannot list SDKs' }
    $sdkText | Set-Content (Join-Path $reportDir 'sdks.txt') -Encoding utf8
    if (-not ($sdkText -match '^10\.')) { throw '.NET 10 SDK missing' }
    Measure-Stage 'restore' { Invoke-Dotnet 'restore' @('restore', ('"' + $project + '"')) }
    Measure-Stage 'build' { Invoke-Dotnet 'build' @('build', ('"' + $project + '"'), '--configuration', 'Release', '--no-restore', ('-bl:"' + $binlog + '"')) }
    $runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src\TiyaPos.Desktop\bin\Release') -Filter 'TiyaPos.Desktop.runtimeconfig.json' -File -Recurse)
    if ($runtimeFiles.Count -ne 1) { throw 'Expected exactly one desktop runtimeconfig' }
    $out = $runtimeFiles[0].DirectoryName
    foreach ($file in @('TiyaPos.Desktop.dll','TiyaPos.Desktop.deps.json')) {
        $path = Join-Path $out $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) { throw "Missing or empty output: $file" }
    }
    $runtime = Get-Content -LiteralPath $runtimeFiles[0].FullName -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'Unexpected target framework' }
    Measure-Stage 'smoke' { & (Join-Path $PSScriptRoot 'smoke_stage60_auth.ps1') -Root $Root }
    $status = 'BUILD AND AUTH SMOKE PASSED; WPF AND HARDWARE NOT TESTED'
    $exitCode = 0
} catch {
    $status = "NOT VERIFIED: $($_.Exception.Message)"
} finally {
    if (Test-Path -LiteralPath $reportDir) {
        @('stage,elapsed_ms') + $timings.ToArray() | Set-Content -LiteralPath $timingPath -Encoding utf8
        @('Stage60 WIP4', $status, 'Scope: desktop Release build and isolated authentication smoke', 'WPF launch and hardware not executed') | Set-Content -LiteralPath $report -Encoding utf8
    }
}
exit $exitCode
, '' -replace '^(-bl:)"(.*)"
}
try {
    New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
    if ($env:OS -ne 'Windows_NT') { throw 'Windows required' }
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Desktop project missing' }
    if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '.NET SDK missing' }
    $sdkText = & dotnet.exe --list-sdks
    if ($LASTEXITCODE -ne 0) { throw 'Cannot list SDKs' }
    $sdkText | Set-Content (Join-Path $reportDir 'sdks.txt') -Encoding utf8
    if (-not ($sdkText -match '^10\.')) { throw '.NET 10 SDK missing' }
    Measure-Stage 'restore' { Invoke-Dotnet 'restore' @('restore', ('"' + $project + '"')) }
    Measure-Stage 'build' { Invoke-Dotnet 'build' @('build', ('"' + $project + '"'), '--configuration', 'Release', '--no-restore', ('-bl:"' + $binlog + '"')) }
    $runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src\TiyaPos.Desktop\bin\Release') -Filter 'TiyaPos.Desktop.runtimeconfig.json' -File -Recurse)
    if ($runtimeFiles.Count -ne 1) { throw 'Expected exactly one desktop runtimeconfig' }
    $out = $runtimeFiles[0].DirectoryName
    foreach ($file in @('TiyaPos.Desktop.dll','TiyaPos.Desktop.deps.json')) {
        $path = Join-Path $out $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) { throw "Missing or empty output: $file" }
    }
    $runtime = Get-Content -LiteralPath $runtimeFiles[0].FullName -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'Unexpected target framework' }
    Measure-Stage 'smoke' { & (Join-Path $PSScriptRoot 'smoke_stage60_auth.ps1') -Root $Root }
    $status = 'BUILD AND AUTH SMOKE PASSED; WPF AND HARDWARE NOT TESTED'
    $exitCode = 0
} catch {
    $status = "NOT VERIFIED: $($_.Exception.Message)"
} finally {
    if (Test-Path -LiteralPath $reportDir) {
        @('stage,elapsed_ms') + $timings.ToArray() | Set-Content -LiteralPath $timingPath -Encoding utf8
        @('Stage60 WIP4', $status, 'Scope: desktop Release build and isolated authentication smoke', 'WPF launch and hardware not executed') | Set-Content -LiteralPath $report -Encoding utf8
    }
}
exit $exitCode
, '$1$2' }
    & dotnet.exe @nativeArguments 1> $stdout 2> $stderr
    $code = $LASTEXITCODE
    if ($code -ne 0) { throw "$Name failed with exit code $code" }
}
try {
    New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
    if ($env:OS -ne 'Windows_NT') { throw 'Windows required' }
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Desktop project missing' }
    if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '.NET SDK missing' }
    $sdkText = & dotnet.exe --list-sdks
    if ($LASTEXITCODE -ne 0) { throw 'Cannot list SDKs' }
    $sdkText | Set-Content (Join-Path $reportDir 'sdks.txt') -Encoding utf8
    if (-not ($sdkText -match '^10\.')) { throw '.NET 10 SDK missing' }
    Measure-Stage 'restore' { Invoke-Dotnet 'restore' @('restore', ('"' + $project + '"')) }
    Measure-Stage 'build' { Invoke-Dotnet 'build' @('build', ('"' + $project + '"'), '--configuration', 'Release', '--no-restore', ('-bl:"' + $binlog + '"')) }
    $runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src\TiyaPos.Desktop\bin\Release') -Filter 'TiyaPos.Desktop.runtimeconfig.json' -File -Recurse)
    if ($runtimeFiles.Count -ne 1) { throw 'Expected exactly one desktop runtimeconfig' }
    $out = $runtimeFiles[0].DirectoryName
    foreach ($file in @('TiyaPos.Desktop.dll','TiyaPos.Desktop.deps.json')) {
        $path = Join-Path $out $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) { throw "Missing or empty output: $file" }
    }
    $runtime = Get-Content -LiteralPath $runtimeFiles[0].FullName -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'Unexpected target framework' }
    Measure-Stage 'smoke' { & (Join-Path $PSScriptRoot 'smoke_stage60_auth.ps1') -Root $Root }
    $status = 'BUILD AND AUTH SMOKE PASSED; WPF AND HARDWARE NOT TESTED'
    $exitCode = 0
} catch {
    $status = "NOT VERIFIED: $($_.Exception.Message)"
} finally {
    if (Test-Path -LiteralPath $reportDir) {
        @('stage,elapsed_ms') + $timings.ToArray() | Set-Content -LiteralPath $timingPath -Encoding utf8
        @('Stage60 WIP4', $status, 'Scope: desktop Release build and isolated authentication smoke', 'WPF launch and hardware not executed') | Set-Content -LiteralPath $report -Encoding utf8
    }
}
exit $exitCode
