[CmdletBinding()]
param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$temp = Join-Path ([IO.Path]::GetTempPath()) ("tiya-wpf-startup-" + [guid]::NewGuid())
$oldDb = $env:TIYA_DB_PATH
$process = $null
try {
    New-Item -ItemType Directory -Force -Path $temp | Out-Null
    $env:TIYA_DB_PATH = Join-Path $temp 'wpf-startup.db'
    $desktopRoot = Join-Path $Root 'src\TiyaPos.Desktop\bin\Release'
    $executables = @(Get-ChildItem -LiteralPath $desktopRoot -Filter 'TiyaPos.Desktop.exe' -File -Recurse)
    if ($executables.Count -ne 1) { throw "Expected one WPF executable; found $($executables.Count)" }
    $exe = $executables[0].FullName
    $process = Start-Process -FilePath $exe -WorkingDirectory $executables[0].DirectoryName -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $windowTitle = ''
    while ([DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 400
        $current = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
        if (-not $current) { throw "WPF process exited before displaying login UI (exit code $($process.ExitCode))." }
        $current.Refresh()
        $windowTitle = $current.MainWindowTitle
        if ($windowTitle -eq 'ورود به TIYA POS') { break }
    }
    if ($windowTitle -ne 'ورود به TIYA POS') {
        throw "WPF process remained alive but login window was not detected. MainWindowTitle='$windowTitle'."
    }
    if (-not (Test-Path -LiteralPath $env:TIYA_DB_PATH -PathType Leaf)) {
        throw 'WPF startup did not initialize the isolated SQLite database.'
    }
    Write-Host "WPF STARTUP SMOKE PASSED: login window detected; isolated database initialized."
} finally {
    if ($process) {
        $current = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
        if ($current) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
    }
    $env:TIYA_DB_PATH = $oldDb
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue }
}
