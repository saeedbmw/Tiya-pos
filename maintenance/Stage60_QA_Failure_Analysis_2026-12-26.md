# Stage 60 QA Failure Analysis — 2026-12-26

Repository: `saeedbmw/Tiya-pos`
Reviewed branch: `qa/stage60-build-fix`
Reviewed commit: `57f78e347384b4cac541633baaa798851dac21f1`
Workflow: [Stage60 QA build](https://github.com/saeedbmw/Tiya-pos/actions/runs/51906518946)
Job: `verify` (job ID `160481739685`)
Artifact: `stage60-qa-build-logs` (artifact ID `17897197290`)

## Result

The workflow completed with **failure**. Checkout, .NET SDK setup, and NuGet restore succeeded. The Release build failed with 3 compiler errors. WPF launch and SQLite integration were not executed.

## Confirmed compiler errors

1. `src/TiyaPos.Desktop/Services/SalesService.cs` — line 65, CS0841:
   `saleId` is assigned inside the INSERT command before its declaration on the following line.
   **Suggested correction:** move `long saleId;` above the `using (var sale = db.CreateCommand())` block. Preserve the existing transaction and INSERT behavior.

2. `src/TiyaPos.Desktop/Services/ReturnsService.cs` — line 118, CS0841:
   `returnId` is assigned inside the INSERT command before its declaration on the following line.
   **Suggested correction:** move `long returnId;` above the `using (var head = db.CreateCommand())` block. Preserve the existing transaction and return-line behavior.

3. `src/TiyaPos.Desktop/Services/BackupService.cs` — line 66, CS1503:
   The LINQ pipeline converts each path string to `FileInfo`, then passes that `FileInfo` object to `Path.GetFileName`, which expects a string/span.
   **Suggested correction:** use `f.Name` (or `Path.GetFileName(f.FullName)`) in the final `BackupInfo` projection. Keep `f.FullName`, `f.LastWriteTime`, and `f.Length` for the other fields.

## Additional warnings

- NuGet restore reports NU1903 for transitive package `SQLitePCLRaw.lib.e_sqlite3 2.1.11`, linked to advisory GHSA-2m69-gcr7-jv3q. This is not one of the 3 compiler errors and did not itself fail restore. Review the dependency graph and compatible patched package versions before changing package pins.
- `SalesViewModel.cs(258,32)`: CS0067, unused `RelayCommand.CanExecuteChanged` event. Warning only; not a build blocker.

## Ownership / safety

This report is diagnostic only. Account B did **not** modify `qa/stage60-build-fix` or any Stage 60 source files because that branch is owned by Account A under the collaboration protocol. No changes were made to `main`, `import/stage60-wip4`, `import/previous-account-history`, or the QA branch.

## Required next steps

1. Account A applies the three focused compile fixes on its QA branch.
2. Re-run the same Stage60 QA workflow.
3. If Release build passes, continue with runtime launch, SQLite initialization/integration, and automated tests; the current workflow only establishes desktop Release compilation and output-file checks.
4. Review the SQLitePCLRaw advisory separately and update the dependency only after compatibility validation.

Status: **BLOCKED — 3 confirmed compile errors; fixes not applied by Account B.**
