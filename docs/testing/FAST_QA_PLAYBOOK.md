# Fast QA Playbook — TIYA POS

Reusable testing approach for all project stages and ChatGPT accounts.

## 1. Baseline before testing
- Record repository, branch, full commit SHA and clean working tree status.
- Inspect the actual CI workflows and test commands on that revision. Do not copy commands blindly from another stage.
- Record currently running jobs for the same commit. Avoid launching duplicate runs without a reason.
- Never report success from an older commit as evidence for the current commit.

## 2. Batch tests instead of one test per message
Run independent, non-destructive checks together. Collect every exit code and preserve logs; a later successful command must not hide an earlier failure.

Suggested sequence (adapt to actual repository commands):
1. Fast gate: restore, build, static checks, unit tests.
2. Integration gate: database, authentication, permissions, sale and payment flows, recovery and backup.
3. UI gate: Windows WPF smoke and UI Automation where applicable.
4. Hardware gate: separately record physical terminal and printer tests, when available.

Parallelize only independent jobs with isolated databases, ports, output directories and credentials. Do not run competing UI automation against one interactive desktop. Limit concurrency to runner capacity.

## 3. Fix in batches
- Collect all failures from the current batch.
- Group related failures by root cause; fix independent defects together.
- Commit coherent changes with a clear message.
- Rerun the affected batch first, then the full required gate on the final commit.
- If a shared build dependency changes, rerun all affected gates.
- Do not mark a stage complete until required final-commit runs pass.

## 4. Monitor existing GitHub Actions
Before triggering a new run:
- Check head SHA and workflow run IDs.
- If the correct run is queued or running, wait for it.
- Inspect failed jobs and their logs before changing code.
- Record actual workflow URLs, conclusion, job steps and artifact references.
- Avoid repetitive documentation-only commits that trigger another full CI cycle. Keep final evidence in a report or PR comment when appropriate.

## 5. Stage 60 reference evidence
- Verified application/test commit: b02cd880a387ed0ac62d0a59933e7914cea66ded.
- Integration example: https://github.com/saeedbmw/Tiya-pos/actions/runs/52259861729
- WPF example: https://github.com/saeedbmw/Tiya-pos/actions/runs/52259861790
- Evidence document: docs/stage60-qa-evidence.md
- The recorded integration evidence includes a 100-test batch and smoke checks; WPF includes interactive Windows UI Automation.
- Physical terminal and printer acceptance are separate from automated CI.

## 6. Reporting format
- Branch / full SHA
- Batch or workflow name
- Pass / fail / skipped counts (only if reported)
- Failed tests and root causes
- Fix commit
- Final workflow links and artifact links
- Remaining blockers and physical-test exclusions

## 7. Prompt for another ChatGPT account
Read docs/testing/FAST_QA_PLAYBOOK.md from the TIYA POS repository. Apply it to the current stage and branch. Inspect actual workflow commands and current run state first. Execute independent tests in batches, collect all failures, fix related failures together, rerun affected tests, then verify all required workflows on the final commit. Avoid duplicate runs and unnecessary documentation-only CI cycles. Report actual SHAs, run links and remaining blockers; do not infer success from another commit.
