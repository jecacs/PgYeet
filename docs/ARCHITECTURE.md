# PgYeet architecture

A call to `YeetAsync` starts a bulk insert immediately. EF Core supplies the mapping, connection
and transaction context. PgYeet drives Npgsql directly, so the call does not attach entities,
schedule a later save or run the `SaveChanges` pipeline.

The key question is whether PgYeet must associate a database-generated key with each input
object. That requirement determines the SQL, how much input stays in memory and what the
library must undo on failure.

## Entry point and path selection

The extension checks for null arguments. `BulkInsert.ExecuteAsync` checks cancellation before
the empty-input fast path. If the count is available without enumeration and equals zero, the
operation returns zero before building the mapping.

```mermaid
flowchart TD
    accTitle: Choosing an insert path
    accDescr: Only a supported generated key with write-back enabled requires staging.
    Map["Resolve the EF mapping"] --> Key{"Identity or serial key?"}
    Key -->|No| Direct["Direct COPY"]
    Key -->|Yes| Return{"Return keys?"}
    Return -->|No| Direct
    Return -->|Yes| Stage["Buffer, stage and assign keys"]
```

This diagram covers valid mappings. Unsupported shapes fail during model inspection, even when
key return is disabled. A lazy source can still turn out to be empty after path selection.

| Component | Responsibility |
| --- | --- |
| [PgYeetExtensions](../PgYeet/PgYeetExtensions.cs) | Owns the public signature, checks null arguments and obtains the set's current context. |
| [EfModel](../PgYeet/EfModel.cs) | Determines insertable columns, prepares binary writers and key accessors, and caches the result by runtime model and CLR type. |
| [BulkInsert](../PgYeet/BulkInsert.cs) | Selects the path, balances EF connection opens and closes, and coordinates staging, transactions and key assignment. |
| [BinaryCopy](../PgYeet/BinaryCopy.cs) | Validates live target column types, streams direct inserts and reports the server's accepted row count. |

For the [test model](../PgYeet.Tests/TestModel.cs), a `Person` takes the staged path by default.
Passing `returnGeneratedKeys: false` selects direct COPY and leaves its CLR key untouched.
An `Item` always takes the direct path because the caller supplies its key. In that case the
key itself is one of the values copied to the server.

## Direct COPY

```mermaid
sequenceDiagram
    accTitle: Streaming rows directly to the target
    participant App as Caller
    participant Bulk as BulkInsert
    participant Copy as BinaryCopy
    participant PG as PostgreSQL
    App->>Bulk: Supply an enumerable
    Bulk->>Copy: Pass connection and mapping
    alt Source yields no rows
        Copy-->>Bulk: Return zero
    else First valid row
        Copy->>PG: Compare target and mapped types
        PG-->>Copy: No mismatch
        Copy->>PG: Start binary COPY
        loop First row and remaining rows
            Copy->>PG: Write fields in mapped order
        end
        Copy->>PG: Complete COPY
        PG-->>Copy: Accepted row count
        Copy-->>Bulk: Return count
    end
    Bulk-->>App: Return count
```

The first valid row starts the catalog check. The same loop writes that row and advances the
enumerator once per subsequent row. This avoids buffering the batch and avoids firing a
statement-level trigger for an empty iterator. If enumeration or conversion fails before
completion, PgYeet disposes the importer without completing COPY.

The check runs on each nonempty call because the same model can resolve to a different
relation on another connection. Keep the schema stable between the check and the write.
The [PostgreSQL guide](POSTGRESQL.md) explains the type comparison and its limits.

## Generated keys

```mermaid
sequenceDiagram
    accTitle: Returning keys under an owned or external transaction
    participant App as Caller
    participant Bulk as BulkInsert
    participant PG as PostgreSQL
    App->>Bulk: Supply distinct objects
    Bulk->>Bulk: Buffer references in input order
    Bulk->>PG: Begin transaction or create savepoint
    Bulk->>PG: Check sequence and create staging table
    Bulk->>PG: COPY fields and input ordinals
    Bulk->>PG: Insert in ordinal order and return keys
    PG-->>Bulk: Generated keys
    Bulk->>Bulk: Check count, order and conversion
    Bulk->>PG: Drop staging table
    Bulk->>Bulk: Snapshot original keys and assign new keys
    alt PgYeet owns the transaction
        Bulk->>PG: Commit
    else Caller owns the transaction
        Bulk->>PG: Release savepoint
    end
    Bulk-->>App: Return count with keys assigned
```

The staged path keeps a private array of references. Before opening the connection, PgYeet
returns zero for an empty buffer and rejects repeated object references. One object cannot
hold two different database identities. The ordinal orders the source rows for the insert.
It never becomes a target column.

Suppose two objects carry the markers `alpha` and `beta`. The database assigns keys 11 and 18
in that order. Even if the result arrives as 18, 11, sorting the two values restores the mapping.
A gap is harmless. A trigger that swaps the generated keys breaks this reasoning while
preserving the count. The [correlation decision](adr/0003-generated-key-correlation.md)
explains why the sequence guard and trigger restrictions matter.

## Failure and ownership

The diagrams show successful calls. For a failure, first identify the path and who owns the
transaction.

| Point of failure | What PgYeet attempts | What the caller must check |
| --- | --- | --- |
| Direct COPY inside an outer transaction | Dispose the importer. Direct COPY creates no savepoint. | After a server error, roll back the transaction or a savepoint created by the caller. |
| Staged insert before key assignment | Roll back its transaction or roll back to its savepoint and release it. | Check for cleanup failures before continuing an outer transaction. |
| Key assignment or commit fails | Attempt database recovery and restore the original keys in reverse order. | Check both the database outcome and the objects, especially after connection loss. |
| Caller rolls back after a successful call | Key assignment has already finished. | Reset or reload the objects before reuse. |

Releasing a savepoint does not commit the caller's transaction. The generated-key path honors
both an explicit EF transaction and an enlisted transaction scope. The direct path uses the
active connection. A client timeout can leave the outcome unknown, so PgYeet never retries
an insert automatically. See [transaction ownership](adr/0004-transaction-ownership.md)
and [troubleshooting](TROUBLESHOOTING.md).

## Where to start a change

- For a new mapping, trace [column selection and writer creation](INTERNALS.md) and test
  both paths against the same physical schema.
- For SQL or transaction changes, follow the [PostgreSQL guide](POSTGRESQL.md) and check
  which caller work must survive failure.
- For a performance change, start with the [test matrix](TESTING.md), then measure the
  affected workload using the [benchmark harness](BENCHMARKS.md).
