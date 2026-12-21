# Architecture decision records

## Scope

These architecture decision records (ADRs) describe the source at this revision, including
[unreleased changes](../../CHANGELOG.md#unreleased). They reconstruct the reasoning from the
implementation and tests. The numbers group related decisions. For the behavior of an installed
package, consult its release tag, such as [v2.0.0](https://github.com/jecacs/PgYeet/tree/v2.0.0).

## When to consult a record

Read the relevant record before changing an invariant, widening the supported mappings, introducing
another execution path, or changing the public compatibility contract.

| Record | Consult when changing |
| --- | --- |
| [0001 — PostgreSQL binary COPY](0001-postgresql-binary-copy.md) | Streaming, row counts, serialization or the insert transport |
| [0002 — EF Core runtime model](0002-ef-core-runtime-model.md) | Column selection, converters, defaults or mapping guards |
| [0003 — Generated-key correlation](0003-generated-key-correlation.md) | Staging, sequence assumptions or object-to-row identity |
| [0004 — Transaction ownership](0004-transaction-ownership.md) | Savepoints, cleanup, key restoration or retry policy |
| [0005 — Model cache lifetime](0005-model-cache-lifetime.md) | Cache keys, retained objects or mapping reuse |
| [0006 — Database schema validation](0006-database-schema-validation.md) | Catalog checks, schema drift or validation caching |
| [0007 — Public API and compatibility](0007-public-api-and-compatibility.md) | Public signatures, provider scope or supported dependency lines |

Use [ARCHITECTURE.md](../ARCHITECTURE.md) for the system overview and [INTERNALS.md](../INTERNALS.md)
to follow execution through the source. [USAGE.md](../USAGE.md) defines the usage contract.
[POSTGRESQL.md](../POSTGRESQL.md) explains the database assumptions and operational limits.

## Changing a decision

Correct factual errors in an existing record and keep its evidence links accurate. For a substantive
replacement, add a new numbered record describing the reason and consequences, then mark the older
record as superseded and link both directions. Retain the earlier rationale so reviews can explain
why an invariant changed.

Update the usage contract, public XML comments, both READMEs and the Unreleased changelog when a
decision changes public behavior. Link the code and tests that establish the new behavior.
