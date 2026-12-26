$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\TiyaPos.Desktop\TiyaPos.Desktop.csproj'
$report = Join-Path $root 'stage60-build-report.txt'
$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add('Stage60 desktop build verification')
try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET SDK not found' }
    $sdks = & dotnet --list-sdks
    $lines.AddRange([string[]]$sdks)
    if (-not ($sdks -match '^10\.')) { throw '.NET 10 SDK not found' }
    if ($env:OS -ne 'Windows_NT') { throw 'Windows required for this WPF verification' }
    & dotnet restore $project
    if ($LASTEXITCODE -ne 0) { throw "Restore failed: $LASTEXITCODE" }
    & dotnet build $project --configuration Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $LASTEXITCODE" }
    $lines.Add('RESULT: BUILD PASSED')
    $lines.Add('Runtime and database integration tests not executed')
} catch {
    $lines.Add("RESULT: NOT VERIFIED - $_")
    throw
} finally {
    $lines | Set-Content -LiteralPath $report -Encoding UTF8
}
