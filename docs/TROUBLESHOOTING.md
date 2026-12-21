# Troubleshooting a bulk insert

**If the connection failed while the write was finishing, establish the database outcome before
retrying.** A lost reply can hide a successful commit. A generated ID on an object alone cannot
tell you whether the transaction committed.

## Locate the failure

1. Record the installed PgYeet, EF Core, Npgsql and PostgreSQL versions. For an installed
   package, compare its behavior with the documentation at the matching Git tag.
2. Identify the path from the mapping and `returnGeneratedKeys`. A caller-assigned key always
   takes the direct path. An identity with write-back disabled does too.
3. Identify the owner of the transaction. Record any EF transaction or enlisted scope and whether
   the connection was already open. Preserve the first exception, its inner exceptions and the
   PostgreSQL `SqlState` when available.
4. Use the [PgYeet debug category](USAGE.md#logging-and-diagnostics) to check the destination.
   A name starting with `_pgyeet_` usually identifies a staging table. A start message alone
   cannot prove COPY ran. Direct logging starts before enumeration and the live type check.

| Symptom | First check | Next step |
| --- | --- | --- |
| Missing table, column or unexpected type | Resolve the target under the application's role and search path. | [Check the database mapping](#check-the-database-mapping) |
| The row count is smaller than the input or the key count differs | Look for a filtering trigger or rule. | [Check counts and IDs](#check-counts-and-ids) |
| Keys are present but no row is visible | Check which transaction committed and which role is reading. | [Determine the transaction outcome](#determine-the-transaction-outcome) |
| The transaction rejects subsequent commands | Find the earliest failure and who owns the savepoint. | [Recover the transaction](#recover-the-transaction) |
| The insert works only for the owner | Reproduce using the application role and the same path. | [Check permissions and RLS](#check-permissions-and-rls) |
| A small batch is unexpectedly slow | Separate model initialization, catalog access and database writes. | [Investigate latency](#investigate-latency) |

## Check the database mapping

Run the [read-only catalog checks](POSTGRESQL.md#read-only-catalog-diagnostics) against the same database, role and schema as
the application. With a pooled connection, confirm the effective session settings. A connection to
the same server can still resolve an unqualified table name differently.

- **Direct type mismatch.** Compare the reported column's mapped store type with the live column.
  An `integer` and a `real` both occupy four bytes and interpret those bytes differently. Bring the
  migration and the writer version into agreement. A batch of nulls still undergoes the type check.
- **Conversion failure.** Inspect the final EF type mapping and the application converter. A wrapper
  can convert to a Boolean while the provider expects an integer. Verify the stored value using a
  fresh reader. See [the writer example](INTERNALS.md#building-column-writers) and
  [provider mapping tests](../PgYeet.Tests/ProviderMappingTests.cs).
- **Missing or unexpected generated values.** PgYeet writes the supplied value of an insertable
  CLR property even when it equals zero or null. Computed columns and supported row versions are
  omitted. Reload them before an update that uses a concurrency token.
- **Unsupported mapping.** Check the [support matrix](USAGE.md#supported-mappings-and-limitations)
  before changing the schema. Disabling key return still runs the model guards.

## Check counts and IDs

A direct COPY reports the rows accepted by the top-level statement. A `BEFORE INSERT` trigger
can suppress rows. An `AFTER INSERT` trigger can run its own statement and create more rows
without increasing the count returned to PgYeet.

If staged insertion reports a key-count mismatch, inspect triggers and rules before retrying.
If keys look plausible but point to the wrong rows, **stop using those keys for updates**.
Check the serial default, sequence ownership, increment and cycle flag. Investigate key-rewriting
triggers and concurrent sequence resets. Avoid resetting a sequence as a diagnostic step.

To reproduce with synthetic data, put a unique marker on each input object. After a confirmed
commit, fetch each row by the assigned key through a fresh context and compare its marker with
the original object. Checking only the total number of rows would miss swapped keys.
[Schema drift tests](../PgYeet.Tests/SchemaDriftTests.cs) illustrate this check.

## Determine the transaction outcome

If a caller owns the transaction, a successful `YeetAsync` can still be followed by an outer
rollback. The assigned IDs remain on the objects. Discard or reset those IDs before reuse.
A separate connection generally cannot see a caller's uncommitted changes.

After a timeout or connection loss, use an independent connection with the necessary visibility
to reconcile the batch against a durable application identifier, such as a unique import ID
recorded with the rows. If the first transaction may still complete or the reader lacks visibility,
an empty result is inconclusive. Use the application's idempotency and recovery procedure.
[Retry boundaries](USAGE.md#retries-and-concurrency) apply to both paths.

## Recover the transaction

A server error in direct COPY can leave an external transaction in the failed state. The caller
must roll back to a savepoint established before the call or roll back the transaction. For a
generated-key call, PgYeet attempts to unwind its own transaction or savepoint and restore
captured key values.

When the original operation failed, inspect the following entries on the exception's `Data`
dictionary. These keys identify secondary faults in the current implementation.

| Entry | What to investigate |
| --- | --- |
| `PgYeet cleanup failures` | Inspect each inner exception of the aggregate for rollback, savepoint release or key restoration failures. |
| `PgYeet binary importer disposal failure` | Check whether COPY was interrupted and the connection is still usable. |
| `PgYeet transaction disposal failure` | Determine the outcome of the transaction owned by PgYeet. |
| `PgYeet connection close failure` | Inspect connection state and any provider error during close. |

If cleanup failed, abandon the affected unit of work and verify the database state before
reusing any objects. A later error can obscure the original cause. See
[PostgreSQL savepoint recovery](https://www.postgresql.org/docs/18/sql-rollback-to.html).

## Check permissions and RLS

For direct COPY, PostgreSQL refuses the write for a role subject to row-level security (RLS).
The staged path is available only for supported generated keys. It requires permission to create
temporary tables, insert the row and read the returned key. With RLS, a role allowed to insert
can still lack permission to see the inserted row through `RETURNING`.

Test with the application role, including its real tenant policy. Keep privileges restricted to
the necessary columns and rows. See [the permission checklist](USAGE.md#permissions),
[security boundaries](../SECURITY.md#security-boundaries) and the
[RLS regression cases](../PgYeet.Tests/TransactionAndTriggerTests.cs).

## Common PostgreSQL errors

Use the [PostgreSQL SQLSTATE reference](https://www.postgresql.org/docs/18/errcodes-appendix.html)
together with the failing operation. A code can have several causes.

| SQLSTATE | Typical context in PgYeet | Action |
| --- | --- | --- |
| `0A000` | Direct COPY with effective RLS | Confirm the message names RLS and use a supported path that enforces the policy. |
| `42501` | Missing grant or policy rejection | Check the grants and INSERT and SELECT policies under the application role. |
| `22001` | A value exceeds a column length limit | Check the converted value and the limit in both the EF model and live schema. |
| `23505` | Unique constraint violation | Identify the constraint and check for a duplicate in the input or a previously committed batch. A deferred constraint can fail at commit. |
| `25P02` | A previous statement failed in this transaction | Locate the original error and recover the transaction before issuing more commands. |

## Investigate latency

Compare the same row count, row width, indexes, triggers, converters and network conditions.
Check for lock waits before tuning the writer. For large staged batches, inspect the ordinal
sort and temporary file use on an isolated reproduction. Keep the ordering guarantee intact.
For small direct batches, account for the per-call catalog query. See
[benchmark methodology](BENCHMARKS.md) and [the test guide](TESTING.md).

## Report a reproducible issue

Include a minimal model, disposable schema, synthetic input, exact versions, path, transaction
ownership and a sanitized error. Remove credentials, customer values and private identifiers.
Follow [the contribution guide](../CONTRIBUTING.md) for ordinary issues and the
[private reporting process](../SECURITY.md#reporting-a-vulnerability) for suspected vulnerabilities.
