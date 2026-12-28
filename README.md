# TIYA POS

Private development repository.

## Source transfer baseline
- Archive: TIYA_POS_Source_Stage60_WIP4.zip
- SHA-256: d5fc0931751f46883eb9b46c14f506f80bf96c03c689a98018195bcadd07562a
- ZIP integrity: passed (all entries CRC checked)
- Archive entries: 182
- Source root: work/src/stage48_work/tiya_29_work/
- Status: source import in progress. Stage60 WIP4 is not a completed or production-approved release.

## Verification
Windows + .NET 10 SDK required for the desktop Release build. Run `scripts/verify_stage60_release.ps1` from the project root. The verifier does not launch WPF or test SQLite integration. Use test data only.

## Transfer policy
Import extracted source files rather than committing the ZIP. Exclude build outputs, secrets and local databases. Keep prior stage documentation as historical context.
