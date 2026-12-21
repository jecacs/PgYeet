# 0003 — Generated-key correlation

**Status** · Implemented in the [documented revision](README.md#scope).

## Context

Key write-back must make each object's key address its stored values. Direct COPY provides a row count.
The staged insert returns keys without an input ordinal, so correlation needs a constrained strategy.

## Decision

Buffer the caller's input once into a private reference array and reject nulls or repeated object
references before opening the connection. Two inserted rows cannot have distinct keys on one object.
COPY insertable values plus a uniquely named ordinal to a temporary table. Insert into the target
in ordinal order and collect the top-level `RETURNING` keys.

Require exactly one returned key per input row and PostgreSQL `smallint`, `integer` or `bigint` keys.
Read the keys into an `Int64` array. Sort them only if they arrive out of ascending order.
Validate all CLR conversions before assigning keys to the buffered objects in input order.

This requires a positive-increment, non-cyclic identity or serial sequence. Check explicit identity
annotations and validate the actual backing sequence on the active connection. A serial default must
call the built-in `nextval` directly on its owned sequence. Gaps and positive increments above one
are permitted. Resetting or altering the sequence during a batch is outside the contract.

Triggers or rules that replace or reorder generated keys are unsupported. A changed returned count
is detected, including row filtering. Arbitrary same-count key rewriting cannot be detected reliably.
A separate insert executed by a trigger contributes no key to the top-level result.

## Alternatives and trade-offs

Assigning `RETURNING` values in arrival order alone would depend on its ordering. Matching returned
keys to non-key values would require a unique correlation value that arbitrary models do not have.
Per-row INSERT could correlate each response at the cost of the bulk execution shape. Ordinal staging
keeps a bulk target insert, with buffering and sequence and trigger restrictions in [POSTGRESQL.md](../POSTGRESQL.md).

## Evidence

- [BulkInsert](../../PgYeet/BulkInsert.cs) defines reference validation, staging, key counts and preflight.
- [Persistence tests](../../PgYeet.Tests/PersistenceTests.cs) check stored Name and Score by assigned key.
- [Schema drift tests](../../PgYeet.Tests/SchemaDriftTests.cs) cover integer sizes, serial gaps and defaults.
- [Insert tests](../../PgYeet.Tests/YeetTests.cs) cover duplicate references, ordinals and invalid sequences.

Persistence assertions use a fresh context to establish object-to-row correlation from stored values.
Failure recovery follows [0004](0004-transaction-ownership.md). The caller contract is in [USAGE.md](../USAGE.md).
