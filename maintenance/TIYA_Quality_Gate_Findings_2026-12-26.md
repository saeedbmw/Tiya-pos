# TIYA Quality Gate Findings — 2026-12-26

Repository: `saeedbmw/Tiya-pos`
Workflow: [TIYA POS - Automated Quality Gate](https://github.com/saeedbmw/Tiya-pos/actions/runs/51905329063)
Branch/commit tested: `tiya-auto-maintenance` / `ca1887ea130738d30f8d61db6350270f9ed8ce23`

## Result

- Static validation: **passed** (Python verification scripts compiled; project XML and tracked XAML XML validated).
- .NET 10 build of every project under `src`: **failed**.
- Test step: skipped because the build job failed before reaching it.
- `TiyaPos.SecureGateway.csproj`: build succeeded.
- `TiyaPos.Desktop.csproj`: 51 compiler errors in this older tested commit.
- `TiyaPos.ManagerApi.csproj`: 1 compiler error, CS8803 at `Program.cs:1207` (top-level statements occur after namespace/type declarations).
- `TiyaPos.RelayAgent.csproj`: 5 compiler errors, CS8421 at `Program.cs:68,158,163,168,172` (static local functions capture `powerManagement`).
- `TiyaPos.RelayServer.csproj`: 1 compiler error, CS8803 at `Program.cs:375` (top-level statements occur after namespace/type declarations).

## Desktop errors in this tested commit

The desktop project's 51 errors were dominated by:
- Missing `System.IO` symbols in `FeatureProfile.cs` and `BackupService.cs` (`Path`, `File`, `Directory`, `FileInfo`, `InvalidDataException`, `FileNotFoundException`).
- Unsupported `SqliteConnection.LastInsertRowId` references in `ShiftService.cs`, `SalesService.cs`, `ReturnsService.cs`, `ReportsService.cs`, and `InventoryService.cs`.

Important: this Quality Gate run tested commit `ca1887e`, not the later QA commit `57f78e3`. The later isolated Stage60 QA run on `57f78e3` reduced the desktop Release build blockers to 3 confirmed errors, recorded in `Stage60_QA_Failure_Analysis_2026-12-26.md`. Do not treat the older 51-error result as the current count.

## Dependency warnings

The build reported NU1903 high-severity vulnerability warnings for:
- `SQLitePCLRaw.lib.e_sqlite3 2.1.11` — GHSA-2m69-gcr7-jv3q
- `Newtonsoft.Json 10.0.3` — GHSA-5crp-9r3c-p9vr

These are dependency audit warnings, not the compiler errors listed above. Review transitive/direct dependency paths and compatible patched versions before changing package references.

## Scope / ownership

This is a read-only diagnosis of the CI run. No source code was modified by Account B. The Stage60 QA source branch remains under Account A's ownership. No merge or changes to `main` were performed.

Status: **BUILD FAILED on the tested maintenance commit; later QA commit has a separate, smaller set of 3 desktop compiler errors.**
