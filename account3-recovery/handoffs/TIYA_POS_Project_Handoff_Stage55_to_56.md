# TIYA POS — Account 3 Historical Handoff (Stage55 → Stage56 WIP4)

**Source account inventory date:** 2026-12-26  
**Purpose:** Preserve the local Stage55/Stage56 history as an archive reference. This document does not supersede the repository's Stage60 baseline.

## Current baseline and archive context

- The local Library contains Stage51, Stage52, Stage53, Stage55, Stage56 WIP4, a transfer package, and two handoff documents.
- Stage55 archive: 376,902 bytes; SHA-256 `3e7aaa91b97408726c95a90af500d854ad2887be86bea0f8df615cc64ce47ff5`. It passes ZIP integrity testing.
- Stage56 WIP4 archive: 359,999 bytes; SHA-256 `d4d8f299f59b15f19b0fba4020f01e9f2af15ab3568566a4fa6bc9369bc0b1b2`. It passes ZIP integrity testing.
- The repository README identifies Stage60 WIP4 as the current central source baseline. Do not replace Stage60 files with the older Stage55/Stage56 source snapshots.
- The local Stage56 WIP4 notes label the snapshot experimental and unbuilt. It is not a completed release.

## Stage55 → Stage56 WIP4 archive comparison

Comparison by relative archive path and SHA-256 of extracted file contents:

- 159 common paths; 155 identical contents; 4 changed contents.
- Changed files:
  - `src/TiyaPos.Desktop/Models/ReturnModels.cs`
  - `src/TiyaPos.Desktop/ReturnWindow.xaml.cs`
  - `src/TiyaPos.Desktop/Services/PosDatabase.cs`
  - `src/TiyaPos.Desktop/Services/ReturnsService.cs`
- WIP4-only files:
  - `STAGE56_WIP3_NOTES.md`
  - `STAGE56_WIP4_NOTES.md`
  - `docs/STAGE56_STATUS_FA.md`
  - `scripts/verify_stage56.py`
  - `verification/test_stage56_math.py`
- Stage55-only files are three Python bytecode cache entries under `scripts/__pycache__/`; do not import these caches.

## Stage56 requirements from the prior handoff

1. Returns must reference the original sale invoice.
2. Cumulative returned quantity must never exceed sold quantity.
3. Support partial and multi-step returns.
4. Apply returned-item resale/restock policy to inventory correctly.
5. Calculate refund, remaining customer debt, or customer credit accurately.
6. Model exchanges as returned original items plus replacement sale and clear price difference.
7. Make return/refund/stock operations idempotent; same-key retries must not duplicate effects.
8. Reject same idempotency key with a different payload.
9. Reject over-return and perform complete rollback on failures.
10. Audit return, approval/cancellation, and sensitive changes.
11. Sales staff must never see purchase cost or profit/loss.
12. Test full/partial/multi-stage return, over-return, duplicate retry, payload mismatch, rollback, exchange with amount due, and exchange with refund.

## Known WIP4 limitations

The WIP4 notes describe a restricted path for fully unpaid deferred invoices. Mixed/prepaid cases and positive-difference deferred operations remain blocked; subsequent returns after a prior debt reduction remain blocked pending allocation/reconciliation. These limitations must be resolved and tested before calling Stage56 complete.

## Store/product constraints retained from the handoff

- Store: بوتیک وحید; clothing retail; one manager and one seller.
- Local Windows POS with a manager PWA; WooCommerce integration; basic offline operation and later synchronization.
- Display currency is toman; card-terminal amounts, if integrated, use rial.
- Basic payments: cash, manually recorded card, and credit/deferred sale. Do not claim physical terminal integration until tested.
- Seller cannot see purchase price or profit/loss. Sensitive operations require audit logging.
- WOL, remote control, passkey, remote shutdown/restart are not part of version one.
- Keep the first release lightweight. Multiple payment methods and automated report delivery through the preferred Bale messenger were the only optional features retained for the first release, subject to real integration tests.
- Recovery Cache is distinct from full backup; it stores incomplete operations on a configurable interval (default 5 minutes) and clears after successful commit. Full Backup/Restore is separate.

## Validation performed on this account

- Stage51, Stage52, Stage53, Stage55, Stage56 WIP4, and transfer ZIPs: all six passed `unzip -t`.
- Stage55 checksum and size matched the prior handoff.
- `scripts/verify_stage56.py`: static token and SQLite schema smoke checks passed; this does not execute C#.
- `python3 -m pytest -q verification/test_stage56_math.py`: 4 passed.
- .NET SDK was unavailable in the execution environment; no .NET restore, Release build, or C# runtime test was performed.
- No Windows hardware tests were performed.

## Continuation guidance

- Continue from the repository's Stage60 baseline, not this historical snapshot.
- Compare complete branch trees and file hashes before importing source.
- Preserve this document and historical archives for provenance; do not overwrite Stage60 source.
- Resolve debt allocation, repeated partial returns, idempotency, and transaction rollback before declaring Stage56 complete.
- Clearly separate tests run, tests passed/failed, actual Release build, and hardware/environment tests not performed.


## GitHub archive provenance

This historical handoff was added to branch `import/account3-recovery`. Its current Git blob SHA is `2e7f73af200ff59d4871db6de0812993f262581c`. The commit SHA for the initial add-file operation was not exposed in the subsequent file read-back, so it is intentionally not guessed. The direct file URL is `https://github.com/saeedbmw/Tiya-pos/blob/import/account3-recovery/account3-recovery/handoffs/TIYA_POS_Project_Handoff_Stage55_to_56.md`.


## Final read-back audit

The handoff was fetched from GitHub after the archive import. This read-back is the authoritative copy on branch `import/account3-recovery`; see the final report for the current blob and commit identifiers.
