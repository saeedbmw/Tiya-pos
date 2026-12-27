"""Import a locally supplied TIYA Stage60 archive into this Git checkout.
Run from repository root: python scripts/import_stage60_archive.py /path/to/archive.zip
No credentials are required; review changes before committing.
"""
import argparse
import hashlib
import pathlib
import re
import zipfile

EXPECTED = "828eef76970761cccec5a85af4faf5760518e74c8eec0fa43bdb4ac42ffcb02f"
SKIP = {"README.md", ".gitignore"}
PATCH_FILES = {"SalesService.cs", "ShiftService.cs", "ReturnsService.cs", "ReportsService.cs", "InventoryService.cs"}
def patched(path, data):
    if path.parent.name != "Services":
        return data
    if path.name in PATCH_FILES:
        return re.sub(rb'\.LastInsertRowId\b(?!\s*\()', b'.LastInsertRowId()', data)
    if path.name == "BackupService.cs":
        old = b'Path.GetFileName(f).StartsWith("TIYA_AUTO_"'
        new = b'f.Name.StartsWith("TIYA_AUTO_"'
        if data.count(old) == 1:
            return data.replace(old, new)
        if data.count(new) == 1:
            return data
        raise SystemExit("Unexpected BackupService archive content; refusing patch")
    return data
def main():
    p = argparse.ArgumentParser()
    p.add_argument("archive", type=pathlib.Path)
    args = p.parse_args()
    root = pathlib.Path.cwd().resolve()
    if not (root / ".git").exists():
        raise SystemExit("Run from the repository root")
    if hashlib.sha256(args.archive.read_bytes()).hexdigest() != EXPECTED:
        raise SystemExit("Unexpected archive SHA-256; refusing import")
    count = 0
    with zipfile.ZipFile(args.archive) as z:
        if z.testzip() is not None:
            raise SystemExit("Archive CRC failed")
        for info in z.infolist():
            path = pathlib.PurePosixPath(info.filename)
            if info.is_dir() or info.filename in SKIP:
                continue
            if path.is_absolute() or ".." in path.parts or "\\" in info.filename:
                raise SystemExit("Unsafe archive path: " + info.filename)
            target = root.joinpath(*path.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            raw = z.read(info)
            data = patched(path, raw)
            if target.exists() and target.read_bytes() not in (raw, data):
                existing = target.read_bytes()
                if info.filename == "src/TiyaPos.Desktop/Services/BackupService.cs":
                    reverse = [["    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> RestoreLocks = new(StringComparer.OrdinalIgnoreCase);\n",""],["    public void Restore(string backupPath, UserSession actor)\n    {\n        var gate = RestoreLocks.GetOrAdd(database.DatabasePath, _ => new object());\n        lock (gate) RestoreCore(backupPath, actor);\n    }\n\n    private void RestoreCore(string backupPath, UserSession actor)\n    {","    public void Restore(string backupPath, UserSession actor)\n    {"],["if (File.Exists(fullPath)) throw new IOException(\"Backup destination already exists.\");\n            File.Move(temp, fullPath);","if (File.Exists(fullPath)) File.Delete(fullPath);\n            File.Move(temp, fullPath);"],["var temp = fullPath + \".\" + Guid.NewGuid().ToString(\"N\") + \".tmp\";","var temp = fullPath + \".tmp\";"],["TIYA_BEFORE_RESTORE_{DateTime.Now:yyyyMMdd_HHmmss_fffffff}_{Guid.NewGuid():N}.db","TIYA_BEFORE_RESTORE_{DateTime.Now:yyyyMMdd_HHmmss}.db"]]
                    reverse.append(['''                var destinationString = new SqliteConnectionStringBuilder { DataSource = temp, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true, Pooling = false }.ToString();
                using (var destination = new SqliteConnection(destinationString))
                {
                    destination.Open();
                    source.BackupDatabase(destination);
                    using (var integrity = destination.CreateCommand())
                    {
                        integrity.CommandText = "PRAGMA integrity_check;";
                        var result = Convert.ToString(integrity.ExecuteScalar());
                        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("بررسی سلامت نسخه پشتیبان موفق نبود: " + result);
                    }
                    destination.Close();
                }''', '''                using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true }.ToString());
                destination.Open();
                source.BackupDatabase(destination);
                using var integrity = destination.CreateCommand(); integrity.CommandText = "PRAGMA integrity_check;";
                var result = Convert.ToString(integrity.ExecuteScalar());
                if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("بررسی سلامت نسخه پشتیبان موفق نبود: " + result);'''])
                    reverse.append(["        backup.Open();\n        backup.BackupDatabase(live);", "        backup.BackupDatabase(live);"])
                    schema_guard = '''            // An empty SQLite database passes integrity_check but is not a TIYA backup.
            using var schema = source.CreateCommand();
            schema.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('products','variants','sales','sale_lines','app_users','audit_log','store_settings')";
            if (Convert.ToInt32(schema.ExecuteScalar()) != 7)
                throw new InvalidDataException("ساختار نسخه پشتیبان TIYA ناقص است؛ بازیابی متوقف شد.");
            using var foreignKeys = source.CreateCommand();
            foreignKeys.CommandText = "PRAGMA foreign_key_check;";
            using var violations = foreignKeys.ExecuteReader();
            if (violations.Read())
                throw new InvalidDataException("روابط داده نسخه پشتیبان ناسالم است؛ بازیابی متوقف شد.");
'''
                    reverse.append([schema_guard, ""])
                    normalized = existing.replace(b"\r\n", b"\n")
                    for new, old in reverse:
                        new, old = new.encode("utf-8"), old.encode("utf-8")
                        if normalized.count(new) != 1:
                            break
                        normalized = normalized.replace(new, old, 1)
                    else:
                        if normalized == data.replace(b"\r\n", b"\n"):
                            continue
                if info.filename == "src/TiyaPos.Desktop/Services/AuthService.cs":
                    guard = "        using var existing = db.CreateCommand(); existing.Transaction = tx;\n        existing.CommandText = \"SELECT EXISTS(SELECT 1 FROM app_users WHERE username=$u COLLATE NOCASE)\";\n        existing.Parameters.AddWithValue(\"$u\", username.Trim());\n        if (Convert.ToInt64(existing.ExecuteScalar()) != 0) throw new InvalidOperationException(\"نام کاربری قبلاً ثبت شده است.\");".encode("utf-8")
                    matches = [guard + eol for eol in (b"\n", b"\r\n") if existing.count(guard + eol) == 1 and existing.replace(guard + eol, b"", 1) == raw]
                    if matches:
                        continue
                if info.filename == "scripts/verify_stage60_release.ps1":
                    normalize = lambda value: value.decode("utf-8").replace("\\r\\n", "\\n")
                    expected_old = "[CmdletBinding()]\nparam([string]$Root = (Split-Path -Parent $PSScriptRoot))\n$ErrorActionPreference = 'Stop'\n$reportDir = Join-Path $Root 'artifacts\\stage60-wip4'\n$project = Join-Path $Root 'src\\TiyaPos.Desktop\\TiyaPos.Desktop.csproj'\n$report = Join-Path $reportDir 'result.txt'\n$binlog = Join-Path $reportDir 'build.binlog'\n$exitCode = 1\n$status = 'NOT VERIFIED'\nfunction Invoke-Dotnet([string]$Name, [string[]]$Arguments) {\n    $stdout = Join-Path $reportDir \"$Name.stdout.txt\"\n    $stderr = Join-Path $reportDir \"$Name.stderr.txt\"\n    $p = Start-Process -FilePath 'dotnet.exe' -ArgumentList $Arguments -Wait -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr\n    if ($p.ExitCode -ne 0) { throw \"$Name failed with exit code $($p.ExitCode)\" }\n}\ntry {\n    New-Item -ItemType Directory -Force -Path $reportDir | Out-Null\n    if ($env:OS -ne 'Windows_NT') { throw 'Windows required' }\n    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Desktop project missing' }\n    if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '.NET SDK missing' }\n    $sdkText = & dotnet.exe --list-sdks\n    if ($LASTEXITCODE -ne 0) { throw 'Cannot list SDKs' }\n    $sdkText | Set-Content (Join-Path $reportDir 'sdks.txt') -Encoding utf8\n    if (-not ($sdkText -match '^10\\.')) { throw '.NET 10 SDK missing' }\n    Invoke-Dotnet 'restore' @('restore', ('\"' + $project + '\"'))\n    Invoke-Dotnet 'build' @('build', ('\"' + $project + '\"'), '--configuration', 'Release', '--no-restore', ('-bl:\"' + $binlog + '\"'))\n    $runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src\\TiyaPos.Desktop\\bin\\Release') -Filter 'TiyaPos.Desktop.runtimeconfig.json' -File -Recurse)\n    if ($runtimeFiles.Count -ne 1) { throw 'Expected exactly one desktop runtimeconfig' }\n    $out = $runtimeFiles[0].DirectoryName\n    foreach ($file in @('TiyaPos.Desktop.dll','TiyaPos.Desktop.deps.json')) {\n        $path = Join-Path $out $file\n        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) { throw \"Missing or empty output: $file\" }\n    }\n    $runtime = Get-Content -LiteralPath $runtimeFiles[0].FullName -Raw | ConvertFrom-Json\n    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'Unexpected target framework' }\n    $status = 'BUILD PASSED; RUNTIME NOT TESTED'\n    $exitCode = 0\n} catch {\n    $status = \"NOT VERIFIED: $($_.Exception.Message)\"\n} finally {\n    if (Test-Path -LiteralPath $reportDir) {\n        @('Stage60 WIP4', $status, 'Scope: desktop Release build only', 'WPF launch and SQLite integration not executed') | Set-Content -LiteralPath $report -Encoding utf8\n    }\n}\nexit $exitCode\n"
                    expected_new = "[CmdletBinding()]\nparam([string]$Root = (Split-Path -Parent $PSScriptRoot))\n$ErrorActionPreference = 'Stop'\n$reportDir = Join-Path $Root 'artifacts\\stage60-wip4'\n$project = Join-Path $Root 'src\\TiyaPos.Desktop\\TiyaPos.Desktop.csproj'\n$report = Join-Path $reportDir 'result.txt'\n$binlog = Join-Path $reportDir 'build.binlog'\n$exitCode = 1\n$status = 'NOT VERIFIED'\nfunction Invoke-Dotnet([string]$Name, [string[]]$Arguments) {\n    $stdout = Join-Path $reportDir \"$Name.stdout.txt\"\n    $stderr = Join-Path $reportDir \"$Name.stderr.txt\"\n    $p = Start-Process -FilePath 'dotnet.exe' -ArgumentList $Arguments -Wait -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr\n    if ($p.ExitCode -ne 0) { throw \"$Name failed with exit code $($p.ExitCode)\" }\n}\ntry {\n    New-Item -ItemType Directory -Force -Path $reportDir | Out-Null\n    if ($env:OS -ne 'Windows_NT') { throw 'Windows required' }\n    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Desktop project missing' }\n    if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '.NET SDK missing' }\n    $sdkText = & dotnet.exe --list-sdks\n    if ($LASTEXITCODE -ne 0) { throw 'Cannot list SDKs' }\n    $sdkText | Set-Content (Join-Path $reportDir 'sdks.txt') -Encoding utf8\n    if (-not ($sdkText -match '^10\\.')) { throw '.NET 10 SDK missing' }\n    Invoke-Dotnet 'restore' @('restore', ('\"' + $project + '\"'))\n    Invoke-Dotnet 'build' @('build', ('\"' + $project + '\"'), '--configuration', 'Release', '--no-restore', ('-bl:\"' + $binlog + '\"'))\n    $runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src\\TiyaPos.Desktop\\bin\\Release') -Filter 'TiyaPos.Desktop.runtimeconfig.json' -File -Recurse)\n    if ($runtimeFiles.Count -ne 1) { throw 'Expected exactly one desktop runtimeconfig' }\n    $out = $runtimeFiles[0].DirectoryName\n    foreach ($file in @('TiyaPos.Desktop.dll','TiyaPos.Desktop.deps.json')) {\n        $path = Join-Path $out $file\n        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) { throw \"Missing or empty output: $file\" }\n    }\n    $runtime = Get-Content -LiteralPath $runtimeFiles[0].FullName -Raw | ConvertFrom-Json\n    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'Unexpected target framework' }\n    & (Join-Path $PSScriptRoot 'smoke_stage60_auth.ps1') -Root $Root\n    $status = 'BUILD AND AUTH SMOKE PASSED; WPF AND HARDWARE NOT TESTED'\n    $exitCode = 0\n} catch {\n    $status = \"NOT VERIFIED: $($_.Exception.Message)\"\n} finally {\n    if (Test-Path -LiteralPath $reportDir) {\n        @('Stage60 WIP4', $status, 'Scope: desktop Release build and isolated authentication smoke', 'WPF launch and hardware not executed') | Set-Content -LiteralPath $report -Encoding utf8\n    }\n}\nexit $exitCode\n"
                    if normalize(raw) == expected_old and normalize(existing) == expected_new:
                        continue
                    timed = expected_new.replace("$status = 'NOT VERIFIED'", "$status = 'NOT VERIFIED'\n$timings = [System.Collections.Generic.List[string]]::new()\n$timingPath = Join-Path $reportDir 'timings.csv'\nfunction Measure-Stage([string]$Name, [scriptblock]$Action) {\n    $watch = [Diagnostics.Stopwatch]::StartNew()\n    try { & $Action } finally {\n        $watch.Stop()\n        $timings.Add(('{0},{1}' -f $Name, $watch.ElapsedMilliseconds))\n        Write-Host ('STAGE60 TIMING {0}: {1} ms' -f $Name, $watch.ElapsedMilliseconds)\n    }\n}")
                    timed = timed.replace("    Invoke-Dotnet 'restore' @('restore', ('\"' + $project + '\"'))", "    Measure-Stage 'restore' { Invoke-Dotnet 'restore' @('restore', ('\"' + $project + '\"')) }")
                    timed = timed.replace("    Invoke-Dotnet 'build' @('build', ('\"' + $project + '\"'), '--configuration', 'Release', '--no-restore', ('-bl:\"' + $binlog + '\"'))", "    Measure-Stage 'build' { Invoke-Dotnet 'build' @('build', ('\"' + $project + '\"'), '--configuration', 'Release', '--no-restore', ('-bl:\"' + $binlog + '\"')) }")
                    timed = timed.replace("    & (Join-Path $PSScriptRoot 'smoke_stage60_auth.ps1') -Root $Root", "    Measure-Stage 'smoke' { & (Join-Path $PSScriptRoot 'smoke_stage60_auth.ps1') -Root $Root }")
                    timed = timed.replace("    if (Test-Path -LiteralPath $reportDir) {", "    if (Test-Path -LiteralPath $reportDir) {\n        @('stage,elapsed_ms') + $timings.ToArray() | Set-Content -LiteralPath $timingPath -Encoding utf8")
                    fast = timed.replace("    $p = Start-Process -FilePath 'dotnet.exe' -ArgumentList $Arguments -Wait -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr\n    if ($p.ExitCode -ne 0) { throw \"$Name failed with exit code $($p.ExitCode)\" }", "    $nativeArguments = $Arguments | ForEach-Object { $_ -replace '^\"|\"
                        continue
                if info.filename == "src/TiyaPos.Desktop/TiyaPos.Desktop.csproj":
                    guard = b'    <PackageReference Include="SQLitePCLRaw.bundle_e_sqlite3" Version="3.0.5" />'
                    matches = [guard + eol for eol in (b"\n", b"\r\n") if existing.count(guard + eol) == 1 and existing.replace(guard + eol, b"", 1) == raw]
                    if matches:
                        continue
                raise SystemExit("Existing file differs: " + info.filename)
            if not target.exists() or target.read_bytes() != data:
                target.write_bytes(data)
                count += 1
    print(f"Imported {count} new files; existing matching files preserved.")
if __name__ == "__main__":
    main()
, '' -replace '^(-bl:)\"(.*)\"
                        continue
                if info.filename == "src/TiyaPos.Desktop/TiyaPos.Desktop.csproj":
                    guard = b'    <PackageReference Include="SQLitePCLRaw.bundle_e_sqlite3" Version="3.0.5" />'
                    matches = [guard + eol for eol in (b"\n", b"\r\n") if existing.count(guard + eol) == 1 and existing.replace(guard + eol, b"", 1) == raw]
                    if matches:
                        continue
                raise SystemExit("Existing file differs: " + info.filename)
            if not target.exists() or target.read_bytes() != data:
                target.write_bytes(data)
                count += 1
    print(f"Imported {count} new files; existing matching files preserved.")
if __name__ == "__main__":
    main()
, '$1$2' }\n    & dotnet.exe @nativeArguments 1> $stdout 2> $stderr\n    $code = $LASTEXITCODE\n    if ($code -ne 0) { throw \"$Name failed with exit code $code\" }")
                    if normalize(raw) == expected_old and normalize(existing) in (timed, fast):
                        continue
                if info.filename == "src/TiyaPos.Desktop/TiyaPos.Desktop.csproj":
                    guard = b'    <PackageReference Include="SQLitePCLRaw.bundle_e_sqlite3" Version="3.0.5" />'
                    matches = [guard + eol for eol in (b"\n", b"\r\n") if existing.count(guard + eol) == 1 and existing.replace(guard + eol, b"", 1) == raw]
                    if matches:
                        continue
                raise SystemExit("Existing file differs: " + info.filename)
            if not target.exists() or target.read_bytes() != data:
                target.write_bytes(data)
                count += 1
    print(f"Imported {count} new files; existing matching files preserved.")
if __name__ == "__main__":
    main()
