# TIYA POS — Project Status

Updated: 2026-12-26

## GitHub
- Repository: https://github.com/saeedbmw/Tiya-pos
- Visibility: private
- Connected account permissions: admin, maintain, pull, push, triage.
- Default branch: `main` (left unchanged).
- Existing source branch: `import/stage60-wip4` (left unchanged).
- Historical archive branch: `import/previous-account-history`.
- No commit was made to `main`.

## Source and stages
- Stage57 Library ZIP integrity and SHA-256 were checked.
- Stage59 transfer package and embedded source ZIP integrity and SHA-256 were checked.
- Stage60 WIP4 is present in the repository as a ZIP archive; its own README reports 182 entries and marks it WIP.
- Historical stage ZIP binaries have not been bulk-uploaded to GitHub.
- Stage58 standalone source archive was not found in the Library listing.
- `source/latest/` is intentionally not populated with an unverified or incomplete source snapshot.

## App.xaml.cs comparison
The Stage57 archive, Stage59 candidate archive, and Stage60 WIP4 branch file contain identical text for `src/TiyaPos.Desktop/App.xaml.cs`. GitHub's Stage60 blob SHA is `cdc653003612082465d717fc1c16b3f6cbd08cd5`. The file is not present at the same path on `main`; main currently contains only the initial repository files.

## Testing status
- Stage57 ZIP CRC: passed.
- Stage59 outer and inner ZIP CRC: passed.
- Stage59 report: 54/54 script-level checks across Stages57–59; 19 XML/XAML/project files parsed.
- These do not establish a successful .NET build or WPF runtime.
- No Windows Release build or WPF launch was executed in this GitHub transfer session.
- Hardware, printer, payment terminal, power-loss recovery, and real-store testing remain open.

## Current blockers
1. Binary transfer of Library ZIPs into GitHub.
2. Resolve and verify Stage01–24 Greek archive mapping.
3. Verify Stage25 duplicate archive.
4. Locate a real Stage58 source artifact.
5. Extract and diff Stage59 vs Stage60 WIP4.
6. Build and run on the target Windows environment before release claims.


## Additional Stage60 import audit
- Recursive tree at the Stage60 WIP4 commit contains 13 entries: scaffold, workflow, importer and archive; the full extracted source tree is not present.
- README-declared archive SHA-256: `d5fc0931751f46883eb9b46c14f506f80bf96c03c689a98018195bcadd07562a`.
- Import script expected SHA-256: `828eef76970761cccec5a85af4faf5760518e74c8eec0fa43bdb4ac42ffcb02f`.
- The mismatch may cause the importer to reject the archive. Actual ZIP bytes have not yet been independently hashed.
- The write-enabled workflow was inspected but not dispatched or modified.
- Full audit: `history/Stage60/IMPORT_AUDIT.md`.


## Independent regression run (2026-12-26)
The Stage59 candidate was extracted and its latest-stage verifiers were independently executed with Python 3.13.5:
- Stage57: 31/31 PASS
- Stage58: 15/15 PASS
- Stage59: 8/8 PASS
- Total: 54/54 PASS

Selected earlier regression scripts also exposed issues:
- Stage24: 16/17 (PWA-served assets mismatch)
- Stage36: 12/13 (served assets synchronization)
- Stage37 and Stage38: verifier references missing `src/TiyaPos.WakeGateway/Program.cs`
- Stage40: 12/13 (manager WebSocket active-device check)
- Stage42: 15/17 (wake manager WebSocket tracking and authorization recheck)
Other selected scripts passed: Stage20, 29, 39, 41, 43, 46, 48, 51, 52, 55, 56. See `history/Stage59/INDEPENDENT_TEST_RUN_2026-12-26.md` for details and scope interpretation.

A local Git CLI import bundle for original Stage51–57 and Stage59 archives has been prepared because the current GitHub connector cannot upload binary Library files directly. The bundle is not itself a GitHub commit; its included PowerShell script performs hash validation, source extraction, commit and push from an authenticated local clone. Stage58 remains absent.
