# 0006 — Database schema validation

**Status** · Implemented in the [documented revision](README.md#scope).

## Context

A valid EF model describes the application's mapping, while the connected database can change.
Binary COPY carries field bytes without PostgreSQL type OIDs. A compatible byte width can hide a type change.
Sequence ownership alone also fails to prove which expression a serial default now evaluates.

## Decision

Reuse model-derived names, store types, writers and SQL. Validate database facts per nonempty call
on the active connection. Keep catalog validation results outside the model cache.

Before direct COPY starts, resolve the target relation and expected store types and compare each
inserted column's PostgreSQL type identity. Check columns even when all supplied values are null.
Reject missing columns and mismatches before COPY. Type aliases can identify the same type.
This compares type identity, leaving length, precision and constraints to PostgreSQL.

On the generated-key path, create the transaction or savepoint and inspect the actual owned sequence
before staging or COPY. Require a positive increment and no cycling. For serial columns, verify
the default is the built-in `nextval` directly on that sequence. Staging uses EF store types, and the
target INSERT remains subject to PostgreSQL's conversion and constraint rules.

These checks do not lock the schema against every subsequent change or validate arbitrary trigger
semantics. Coordinate incompatible migrations, keep the target schema and search path stable during
the call, and preserve the [correlation limits](0003-generated-key-correlation.md).

## Alternatives and trade-offs

Model validation alone misses database drift. Caching a successful catalog result by model, CLR type
or connection would miss a recreated relation or later migration. Validating field values alone
would miss all-null columns and could accept a binary representation with different meaning.
One live direct catalog query adds latency to each nonempty call while preserving streaming and
avoiding a second input enumeration. Empty inputs issue no COPY or direct catalog validation.

## Evidence

- [BinaryCopy.cs](../../PgYeet/BinaryCopy.cs) compares type OIDs using parameterized catalog queries.
- [BulkInsert.cs](../../PgYeet/BulkInsert.cs) validates the live backing sequence and serial default.
- [Direct type tests](../../PgYeet.Tests/DirectCopyTypeTests.cs) cover recreated targets, nulls and aliases.
- [Schema drift tests](../../PgYeet.Tests/SchemaDriftTests.cs) cover integer-to-real drift and serial defaults.

See [POSTGRESQL.md](../POSTGRESQL.md) for database assumptions and [USAGE.md](../USAGE.md) for the contract.
