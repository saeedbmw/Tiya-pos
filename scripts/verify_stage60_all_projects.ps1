[CmdletBinding()]
param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$src = Join-Path $Root 'src'
$reportDir = Join-Path $Root 'artifacts\stage60-wip4'
$report = Join-Path $reportDir 'all-projects.txt'
$status = 'NOT VERIFIED'
$results = [System.Collections.Generic.List[string]]::new()
try {
    New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
    if ($env:OS -ne 'Windows_NT') { throw 'Windows required' }
    if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '.NET SDK missing' }
    $desktop = Join-Path $src 'TiyaPos.Desktop\TiyaPos.Desktop.csproj'
    if (-not (Test-Path -LiteralPath $desktop -PathType Leaf)) { throw 'Desktop project missing; primary verifier must run first' }
    $projects = @(Get-ChildItem -LiteralPath $src -Filter '*.csproj' -File -Recurse |
        Where-Object { $_.FullName -ne $desktop } | Sort-Object FullName)
    if ($projects.Count -lt 4) { throw "Expected at least four non-desktop projects; found $($projects.Count)" }
    foreach ($project in $projects) {
        $name = [IO.Path]::GetFileNameWithoutExtension($project.Name)
        $safe = $name -replace '[^A-Za-z0-9_.-]', '_'
        $restoreOut = Join-Path $reportDir "$safe.restore.stdout.txt"
        $restoreErr = Join-Path $reportDir "$safe.restore.stderr.txt"
        & dotnet.exe restore $project.FullName 1> $restoreOut 2> $restoreErr
        $code = $LASTEXITCODE
        if ($code -ne 0) { throw "Restore failed for $name (exit $code); see $restoreErr" }
        $auditOut = Join-Path $reportDir "$safe.dependency-audit.stdout.txt"
        $auditErr = Join-Path $reportDir "$safe.dependency-audit.stderr.txt"
        & dotnet.exe list $project.FullName package --vulnerable --include-transitive 1> $auditOut 2> $auditErr
        $code = $LASTEXITCODE
        if ($code -ne 0) { throw "Dependency vulnerability audit failed for $name (exit $code); see $auditErr" }
        $auditText = Get-Content -LiteralPath $auditOut -Raw
        if ($auditText -match 'has the following vulnerable packages|Severity\s+Advisory URL') {
            throw "Vulnerable direct or transitive packages found in $name; see $auditOut"
        }
        $buildOut = Join-Path $reportDir "$safe.build.stdout.txt"
        $buildErr = Join-Path $reportDir "$safe.build.stderr.txt"
        & dotnet.exe build $project.FullName --configuration Release --no-restore 1> $buildOut 2> $buildErr
        $code = $LASTEXITCODE
        if ($code -ne 0) { throw "Release build failed for $name (exit $code); see $buildErr" }
        $results.Add("${name}: RESTORE PASS; VULNERABILITY AUDIT PASS; RELEASE BUILD PASS")
        Write-Host "STAGE60 PROJECT PASS: $name"
    }
    $status = "PASS: Desktop verified by verify_stage60_release.ps1; $($projects.Count) additional projects restored and built."
} catch {
    $status = "FAIL: $($_.Exception.Message)"
    throw
} finally {
    @('Stage60 additional project verification', $status, '', $results.ToArray()) |
        Set-Content -LiteralPath $report -Encoding utf8
}
