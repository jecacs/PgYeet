# 0001 — PostgreSQL binary COPY

**Status** · Implemented in the [documented revision](README.md#scope).

## Context

PgYeet inserts one mapped entity type in bulk. Passing every object through EF's insert pipeline
adds work for tracking and command construction that this operation does not require.
PostgreSQL and Npgsql already provide a streaming binary transport for rows.

## Decision

Use Npgsql binary `COPY FROM STDIN` for both execution paths. Direct inserts copy to the target.
Generated-key inserts copy to a temporary table before a target `INSERT ... SELECT ... RETURNING`.
The caller's input is enumerated once. The direct path streams rows and leaves the objects unchanged.
The generated-key path buffers references to support [key correlation](0003-generated-key-correlation.md).

Build reusable typed property writers from EF metadata. Nullable and reference writers emit binary
nulls explicitly. Converted values pass through the final EF converter and a boxed writer.
Npgsql owns the binary encoding for the selected PostgreSQL type.

Start direct COPY after the first row and the [live type check](0006-database-schema-validation.md).
An empty sequence issues no COPY. Return PostgreSQL's top-level inserted-row count, excluding
separate trigger statements. Abort an unfinished COPY on enumeration failure or cancellation.
Enforce the public `Int32` row limit before starting an excess row, preserving COPY atomicity.

## Alternatives and trade-offs

`SaveChanges` supplies tracking, graph persistence and EF value generation with a broader execution
pipeline. Parameterized INSERT commands provide ordinary SQL result handling with additional command
construction. Text COPY requires textual formatting and parsing. Binary COPY fits the narrow insert
operation but requires exact type agreement and PostgreSQL-specific behavior, including RLS limits.
Compare the costs using the [benchmark harness](../BENCHMARKS.md).

## Evidence

- [BinaryCopy.cs](../../PgYeet/BinaryCopy.cs) implements streaming, deferred COPY and importer cleanup.
- [EfModel.cs](../../PgYeet/EfModel.cs) builds typed, nullable and converted writers.
- [TransactionAndTriggerTests.cs](../../PgYeet.Tests/TransactionAndTriggerTests.cs) covers single-use input, empty
  inputs, cancellation and secondary trigger counts.
- [YeetTests.cs](../../PgYeet.Tests/YeetTests.cs) covers atomic failure and trigger-filtered direct counts.

See [the sequence diagrams](../ARCHITECTURE.md) for the two execution paths and
[the usage guide](../USAGE.md) for callers.
