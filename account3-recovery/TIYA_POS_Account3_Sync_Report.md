# TIYA POS — Account 3 GitHub Synchronization Report

**Prepared:** 2026-12-26  
**Repository:** https://github.com/saeedbmw/Tiya-pos  
**Recovery branch:** `import/account3-recovery`  
**Status:** Local inventory complete; repository branch/workflow review performed; selective archive import in progress/completed as recorded below.

## 1. Safety and repository state

- GitHub integration was connected and repository operations were performed through it.
- Seven branches were visible: `main`, `import/previous-account-history`, `import/stage60-wip4`, `qa/stage60-build-fix`, `tiya-auto-maintenance`, `ops/15-minute-repository-monitor`, and `import/account3-recovery`.
- All four named project branches in the mission were found, plus `main` and the existing ops monitor branch. `import/account3-recovery` was created for this account from `import/stage60-wip4` after checking that the name was not already present.
- No branch was deleted, no force push was used, and `main` was not modified.
- Newest commit returned by repository-wide commit search: `8e25dff2767f35abd9a055ef4796e0affb056114` (2026-12-26 11:04:42 UTC). It was associated with an accidental empty placeholder file creation during the archive-import attempt. The placeholder was then removed from the recovery branch with a follow-up delete-file operation; read-back returned 404 for that path. Its history was not rewritten. Do not treat the placeholder as a valid handoff artifact.
- Earlier recent commits observed:
  - `e271075fc85b788c438840d2a5dd888a616909d4` — read-only 15-minute repository monitor.
  - `804afac02359366864a565bc0e272851346a6318` — ignore build artifacts and sensitive config.
  - `59a0ea9864060ef56483bcaedf14bb63539a435f` — initialize transfer with Stage60 WIP4 provenance.
- README was successfully read on all seven branches. Its content/blob was consistent across the checked branches; this is not proof that all branch trees or HEAD commits are identical.

## 2. Local inventory

Eight Library artifacts were found. Conversation search showed the same handoff documents rather than additional independent project files.

| File | Size (bytes) | Stage/type | Local validation |
|---|---:|---|---|
| `TIYA_POS_Source_Stage51.zip` | 343,247 | Stage51 source | ZIP PASS |
| `TIYA_POS_Source_Stage52.zip` | 347,552 | Stage52 source | ZIP PASS |
| `TIYA_POS_Source_Stage53.zip` | 361,863 | Stage53 source | ZIP PASS |
| `TIYA_POS_Source_Stage55.zip` | 376,902 | Stage55 source | ZIP PASS; SHA agrees with handoff |
| `TIYA_POS_Source_Stage56_WIP4.zip` | 359,999 | Stage56 WIP4 | ZIP PASS; WIP, not release |
| `TIYA_POS_Transfer_Package.zip` | 372,582 | Historical transfer package (contains Stage50 archive) | ZIP PASS |
| `TIYA_POS_Project_Handoff (1).md` | 11,761 | Project handoff through Stage56 | Read and reviewed |
| `TIYA_POS_Project_Handoff_Stage53_to_54.docx` | 41,557 | Historical Stage53→54 handoff | Present in Library |

No independent loose `.cs`, `.xaml`, `.csproj`, `.sln`, `.ps1`, `.py`, workflow, or CI files were found as separate Library items. Source code and scripts are embedded in ZIPs.

## 3. Local SHA-256 and ZIP validation

| File | SHA-256 | ZIP integrity |
|---|---|---|
| Stage51 | `de02d6bc505726343b5f585fb45b4a2f2e4222cfe2600ea59c3c16a07e76783a` | PASS |
| Stage52 | `88d26e2203e6bda620ac6bcaaf56b6fec11184d1e01cf8dfcf89f94ae21eb52e` | PASS |
| Stage53 | `35b7047888a959407a7f1cd590f35e4000099e1769599ad98eeaf1cecef8878cc` | PASS |
| Stage55 | `3e7aaa91b97408726c95a90af500d854ad2887be86bea0f8df615cc64ce47ff5` | PASS |
| Stage56 WIP4 | `d4d8f299f59b15f19b0fba4020f01e9f2af15ab3568566a4fa6bc9369bc0b1b2` | PASS |
| Transfer package | `9917a413c49e932c8541b9d3baac7057275e68e8cbf6051b0f5bb77ad942b71c` | PASS |

Stage55 size and SHA-256 exactly match the expected values stated in the local handoff.

## 4. Stage55 vs Stage56 WIP4 content comparison

Comparison used archive-relative file paths and SHA-256 hashes of uncompressed contents:

- Stage55: 162 files and 24 directory entries.
- Stage56 WIP4: 164 files and no explicit directory entries.
- 159 common paths; 155 identical contents; 4 changed contents.
- Changed files:
  - `src/TiyaPos.Desktop/Models/ReturnModels.cs`
  - `src/TiyaPos.Desktop/ReturnWindow.xaml.cs`
  - `src/TiyaPos.Desktop/Services/PosDatabase.cs`
  - `src/TiyaPos.Desktop/Services/ReturnsService.cs`
- Present only in WIP4: `STAGE56_WIP3_NOTES.md`, `STAGE56_WIP4_NOTES.md`, `docs/STAGE56_STATUS_FA.md`, `scripts/verify_stage56.py`, `verification/test_stage56_math.py`.
- Present only in Stage55: three Python bytecode cache files under `scripts/__pycache__/`; exclude them.

WIP4 is incrementally different from Stage55; this does not prove WIP4 is newer or more complete than the Stage60 repository source.

## 5. GitHub comparison and classifications

- The five requested branches exist and were readable, along with `main` and the ops monitor branch. `import/account3-recovery` was created from `import/stage60-wip4`.
- The repository README describes Stage60 WIP4 as the current central source baseline. This supersedes the older local Stage55/Stage56 handoff's stage progression for selecting a current working baseline.
- Full recursive Git tree comparison and exact per-file SHA/blob comparison against every branch was not completed. Exact branch HEAD SHAs were not retrieved for all branches. Several guessed source paths did not resolve, so no assertion is made that the local Stage55/Stage56 source files are present or absent based only on those path probes.
- README content/blob was consistent across branches checked; this does not establish full tree equivalence.

| Class | Count | Result |
|---|---:|---|
| A — identical in GitHub | Not established | Full tree/blob comparison pending |
| B — missing in GitHub | Not established | Exact archive path search pending |
| C — newer than GitHub | Not established | Local Stage56 is not automatically newer than central Stage60 |
| D — old but unique | 2 handoff candidates | Historical docs may be useful; content/path comparison and selective import required |
| E — duplicate/temporary | 3 cache files | Exclude bytecode cache files |
| F — conflict/unclear | Source archive candidates | Do not overwrite or import into live source tree until paths/content are compared |

## 6. Actions, build, and tests

- Local `scripts/verify_stage56.py`: passed static token / SQLite schema smoke checks; it does not execute C#.
- `python3 -m pytest -q verification/test_stage56_math.py`: **4 passed**, 0 failed.
- `dotnet` is not installed in the current execution environment. No `dotnet restore`, Release build, or C# runtime test was run.
- The Stage60 QA branch contains `scripts/verify_stage60_release.ps1`. Its presence is not proof of a successful release build.
- The ops branch contains `.github/workflows/repository-monitor.yml`, described as a read-only 15-minute branch / GitHub Actions monitor.
- Workflow-run queries were made for recent commit SHAs, but no verified successful Windows Release build result was established. Treat build/CI status as **not proven** until an actual workflow run and logs are reviewed.
- No printer, barcode scanner, customer display, card terminal, offline/online synchronization, or Windows installation tests were run.

## 7. Transfer activity

- `import/account3-recovery` was created from `import/stage60-wip4`.
- An empty placeholder was accidentally created during a first attempt to add the historical DOCX. It was promptly removed from the recovery branch; read-back returned 404. The erroneous file must not be used. Its creation/removal commits remain in history; history was not rewritten.
- No Stage55 or Stage56 ZIP has been imported into the live Stage60 source tree.
- No valid archive or source file is claimed as successfully imported until its exact GitHub path, blob SHA, commit SHA, and read-back hash are recorded.

## 8. Recommended continuation

1. Retrieve the full recursive tree and HEAD SHA for each branch; use exact paths from those trees rather than guessed paths.
2. Compare each local archive member against repository blobs by path and content hash. Check Stage51/52/53/55/56 archives against `import/previous-account-history` and Stage60/QA branches.
3. Import unique historical handoff documentation only into `import/account3-recovery` or the archive branch. Do not import stale source files over Stage60.
4. If importing ZIPs, exclude caches and secrets; record archive SHA-256 and re-read the committed blob to verify exact bytes.
5. Review the latest GitHub Actions run on the Windows runner and inspect `scripts/verify_stage60_release.ps1`. No Release build success should be claimed until logs show success.
6. Continue development from the repository's Stage60 baseline. Stage56 WIP4 is a historical earlier snapshot; its deferred-debt allocation and repeated partial-return limitations remain unresolved in that snapshot.

## 9. Final state summary

- Local artifacts inventoried: **8**.
- ZIP archives integrity-checked: **6/6 PASS**.
- Requested project branches found: **4/4**, plus `main` and the ops monitor branch.
- Recovery branch created: **yes**, from `import/stage60-wip4`.
- Verified documentation files transferred: **2** (this report and the historical Stage55→Stage56 handoff); source ZIPs and loose source-code files transferred: **0**.
- Branches deleted / force pushes / main writes: **0**.
- .NET Release build: **not run** (SDK unavailable).
- Python Stage56 math tests: **4 passed**.
- Full GitHub tree/hash comparison and verified successful CI run: **pending**.


## 10. Documentation imports and verified GitHub read-back

The following two documentation files are present on `import/account3-recovery` and were fetched again after their updates:

| File | Repository path | Current blob SHA | Direct URL |
|---|---|---|---|
| This report | `account3-recovery/TIYA_POS_Account3_Sync_Report.md` | Recorded by the final read-back below | https://github.com/saeedbmw/Tiya-pos/blob/import/account3-recovery/account3-recovery/TIYA_POS_Account3_Sync_Report.md |
| Historical handoff | `account3-recovery/handoffs/TIYA_POS_Project_Handoff_Stage55_to_56.md` | `01fffa71ac7608fbc93a8a937ae84ea30a7d3e64` | https://github.com/saeedbmw/Tiya-pos/blob/import/account3-recovery/account3-recovery/handoffs/TIYA_POS_Project_Handoff_Stage55_to_56.md |

The most recent confirmed handoff update commit is `dd1b38194bbaef2a1753a441539233e052b9a465`. Its file was read back successfully from the recovery branch. The current report update commit is reported in the completion message accompanying this file; it is not guessed or inferred from a blob SHA.

The accidental empty DOCX placeholder was removed from the recovery branch and read-back returned 404 for that path. Its creation/removal history was not rewritten.

These are documentation imports only. No ZIP/source archive was imported, and no claim is made that Stage51–56 code has been reconciled with the Stage60 repository tree.

## 11. Workflow run check

Commit-specific workflow-run queries for the three observed pre-existing commits and the placeholder commit returned zero matching runs for the checked events (`push`, `schedule`, and `workflow_dispatch`). This does not prove that the repository has no workflows or no runs on other commits; it means no successful Windows Release build was verified in this review. The ops branch's read-only monitor workflow exists, but its existence is not a build result.

## 12. Full branch-tree, archive, and CI review (2026-12-26)

### 12.1 Recursive Git tree review

Recursive trees were fetched for all seven branch HEADs. All returned `truncated=false`.

| Branch | HEAD SHA | Tracked files |
|---|---|---:|
| `import/previous-account-history` | `a2b6170ff275d05cd0374a14b12e93598b5f9dfa` | 1,323 |
| `import/stage60-wip4` | `d56afef56077f805e223326932c27e3fe47683f7` | 130 |
| `qa/stage60-build-fix` | `cfd8d64487c43cb0ab54a407acc5af37f4c7d794` | 131 |
| `tiya-auto-maintenance` | `b13604cda11c988f0e3ff93e32383d8ee9b48a1b` | 135 |
| `ops/15-minute-repository-monitor` | `7f8dacd78d0cb5d06aec296075c9b1941c37da18` | 3 |
| `main` | `8e25dff2767f35abd9a055ef4796e0affb056114` | 4 |
| `import/account3-recovery` | `426b68f0f48808c3bbdc78f06657f43094d415ae` | 132 at the time of this tree snapshot; subsequent archive-note commits increase this count |

Historical branch source snapshot counts:
- Stage51: 154 files
- Stage52: 156 files
- Stage53: 158 files
- Stage54: 160 files
- Stage55: 162 files
- Stage56: 162 files
- Stage57: 165 files
- Stage59: 172 files
- Stage58 has no standalone source directory in this branch tree.

The historical branch already contains binary ZIP archives for Stages51, 52, 53, 54, 55, 56, 57, and 59, plus Stage60 WIP4 import archives. Therefore local Stage51–Stage56 ZIPs must not be blindly uploaded again.

### 12.2 Exact archive comparison

GitHub's Git blob SHA was compared with the Git blob SHA computed locally from the complete ZIP bytes (Git blob hash is not the same as the ZIP's SHA-256):

| Local file | Local Git blob SHA | Existing GitHub archive blob SHA | Classification |
|---|---|---|---|
| Stage51 ZIP | `aab1668280af7d6c082db68eb777372e854cb34e` | `3d5917a4736dfb247244c98c1f4c2edcd5df3e83` | Different archive; historical Stage51 source already archived |
| Stage52 ZIP | `043b6ba52508dda67bf388ef7342967db63311dd` | `6c737d5d270c362c6f89ca3208ac441a46c5bf99` | Different archive; historical Stage52 source already archived |
| Stage53 ZIP | `4f117cdef40e2986862369025107300edb0956eb` | `aa108f46f70effcb58dc8f1ffe0b1355600f69e9` | Different archive; Stage53 source already archived; local ZIP has a separate manifest not present in the Stage53 source directory |
| Stage55 ZIP | `cc9b448711d7a0d0a06cdae841b4e193ef2ad50f` | `cc9b448711d7a0d0a06cdae841b4e193ef2ad50f` | **A — byte-identical duplicate; no re-upload** |
| Stage56 WIP4 ZIP | `fb8f55ece4c1bf70de4781b2e526601d13f5607b` | `068dedab4abf374223c0ea7172ef94fcd2d4b871` | **D/F — distinct older WIP snapshot; not a replacement** |

The Stage55 local ZIP raw SHA-256 is `3e7aaa91b97408726c95a90af500d854ad2887be86bea0f8df615cc64ce47ff5`, size 376,902 bytes. Its Git blob SHA exactly matches the existing `history/Stage55/archive/TIYA_POS_Source_Stage55.zip` object.

The local Stage56 WIP4 ZIP is 359,999 bytes (raw SHA-256 `d4d8f299f59b15f19b0fba4020f01e9f2af15ab3568566a4fa6bc9369bc0b1b2`). The existing GitHub Stage56 archive is 381,937 bytes and has a different Git blob SHA. Critical WIP4 source files differ from the Stage56 source tree:
- WIP4 `ReturnWindow.xaml.cs`: `259c30b2d9021d8a564254310437a7aea729bdb3`; archived Stage56: `9b00b612643d8b161b2322cce743f3b771a812cb`.
- WIP4 `ReturnsService.cs`: `13bc2d4de8141303397bc669083301bcecb4d869`; archived Stage56: `f7dc733352ff3efc34be3d0025412f8c770b9ee4`.
- WIP4 `PosDatabase.cs`: `73f48482c37cd6fc0bde67069ea416f91cbdbee7`; archived Stage56: `c01792cb2c3076acad08bf153a200df0ef045b94`.
- WIP4 `ReturnModels.cs`: `fe4224672bb677a664637f88b5190113120f3c93`; archived Stage56: `86fbaf1da4864934479350395e05224d814c4414`.

The WIP4 verifier `scripts/verify_stage56.py` is byte-identical to the verifier under the historical Stage56 source tree. The WIP4 notes and status document were not found in that source tree and have now been preserved separately below.

### 12.3 Additional unique historical notes imported

Three unique text artifacts from the local WIP4 ZIP were committed to the recovery branch, preserving provenance without placing them into the live source tree:

| File | Commit |
|---|---|
| `account3-recovery/archive/Stage56-WIP4/STAGE56_WIP4_NOTES.md` | `314389306faa4fe51dfccbe0f8867e2b5bebd16d` |
| `account3-recovery/archive/Stage56-WIP4/STAGE56_WIP3_NOTES.md` | `2186cd0aea3185f9776771cd428c760a09e58e36` |
| `account3-recovery/archive/Stage56-WIP4/STAGE56_STATUS_FA.md` | `ccb6095d4295e42e2921c15daeeebfa8269f42f5` |

These notes explicitly state that WIP4 is experimental/unbuilt and that deferred-invoice debt/credit settlement, repeated return allocation, stable retry key persistence, cancellation/approval and full exchange accounting were incomplete. They are archive notes only, not current code.

### 12.4 GitHub Actions — verified run results

Latest visible runs on 2026-12-26:

| Run | Branch | Result | What it proves |
|---|---|---|---|
| [51935602952](https://github.com/saeedbmw/Tiya-pos/actions/runs/51935602952) | `qa/stage60-build-fix` | **Success** | Windows .NET 10 restore + desktop WPF Release build |
| [51897548076](https://github.com/saeedbmw/Tiya-pos/actions/runs/51897548076) | `import/stage60-wip4` | **Failure** | Full import/build verifier failed |
| [51905329063](https://github.com/saeedbmw/Tiya-pos/actions/runs/51905329063) | `tiya-auto-maintenance` | **Failure** | Static checks passed, full multi-project .NET 10 build failed |

The successful QA run uses Windows `windows-latest`, .NET SDK 10.0.405, restores `TiyaPos.Desktop.csproj`, and builds it in Release. The downloaded artifact was ZIP-tested; `build.stdout.txt` states:
```
Build succeeded.
    0 Warning(s)
    0 Error(s)
```
The artifact's `result.txt` states: `BUILD PASSED; RUNTIME NOT TESTED`, and explicitly says WPF launch and SQLite integration were not executed. This is a genuine desktop Release build success, not a full solution/runtime acceptance test.

The Stage60 import run artifact records:
- `FeatureProfile.cs` missing `Path`, `File`, and `InvalidDataException` imports.
- Multiple services call `SqliteConnection.LastInsertRowId`, which is not available on the referenced SQLite connection API.
- Restore warning NU1903: `SQLitePCLRaw.lib.e_sqlite3` 2.1.11 has a known high-severity vulnerability (GHSA-2m69-gcr7-jv3q).

The automated quality gate's static validation job succeeded, but its .NET 10 build job failed for Desktop, ManagerApi, RelayAgent, and RelayServer. Its test job was skipped after build failure.

### 12.5 Important main-branch discrepancy — do not silently alter

A recursive tree read of `main` HEAD `8e25dff2767f35abd9a055ef4796e0affb056114` shows an empty, zero-byte file:
`account3-recovery/TIYA_POS_Project_Handoff_Stage53_to_54.docx`
with Git blob SHA `e69de29bb2d1d6434b8b29ae775ad8c2e48c5391`.

This was an accidental placeholder created during the earlier DOCX import attempt because the first create-file call omitted the branch parameter. It is **on main**, not on the recovery branch. A later cleanup removed the corresponding path from the recovery branch only; it did not remove the main-branch object. No further change to main has been made. Because the mission explicitly prohibits direct main changes, this file is left untouched pending explicit owner authorization to remove it (or an approved PR-based cleanup).

### 12.6 Updated classification summary

| Class | Files/artifacts | Decision |
|---|---|---|
| A — identical | Stage55 ZIP | Already in GitHub; do not transfer |
| B — missing/useful | Stage56 WIP3/WIP4 notes and status | 3 unique notes imported to recovery archive |
| C — newer | GitHub Stage56 archived source vs local WIP4 | GitHub Stage56 source is a distinct, more developed snapshot; local WIP4 is not used to replace it |
| D — older/unique | Stage51–53 archive variants; Stage56 WIP4 snapshot | Existing GitHub history already preserves corresponding source snapshots; keep local archives as provenance; unique Stage56 notes imported |
| E — duplicate/unnecessary | Stage55 archive duplicate; Python bytecode caches | Not transferred |
| F — conflict/needs approval | Empty DOCX placeholder on main | Left untouched; explicit authorization needed for cleanup |

### 12.7 Updated completion totals

- Seven branch trees reviewed recursively, all non-truncated.
- Six local ZIPs validated; six passed ZIP CRC/integrity testing.
- Stage55 ZIP proven byte-identical to the GitHub archive object.
- Three unique Stage56 WIP notes imported, in addition to the report and handoff documents.
- Five valid documentation artifacts in the recovery branch attributable to this account (report, historical handoff, and three WIP notes); no source ZIP was uploaded.
- Desktop Release build on QA branch: **PASS, 0 warnings, 0 errors**; runtime and SQLite integration not tested.
- Full Stage60 multi-project build: **FAIL**; exact issues summarized above.
- Main-branch placeholder discrepancy identified and intentionally left untouched.


## 13. Final reconciliation addendum — 2026-12-26 (authoritative update)

This section supersedes earlier provisional statements in this report wherever they conflict.

### 13.1 Re-opened Library inventory and archive inspection

The current Library was re-listed and all eight project artifacts were materialized for byte-level inspection. The six ZIPs passed CRC/integrity checks again. The transfer package was opened, not treated as an opaque filename: it contains the authoritative 24-Dec-2026 master specification, project status, new-chat prompt, a superseded 18-Dec legacy handoff, a SHA-256 manifest, README, and an embedded Stage50 source ZIP (351,706 bytes; SHA-256 `1cad77aecded8ef2529f63bde1e24073718abe21056d9133a8785a200e24b289`). That nested Stage50 ZIP has 175 entries and passed ZIP integrity validation.

The master specification and status document were read. They confirm the v1 boundaries: Windows WPF desktop, manager PWA (not native Android), local/offline-first POS, one manager and one seller, seller data restrictions, multiple payment methods and messenger reports as the only retained items from the 30-item expansion list, secrets not stored plaintext, and WOL / remote power-on prohibited. The 18-Dec handoff is explicitly superseded and must not override those decisions.

### 13.2 Exact duplicate vs distinct local archives

- Stage55 local ZIP: exact Git blob duplicate of the existing GitHub Stage55 archive; not re-uploaded.
- Stage51, Stage52 and Stage53 local ZIPs: each differs from the corresponding GitHub ZIP archive. Their extracted file counts correspond to the existing historical source snapshots (154, 156 and 158 files respectively), but selected content is not identical: for example, the local Stage51 README blob differs from the archived Stage51 README; Stage52's local ROADMAP differs from the archived source ROADMAP; Stage53's local README/ROADMAP and its Stage53 sale-idempotency note are distinct from selected archived source entries. They are retained as distinct local provenance and must not be merged over the archived snapshots without a file-by-file diff.
- Stage56 WIP4 local ZIP: distinct, older experimental WIP snapshot; not a replacement for the Stage56 history archive or Stage60 baseline. Its three WIP notes are already preserved in this recovery branch.
- Stage50 nested ZIP: no standalone Stage50 source archive was found in the historical branch tree. Later Stage51–59 snapshots contain Stage50 documentation/verifier files, but that is not the same as preserving the original Stage50 archive.
- Transfer package ZIP and Stage53→54 DOCX are still present in Library; neither raw binary was uploaded to GitHub in this reconciliation. The DOCX was opened and its extracted text identifies itself as a historical Stage53→54 handoff, not a current baseline.

### 13.3 What was and was not transferred

No additional binary archive was committed during this reconciliation. This GitHub connector can create Git blobs from base64, but its file upload path requires passing the complete binary payload; the ZIP/DOCX payloads were not sent as oversized text/base64 tool arguments. Therefore do not claim that Stage50 ZIP, local Stage51/52/53 variants, Stage56 WIP4 ZIP, transfer-package ZIP, or original DOCX have been uploaded.

The three Stage56 WIP notes, account3 report, and Stage55→56 Markdown handoff remain the five verified account3 documentation artifacts already committed on this branch. The current Library report and handoff remain in Library; they were not moved because the Library listing contains no existing TIYA project folder to move them into.

### 13.4 Branch and PR state

- Recovery branch: `import/account3-recovery`; report update is committed only to this branch.
- PR #2, “Remove accidental empty handoff placeholder from main”, is still OPEN and NOT MERGED. A fresh GitHub read reports `mergeable=true`, `mergeable_state=clean`, head `3837b6f60f5f3c2b898875aa3c9963f6f2436fff`, base `main`. It remains open for owner review; no merge was performed.
- `main` was not changed by this reconciliation. No branch was deleted and no force push was used.

### 13.5 Correct continuation baseline and remaining work

The current repository README identifies Stage60 WIP4 as the central source baseline, not Stage50 or Stage56 WIP4. The Stage60 desktop Release build on `qa/stage60-build-fix` passed on Windows with .NET SDK 10.0.405 (0 warnings, 0 errors), but runtime/WPF launch/SQLite integration were not tested; the full multi-project Stage60 build on the maintenance branch failed as detailed above. Do not equate the desktop build with production acceptance.

Remaining reconciliation work is explicit: (1) perform a member-by-member content diff for local Stage51/52/53/56 archives against the historical source snapshots; (2) preserve the unique Stage50 source archive and transfer package binaries in GitHub through a binary-capable upload path, if desired; (3) compare/import the historical DOCX as an archive artifact without creating another empty placeholder; and (4) keep the recovery branch separate until reviewed. Until these are done, the transfer is selective and documented, not a complete byte-for-byte GitHub mirror.


## 14. Member-level archive comparison and Stage60 return/debt audit — 2026-12-26

### 14.1 Targeted content-hash comparisons

A second pass computed Git-compatible blob SHA-1 values from actual ZIP member bytes and compared key source files with the historical Git tree. This is stronger than comparing archive filenames or ZIP hashes, but is a targeted comparison of key files, not yet a full member-by-member reconciliation of every archive entry.

- Stage50 embedded ZIP (152 file entries): selected core files `ReturnModels.cs`, `ReturnsService.cs`, and `PosDatabase.cs` match the Stage51 historical source blobs. Its `SalesService.cs` (`f657a9a3...`) and `SalesViewModel.cs` (`77adee74...`) differ from Stage51. The original Stage50 archive therefore contains distinct historical code and must be retained as its own snapshot.
- Local Stage51 ZIP (154 file entries): `ReturnModels.cs`, `ReturnsService.cs`, `PosDatabase.cs`, and `ROADMAP_FA.md` match Stage51 history. Local `README.md`, `SalesService.cs`, and `SalesViewModel.cs` differ from the Stage51 Git tree.
- Local Stage52 ZIP (156 file entries): selected return/database files match Stage52 history, but local `README.md`, `ROADMAP_FA.md`, `verify_stage52.py`, `SalesService.cs`, and `SalesViewModel.cs` differ from the Stage52 Git tree.
- Local Stage53 ZIP (159 file entries, including its manifest): selected return/database files match Stage53 history, but local `README.md`, `ROADMAP_FA.md`, `verify_stage53.py`, `SalesService.cs`, and `SalesViewModel.cs` differ from the Stage53 Git tree. The manifest is an additional member not represented by the corresponding 158-file historical source folder.
- Local Stage56 WIP4 ZIP (164 file entries): `SalesService.cs` and `SalesViewModel.cs` match selected Stage56 history entries, while `ReturnModels.cs`, `ReturnsService.cs`, `PosDatabase.cs`, `verify_stage56.py`, and `README.md` differ. Its WIP notes and verification files remain distinct historical artifacts. It must not be used to overwrite Stage60.

Exact key blob SHAs and sizes were computed from ZIP member bytes during this audit; the full raw ZIP SHA-256 values remain in the earlier inventory section. These findings prove that the local archives are not safely interchangeable with the historical source directories. No wholesale import or overwrite was performed.

### 14.2 Stage60 business-logic gap confirmed from current code

A source audit was performed against `qa/stage60-build-fix`:

- `ReturnsService.cs` blob: `86c7e44e4e804adc1520f583b15b910b1f00e3da`
- `PosDatabase.cs` blob: `a296c85cc7efb7184553857764913180f0809e0e`
- `ReturnModels.cs` blob: `86fbaf1da4864934479350395e05224d814c4414`

The return commit currently accepts only cash, card-to-card, or exchange settlement. It does use an operation key, checks replay payload equality, and writes return lines, stock movements, settlement, and audit inside a transaction. However, the method contains no `customer_ledger` adjustment. The database schema's `return_settlements.method` also excludes deferred credit, and `sales_returns` does not itself persist a customer link. Consequently, the original Stage56 WIP5 requirement—reduce the customer's outstanding debt when returning goods from a deferred invoice—is still not complete in Stage60.

A separate technical audit document was committed on this recovery branch:
`account3-recovery/technical-audit/Stage60_Return_Credit_Debt_Gap_Audit_FA.md`
Commit: `8b52c75f37b99244eec99d96fd55f622ea22ffc8`

### 14.3 Safe next implementation boundary

Before coding the debt adjustment, the accounting rule for a return exceeding the outstanding invoice debt must be explicitly specified (customer credit vs. cash refund). Partial payments and repeated returns must not create negative debt or duplicate refunds. Stage60 source must be changed on a dedicated feature branch with SQLite transaction tests; do not copy Stage56 WIP4 over it and do not change `main`.

This audit does not claim that the Stage50/51/52/53/56 archives have been fully member-diffed. It records the targeted hash comparisons and the confirmed Stage60 accounting gap, while preserving all distinct local archives.


## 15. Feature branch prepared — 2026-12-26

Created `feature/stage61-credit-return-ledger` from the exact QA build-fix commit `cfd8d64487c43cb0ab54a407acc5af37f4c7d794`. This branch is isolated from `main` and is the proposed workspace for implementing the missing credit-return ledger behavior after the accounting rule for any return amount exceeding the remaining debt is confirmed. No application source files have been modified on this feature branch yet.

PR #2 remains open, unmerged, and clean/mergeable. It has not been merged as part of this work.
