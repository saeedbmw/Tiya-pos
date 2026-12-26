# TIYA POS — Stage Archive Index

This index records only artifacts that were actually found. It does not imply that every stage archive has been copied into this repository.

## Verified repository state
- Repository: `saeedbmw/Tiya-pos`
- Historical branch: `import/previous-account-history`
- Source branch preserved as-is: `import/stage60-wip4`
- Default branch `main` was not modified.
- Stage60 WIP4 archive is already present at repository root: `TIYA_POS_GitHub_Import_Stage60_WIP4.zip`.
- Stage60 README reports 182 archive entries and SHA-256 `d5fc0931751f46883eb9b46c14f506f80bf96c03c689a98018195bcadd07562a`; this repository-side archive was not extracted or independently rehashed in this import pass.

## Artifacts located in Library
The Library contains the following numbered ZIP archives:
- Stage25–Stage57: individual archives for each stage, with Stage29 also having a `Continued` archive.
- Stage25 has a duplicate-named `(1)` archive; the original and duplicate should be hash-compared before treating them as distinct revisions.
- Stage51–Stage57 archives are present.
- Stage56 and Stage57 handoff Markdown files are present.
- Stage58 has a handoff reference in earlier project documents, but no standalone Stage58 ZIP was found in the Library listing used for this pass.
- Stage59 package `TIYA_POS_Transfer_Stage59.zip` is present in Library; verified outer ZIP contains the Stage59 candidate ZIP, handoff, and test report. The candidate ZIP SHA-256 is `ab33ebe80366037c26111eef3ace0cbc2cefe5f5ae7ddd5db9ca64a6065b9365`.
- The Library also contains Greek-named early source archives (Alpha through Omega), plus an additional `Lambda2` variant. Their precise mapping to numeric Stage01–Stage24 is not asserted here until their internal metadata is compared.

## Validation performed
- Stage57 ZIP: 187 entries; CRC test passed; SHA-256 `f12b1ef95febddacf21e60fed6cbf99e87164d458af1e2cf7b618eda58747b21`.
- Stage59 outer ZIP: 3 entries; CRC test passed; outer SHA-256 `82355d956e06818f9f49ccb340f3f43fd35001a8a6a49725dce70fdc0732d25b`.
- Stage59 inner candidate ZIP: 173 entries; CRC test passed; SHA-256 matches the value stated above.
- Stage59 report records 54/54 Python/script-level checks across Stages57–59 and 19 XML/XAML/project files parsed. These are not C# compilation, WPF launch, hardware, or real-store tests.

## GitHub transfer limitation
The historical ZIP binaries remain in ChatGPT Library; they have not yet been uploaded into `history/StageXX/` in this repository. The GitHub connector used here supports text files and Git objects, but the available transfer path in this session did not provide a safe binary-file upload route for these Library archives. No fake stage folders or placeholder source archives have been represented as transferred.

## Stage inventory (evidence-based)
| Stage | Artifact found | Status |
|---|---|---|
| 01–24 | Greek-named source ZIPs (Alpha–Omega; Lambda2 extra variant) | Present in Library; numeric mapping pending internal verification |
| 25 | Stage25 ZIP + duplicate `(1)` | Present in Library; duplicate comparison pending |
| 26–28 | Numbered ZIPs | Present in Library |
| 29 | Stage29 ZIP + Stage29_Continued ZIP | Present in Library |
| 30–57 | Numbered ZIPs | Present in Library |
| 56–57 | ZIPs and handoff Markdown | Present in Library |
| 58 | No standalone ZIP found in current Library listing | Missing artifact; handoff references exist |
| 59 | Transfer ZIP, inner candidate ZIP, handoff, test report | Verified in Library; not uploaded to GitHub |
| 60 | WIP4 ZIP in repository branch | Present in GitHub; explicitly not production-approved |

## Next archival actions
1. Upload each verified Library ZIP as a binary GitHub artifact, retaining its original filename and SHA-256.
2. Extract and archive actual source snapshots under `history/StageXX/source/` only after validating the archive.
3. Resolve the early Greek-name mapping and the Stage25 duplicate by comparing internal manifests and hashes.
4. Locate or reconstruct Stage58 only from a real source artifact; do not infer it from adjacent versions.
5. Compare Stage60 WIP4 against the Stage59 candidate by source-tree diff before selecting `source/latest/`.


## Stage57 → Stage59 source-level comparison (verified 2026-12-26)
Both Library archives were materialized and CRC-tested. The Stage59 outer transfer ZIP contains a 173-entry inner candidate ZIP; its SHA-256 is `ab33ebe80366037c26111eef3ace0cbc2cefe5f5ae7ddd5db9ca64a6065b9365`. The Stage57 ZIP has 187 archive entries and 165 normalized source files; Stage59 has 173 normalized source files.
- Added: 8 files.
- Removed: 0 files.
- Changed: 8 files.
- The exact file list and Stage59 handoff are stored in `history/Stage59/TIYA_POS_Project_Handoff_Stage59.md`.
- Test report summary: `history/Stage59/TEST_REPORT_SUMMARY.md`.

### App.xaml.cs identity check
The Git blob SHA computed from Stage57 and Stage59 bytes is `cdc653003612082465d717fc1c16b3f6cbd08cd5`, exactly matching the blob SHA returned by GitHub for `src/TiyaPos.Desktop/App.xaml.cs` on `import/stage60-wip4`. Thus the file contents in Stage57, Stage59 and the Stage60 branch match byte-for-byte. The same path does not exist on `main`; no comparison with a main-branch source file is possible.

### Stage59 report caveat
The raw test report contains repeated Spreadsheet runtime warmup errors during Python startup (`Element ordering requires an owning element collection`), while each stage verifier still reports exit=0 and the declared PASS totals. This should be documented rather than silently omitted. No .NET build or WPF runtime test is established.


## Stage60 WIP4 import audit
The Stage60 branch has a 13-entry scaffold plus WIP4 ZIP, importer script and workflow; the full extracted source tree is not present. README and importer disagree on the archive SHA-256 (`d5fc0931...` versus `828eef76...`). The archive itself was not independently rehashed in this pass. See `history/Stage60/IMPORT_AUDIT.md`. Do not run the write-enabled workflow until the archive hash is independently verified and the mismatch is resolved.
