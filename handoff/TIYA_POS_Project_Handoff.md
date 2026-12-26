# TIYA POS — Project Handoff

## Project objective
A lightweight, low-cost Windows POS for a small clothing store with one manager and one seller. The store name is «بوتیک وحید». Online store integration is WordPress + WooCommerce. The local POS must support core offline selling and later synchronization.

## Target environment
- HP ZBook 15 G2
- Intel Core i7-4810MQ
- RAM: 8 GB now; 16 GB planned
- SSD: 256 GB
- Windows 10 Pro 22H2, OS build 19045.6456
- .NET SDK 10.0.405; runtimes 10.0.16 were reported installed
- Verify .NET 10 compatibility on this exact Windows 10 installation; do not assume it.

## Confirmed v1 scope
- Sales and invoices; basic returns/exchanges
- Products and size/color variants with independent barcodes
- Basic purchasing and stock intake; one warehouse
- Basic customers, debt, and settlement
- Basic sales/financial reports
- Invoice/barcode printing
- Essential WooCommerce synchronization
- Backup/restore and a separate in-progress-operation Recovery Cache
- Manager/seller roles and audit log
- Customer display
- Multiple payment methods
- Automated report delivery through a selected messenger, subject to a real API connection and test

## Explicitly deferred / disabled for v1
- Remote live viewing/control, remote shutdown/restart, Wake-on-LAN
- Passkeys
- Complex multi-staff / enterprise functions
- Other optional features beyond the two retained extras: multiple payment methods and automated messenger reports
- Do not reintroduce deferred items without explicit user approval.

## Critical business rules
- Display currency is toman; card-terminal amount, if later integrated, is rial.
- Seller must not see purchase cost or profit/loss.
- Seller may cancel an invoice only with a reason and immutable audit record.
- Sensitive operations require manager authorization and audit.
- Offline sales must remain available; synchronization resumes when online.
- Recovery Cache is not a full backup. It stores incomplete operations at a configurable interval (default target 5 minutes) and clears after successful commit.
- Card terminal integration is not verified; treat card payments as manually recorded until hardware tests prove otherwise.
- Bale messenger was preferred over Telegram, but API access and delivery are unverified.

## Git branches and safety
- `main` is the default branch and was not modified.
- `import/stage60-wip4` contains the existing WIP4 archive and partial repository scaffolding.
- `import/previous-account-history` is the archival/documentation branch.
- Do not overwrite Stage60 WIP4 or promote it to latest without full diff and verification.

## Source archive evidence
See `history/STAGES_INDEX.md` for the evidence-based inventory. Stage57 and Stage59 archives were checked from Library; Stage60 WIP4 archive is in GitHub. Stage58 ZIP was not located. Binary transfer of the historical Library ZIPs is still pending.

## Current Stage59/Stage60 notes
Stage59 implements further recovery-cache and idempotency protections in the reported candidate. Its transfer report lists 54/54 script-level checks over Stages57–59 and structural parsing of 19 XML/XAML/project files. The report explicitly states that C#/WPF build and runtime were not tested.
Stage60 WIP4 README reports 182 archive entries and requires Windows + .NET 10 SDK for its Release verifier. It explicitly says the verifier does not launch WPF or test SQLite integration.

## Build and verification checklist (Windows)
Run from the extracted project root after checking the actual project paths:
```powershell
dotnet --info
dotnet restore .\src\TiyaPos.Desktop\TiyaPos.Desktop.csproj
dotnet build .\src\TiyaPos.Desktop\TiyaPos.Desktop.csproj -c Release
```
Then run the stage-specific verification scripts present in the archive, launch WPF against disposable test data, and record all warnings and failures. Do not assume paths before extracting and listing the archive.

## Release acceptance gates
1. Validate archive hashes and source manifests.
2. Diff Stage59 candidate and Stage60 WIP4 across all source files.
3. Resolve missing Stage58 history and early-stage mapping.
4. Restore/build with .NET on the target Windows 10 machine.
5. Launch and exercise WPF flows with a disposable database.
6. Test sale, return, purchase, customer debt, recovery cache, idempotency, permissions, audit, offline behavior, and restore.
7. Test printers/barcode labels and customer display.
8. Test WooCommerce and Bale only with real credentials and test endpoints.
9. Run regression suite repeatedly and document untested scenarios.
10. Only then consider a v1 release candidate.

## Next action
Complete the binary archive transfer and source-tree comparison, then perform a real Windows Release build and WPF runtime validation. Do not label the software production-ready until all required acceptance gates are passed.
