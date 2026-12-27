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
    $nativeArguments = $Arguments | ForEach-Object { $_.Replace('"', '') }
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
    Measure-Stage 'dependency-audit' {
        Invoke-Dotnet 'dependency-audit' @('list', ('"' + $project + '"'), 'package', '--vulnerable', '--include-transitive')
        $auditOutput = Get-Content -LiteralPath (Join-Path $reportDir 'dependency-audit.stdout.txt') -Raw
        if ($auditOutput -match 'has the following vulnerable packages|Severity\s+Advisory URL') {
            throw 'NuGet reported vulnerable direct or transitive packages; inspect dependency-audit.stdout.txt'
        }
    }
    Measure-Stage 'build' { Invoke-Dotnet 'build' @('build', ('"' + $project + '"'), '--configuration', 'Release', '--no-restore', ('-bl:"' + $binlog + '"')) }
    $runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src\TiyaPos.Desktop\bin\Release') -Filter 'TiyaPos.Desktop.runtimeconfig.json' -File -Recurse)
    if ($runtimeFiles.Count -ne 1) { throw 'Expected exactly one desktop runtimeconfig' }
    $out = $runtimeFiles[0].DirectoryName
    foreach ($file in @('TiyaPos.Desktop.dll','TiyaPos.Desktop.deps.json','TiyaPos.Desktop.exe')) {
        $path = Join-Path $out $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) { throw "Missing or empty output: $file" }
    }
    $runtime = Get-Content -LiteralPath $runtimeFiles[0].FullName -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'Unexpected target framework' }
    Measure-Stage 'auth-smoke' { & (Join-Path $PSScriptRoot 'smoke_stage60_auth.ps1') -Root $Root }
    if ($LASTEXITCODE -ne 0) { throw 'Authentication smoke failed' }
    Measure-Stage 'operations-smoke' { & (Join-Path $PSScriptRoot 'smoke_stage60_operations.ps1') -Root $Root }
    if ($LASTEXITCODE -ne 0) { throw 'Operations smoke failed' }
    Measure-Stage 'wpf-startup-smoke' { & (Join-Path $PSScriptRoot 'smoke_stage60_wpf_startup.ps1') -Root $Root }
    if ($LASTEXITCODE -ne 0) { throw 'WPF startup smoke failed' }
    $status = 'BUILD, DEPENDENCY AUDIT, AUTH, OPERATIONS, RECOVERY CACHE, CRASH RECOVERY AND WPF STARTUP SMOKE PASSED; HARDWARE NOT TESTED'
    $exitCode = 0
} catch {
    $status = "NOT VERIFIED: $($_.Exception.Message)"
} finally {
    if (Test-Path -LiteralPath $reportDir) {
        @('stage,elapsed_ms') + $timings.ToArray() | Set-Content -LiteralPath $timingPath -Encoding utf8
        @('Stage60 WIP4', $status, 'Scope: desktop Release build, authentication, sales/inventory operations, concurrent sale idempotency, process-crash SQLite transaction rollback plus persisted sales-recovery-cache survival, open-cart reload, legacy SQLite migration, NuGet vulnerability audit and WPF login-window startup', 'Physical hardware and interactive sales workflow not tested') | Set-Content -LiteralPath $report -Encoding utf8
    }
}
exit $exitCode
