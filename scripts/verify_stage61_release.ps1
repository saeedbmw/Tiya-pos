[CmdletBinding()]
param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$reportDir = Join-Path $Root 'artifacts\stage61-qa'
$project = Join-Path $Root 'src\TiyaPos.Desktop\TiyaPos.Desktop.csproj'
$report = Join-Path $reportDir 'result.txt'
$binlog = Join-Path $reportDir 'build.binlog'
$exitCode = 1
$status = 'NOT VERIFIED'

function Show-ProcessLog([string]$Path) {
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        Write-Host "----- $([IO.Path]::GetFileName($Path)) (last 80 lines) -----"
        Get-Content -LiteralPath $Path -Tail 80
    }
}

function Invoke-Dotnet([string]$Name, [string[]]$Arguments, [int]$TimeoutSeconds) {
    $stdout = Join-Path $reportDir "$Name.stdout.txt"
    $stderr = Join-Path $reportDir "$Name.stderr.txt"
    $process = $null
    try {
        $process = Start-Process -FilePath 'dotnet.exe' -ArgumentList $Arguments -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            try { $process.Kill($true) } catch { }
            $process.WaitForExit()
            throw "$Name timed out after $TimeoutSeconds seconds; process tree terminated"
        }
        if ($process.ExitCode -ne 0) { throw "$Name failed with exit code $($process.ExitCode)" }
    } finally {
        Show-ProcessLog $stdout
        Show-ProcessLog $stderr
    }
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
    Invoke-Dotnet 'restore' @('restore', ('"' + $project + '"')) 480
    Invoke-Dotnet 'build' @('build', ('"' + $project + '"'), '--configuration', 'Release', '--no-restore', ('-bl:"' + $binlog + '"')) 600
    $runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src\TiyaPos.Desktop\bin\Release') -Filter 'TiyaPos.Desktop.runtimeconfig.json' -File -Recurse)
    if ($runtimeFiles.Count -ne 1) { throw 'Expected exactly one desktop runtimeconfig' }
    $out = $runtimeFiles[0].DirectoryName
    foreach ($file in @('TiyaPos.Desktop.dll','TiyaPos.Desktop.deps.json')) {
        $path = Join-Path $out $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
            throw "Missing or empty output: $file"
        }
    }
    $runtime = Get-Content -LiteralPath $runtimeFiles[0].FullName -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'Unexpected target framework' }
    $status = 'BUILD PASSED; RUNTIME AND WPF UI NOT TESTED'
    $exitCode = 0
} catch {
    $status = "NOT VERIFIED: $($_.Exception.Message)"
    Write-Error $status
} finally {
    if (Test-Path -LiteralPath $reportDir) {
        @('Stage61 Release verification', $status, 'Scope: Windows .NET 10 restore, Release build and output validation', 'SQLite integration is executed separately by TiyaPos.Stage61.Tests', 'WPF interactive UI and physical payment-terminal authorization are not exercised') |
            Set-Content -LiteralPath $report -Encoding utf8
    }
}
exit $exitCode
