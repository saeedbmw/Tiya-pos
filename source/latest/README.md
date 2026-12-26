# TIYA POS — Latest Source Baseline

No extracted source snapshot has been designated as `source/latest/` in this commit.

Current candidates:
- Stage59 verified candidate: held in ChatGPT Library inside `TIYA_POS_Transfer_Stage59.zip`; SHA-256 `ab33ebe80366037c26111eef3ace0cbc2cefe5f5ae7ddd5db9ca64a6065b9365`.
- Stage60 WIP4 archive: already in the repository on `import/stage60-wip4` and retained on this historical branch.

Stage60 WIP4 is not yet accepted as the canonical latest source. Its README calls it a work-in-progress import and requests extracted source files. A source-tree diff, dependency audit, Windows Release build, WPF launch, and regression tests are required before promotion.

Do not overwrite this directory with a partial source tree. The exact current `App.xaml.cs` content was compared against Stage57 and the Stage59 candidate and was identical across those three snapshots.
