# 0004 — Transaction ownership

**Status** · Implemented in the [documented revision](README.md#scope).

## Context

Generated-key insertion can fail after partial CLR assignment, inside a transaction with earlier caller work.
Connection loss can leave the database outcome unknown and make insert replay unsafe.

## Decision

The generated-key path owns and commits an Npgsql transaction when EF has no current, ambient or enlisted one.
Within a caller-owned EF transaction or enlisted scope, PgYeet creates a savepoint. It releases
the savepoint on success. On failure it attempts to roll back to the savepoint and release it.
The caller retains ownership of the outer commit or rollback.

Drop the staging table and snapshot original keys before assignment. On failure, attempt rollback
and restore all captured keys, even if a setter stored a new value before throwing.
Rollback uses a non-cancelled token.
Keep the original operation exception primary and attach cleanup failures to its `Data`.

Key restoration is bounded to a failed PgYeet call. A successful call exposes assigned keys before
the caller commits. A later outer rollback leaves those keys assigned. PgYeet's restoration callback
is local to the operation and does not retain objects as observers of the caller's transaction.
The caller must reset or reload objects after its own rollback.

Direct COPY performs one atomic write and leaves objects unchanged. It creates no PgYeet savepoint.
After a PostgreSQL error in an outer transaction, the caller must roll back that transaction or a
caller-created savepoint. A preceding read-only type check adds no multi-call transaction guarantee.

## Alternatives and trade-offs

Always owning a transaction would conflict with caller composition. Omitting generated-key
savepoints would leave recovery of earlier caller work to the caller after every database error.
Tracking outer rollback would extend object ownership beyond the call. The chosen boundary provides
local recovery while keeping final transaction ownership explicit.

Do not invoke EF execution strategies or retry automatically. Inserts are non-idempotent and a stream may
be consumed. Lost commit confirmation requires outcome reconciliation. Cleanup cannot prove the outcome.

## Evidence

- [BulkInsert.cs](../../PgYeet/BulkInsert.cs) implements ownership detection, savepoints and cleanup.
- [Key restoration tests](../../PgYeet.Tests/KeyRestorationTests.cs) cover partial failure and cancellation.
- [Scope tests](../../PgYeet.Tests/TransactionAndTriggerTests.cs) check recovery and keys after outer rollback.
- [YeetTests.cs](../../PgYeet.Tests/YeetTests.cs) covers deferred commit failure, savepoint recovery and staging
  cleanup. See [USAGE.md](../USAGE.md) for transaction and retry rules.
