# Stage56 WIP3

## Safety change
Returns and exchanges for invoices containing deferred payment (نسیه) are blocked before any writes. This is deliberately conservative, not debt settlement support. Existing completed returns can still replay through the existing idempotency path.

## Remaining
Implement invoice-specific debt allocation, customer credit policy, historical reconciliation and tests before removing this gate. No .NET build was performed in this environment.
