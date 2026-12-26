# Stage60 WIP4 Import Audit

Date: 2026-12-26. Audited branch: `import/stage60-wip4`. Commit: `de35f60440142e9fa3b50d3cc2c15419a54c9af5`.

## Repository tree
The recursive Git tree contains 13 entries: workflow, importer script, a small `src/TiyaPos.Desktop` scaffold, the Stage60 ZIP, README and .gitignore. The full extracted application source tree is not present yet.

## Checksum mismatch
README declares archive SHA-256 `d5fc0931751f46883eb9b46c14f506f80bf96c03c689a98018195bcadd07562a`.
The importer script hard-codes `828eef76970761cccec5a85af4faf5760518e74c8eec0fa43bdb4ac42ffcb02f`.
These values differ. The importer refuses to extract unless its hard-coded hash matches. The archive bytes were not independently downloaded and hashed in this pass, so the actual hash remains unverified.

## Workflow review
The workflow imports the archive on Windows, stages extracted source, may commit/push to `import/stage60-wip4`, runs a Release verifier and uploads logs. It has `contents: write`. The workflow was inspected but not dispatched or modified.

## App.xaml.cs
Stage60 Git blob SHA `cdc653003612082465d717fc1c16b3f6cbd08cd5` matches the Git blob SHA computed from Stage57 and Stage59 ZIP contents. These three copies are byte-identical.

## Safe next steps
1. Obtain actual ZIP bytes and independently compute SHA-256.
2. Resolve the README/importer mismatch on a separate reviewed branch.
3. Validate CRC and archive paths.
4. Extract in a disposable checkout and review the complete diff.
5. Only then run the workflow and inspect build logs. The verifier does not launch WPF or test SQLite runtime integration, per README.

No Stage60 source or workflow file was changed in this audit.
