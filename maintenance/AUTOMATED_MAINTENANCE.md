# TIYA POS automated maintenance lane

Branch: tiya-auto-maintenance
Base: import/stage60-wip4

## Safety model

- This lane is isolated from main, import/stage60-wip4, and import/previous-account-history.
- GitHub Actions performs static validation, .NET restore/build for every project under src, and runs discovered *Tests.csproj projects.
- Reports are uploaded as a workflow artifact for 14 days.
- The workflow never edits application source, pushes generated source changes, or merges branches.
- A failed build is reported as a failed quality gate; it is not silently treated as success.

## Current limitations

- The repository has verification scripts, but their existence does not prove successful execution.
- A Windows hosted runner can compile Windows-targeted WPF projects, but cannot prove behavior on the shop PC, receipt printer, barcode scanner, payment terminal, or local network.
- Autonomous AI code repair requires a separately authorized coding agent or CI integration. This workflow does not invent credentials or grant unrestricted write access.
- Scheduled GitHub Actions runs only execute when the workflow is present on the repository default branch. Until deliberately adopted there, use workflow_dispatch or push/PR triggers on this branch.

## Next engineering steps

1. Review the first quality-gate run and its artifacts.
2. Add focused automated tests for inventory, sales, returns, recovery cache, authentication, and role permissions.
3. Add an AI repair agent only with narrowly scoped branch write access and mandatory build/test checks before pull requests can be merged.
4. Keep production/default-branch merges under human approval.
