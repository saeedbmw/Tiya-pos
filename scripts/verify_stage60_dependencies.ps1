param([switch]$SkipRestore)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\TiyaPos.Desktop\TiyaPos.Desktop.csproj'
$report = Join-Path $root 'stage60-dependency-report.txt'
$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add('Stage60 WIP2 dependency preflight')
try {
    if ($env:OS -ne 'Windows_NT') { throw 'Windows required' }
    $dotnet = Get-Command dotnet -ErrorAction Stop
    $lines.Add("dotnet: $($dotnet.Source)")
    $sdks = & dotnet --list-sdks
    if ($LASTEXITCODE -ne 0) { throw 'SDK listing failed' }
    $lines.AddRange([string[]]$sdks)
    if (-not ($sdks -match '^10\.')) { throw '.NET 10 SDK not found' }
    [xml]$xml = Get-Content -LiteralPath $project -Raw
    $props = @($xml.Project.PropertyGroup)
    if (-not ($props.TargetFramework -contains 'net10.0-windows')) { throw 'Unexpected target framework' }
    if (-not ($props.UseWPF -contains 'true')) { throw 'WPF disabled' }
    foreach ($pkg in $xml.Project.ItemGroup.PackageReference) {
        $lines.Add("Package: $($pkg.Include) $($pkg.Version)")
    }
    foreach ($content in $xml.Project.ItemGroup.Content) {
        $relative = $content.Include -replace '\\', [IO.Path]::DirectorySeparatorChar
        $resolved = Join-Path (Split-Path -Parent $project) $relative
        if (-not (Test-Path -LiteralPath $resolved -PathType Leaf)) { throw "Missing content: $relative" }
        $lines.Add("Content OK: $relative")
    }
    if ($SkipRestore) {
        $lines.Add('RESULT: STATIC PREFLIGHT PASSED; RESTORE SKIPPED')
    } else {
        & dotnet restore $project
        if ($LASTEXITCODE -ne 0) { throw "Restore failed: $LASTEXITCODE" }
        $lines.Add('RESULT: PREFLIGHT AND RESTORE PASSED; BUILD NOT RUN')
    }
} catch {
    $lines.Add("RESULT: FAILED - $_")
    throw
} finally {
    $lines | Set-Content -LiteralPath $report -Encoding UTF8
}
