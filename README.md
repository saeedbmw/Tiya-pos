# TIYA POS

Development repository.

## Source transfer baseline
- Archive: TIYA_POS_Source_Stage60_WIP4.zip
- SHA-256: d5fc0931751f46883eb9b46c14f506f80bf96c03c689a98018195bcadd07562a
- ZIP integrity: passed (all entries CRC checked)
- Archive entries: 182
- Source root: work/src/stage48_work/tiya_29_work/
- The archive identifies the historical import baseline, not the current QA status.

## Stage 60 verification
Software QA passed for application/test commit `b02cd880a387ed0ac62d0a59933e7914cea66ded`. See [QA evidence](docs/stage60-qa-evidence.md) for exact CI runs, artifact and limitations. Physical card-terminal and printer acceptance are not established; production deployment is not approved by these records.

Windows + .NET 10 SDK required for the desktop Release build. Run `scripts/verify_stage60_release.ps1` from the project root. The verifier does not launch WPF or test SQLite integration. Use test data only.

## Transfer policy
Import extracted source files rather than committing the ZIP. Exclude build outputs, secrets and local databases. Keep prior stage documentation as historical context.
