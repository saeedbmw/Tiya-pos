# Stage61 Fast QA Playbook

## Purpose
Run the smallest reliable test set that protects the changed behavior. Prefer risk-based coverage and short feedback loops over broad, repetitive test runs.

## Required sequence
1. Read this playbook before starting any test batch.
2. Confirm the exact branch and commit SHA under test.
3. Inspect existing CI results for that same SHA before launching work; do not repeat successful checks without a reason.
4. Identify tests that already cover the behavior. Extend an existing test where practical instead of duplicating coverage.
5. Run independent checks in parallel when the environment permits.
6. Start with a batch of up to five focused tests. Increase batch size only after the first batch is stable.
7. Report every failure in a batch. Group related fixes, then rerun only affected checks plus the minimum regression set.
8. Do not claim a build, test, smoke test, or UI verification succeeded unless it actually ran and returned success.

## TIYA POS priorities
- Data integrity, transaction rollback, authorization, idempotency, backup/restore, and stock consistency are high priority.
- Verify manager-only purchase-cost and inventory-sensitive operations; seller must not see purchase prices, profit, loss, or supplier balances.
- Preserve the one-store, one-shift operating model.
- Do not introduce a returns module, multiple warehouses, batch/serial tracking, or expiry-date workflows.
- Do not use destructive Git operations such as reset or clean. Preserve a recoverable branch before risky changes.
- Do not merge a pull request without the user's explicit instruction.

## Inventory change checklist
For inventory work, check:
- Every stock mutation writes its movement record in the same database transaction.
- Movement records include the authenticated actor, timestamp, operation type, signed quantity, reference, and reason where applicable.
- Stock cannot become negative through a decrement.
- Retried operations do not apply twice; conflicting reuse of an idempotency key is rejected.
- Cardex reads are manager-authorized and parameterized.
- Date-range filters include the selected end date and reject reversed ranges.
- Existing historical movement records remain unchanged.

## Reporting
For each batch, report:
- Branch and tested commit SHA.
- Exact checks that ran and their pass/fail outcome.
- All failures and their causes, if known.
- Checks not run (especially Windows/WPF/device UI checks when the PC is unavailable).
- The next smallest useful regression batch.

## UI verification
A successful compile or static check is not visual verification. WPF layout, RTL text alignment, keyboard behavior, and screen sizing must be checked on the actual Windows computer before being marked complete.
