# Mapping and writer internals

This guide explains the implementation decisions that matter when changing mapping, binary writers
or key write-back. [USAGE.md](USAGE.md) defines public behavior. [ARCHITECTURE.md](ARCHITECTURE.md)
describes the operation flow, and [POSTGRESQL.md](POSTGRESQL.md) covers the database protocol and
catalog checks. Follow [TESTING.md](TESTING.md) for verification.

## Runtime model and cache lifetime

[`EfModel.For<T>`](../PgYeet/EfModel.cs) reads `context.Model`. Its cache is a
`ConditionalWeakTable<IModel, ConcurrentDictionary<Type, object>>`. Each runtime model has a
dictionary keyed by the requested entity CLR type. The context type and connection string are
outside this key. Contexts sharing a model reuse its mapping. Distinct model instances have separate
entries, including models configured for different tenant schemas.

EF must supply the correct model for each context. A schema-dependent model needs the corresponding
EF model-cache configuration. PgYeet uses the model's final table and column metadata. The reasoning
is recorded in [ADR 0002](adr/0002-ef-core-runtime-model.md).

An `EfTableInfo<T>` entry holds SQL fragments, column names and store types, writer delegates and
optional `EfIdentity<T>` delegates. The weak outer key allows an entry to be collected when its model
is unreachable. EF can keep a model alive through its own caches. See
[ADR 0005](adr/0005-model-cache-lifetime.md) for the lifetime decision.

`ConcurrentDictionary.GetOrAdd` can invoke the mapping factory concurrently during first use.
Keep `Build<T>` free of database I/O and operation-specific state. The cache stores accessors and
conversion delegates. Entity arrays, generated values and original-key snapshots belong to a call.

Database validation stays outside this cache. [`BinaryCopy.CheckColumnTypesAsync`](../PgYeet/BinaryCopy.cs)
resolves target column types on the active connection for each nonempty direct insert.
`BulkInsert.GuardIdentitySequenceAsync` checks the backing sequence inside each staged operation.
Reusing a model across connections therefore still performs the relevant live check for each call.

## Selecting columns

[`EfModel.Build<T>`](../PgYeet/EfModel.cs) first validates the entity shape through
`GuardUnsupportedMapping` and resolves the key through `FindIdentity`. It then builds one ordered
column list used by writers, COPY, staging definitions and the final insert. Preserve that order
across every representation when changing the mapping.

Selection uses the runtime EF property metadata and the table's `StoreObjectIdentifier`.
The identity property and explicit computed columns are omitted. `IsProviderGenerated` also
recognizes the supported `uint`/`xid` `xmin` row version and generated `NpgsqlTsVector` mappings from
their final type, generation and save behavior. Npgsql removes generated-search annotations from
the runtime model, so those annotations alone cannot drive this decision.

[`ProviderMappingTests`](../PgYeet.Tests/ProviderMappingTests.cs) traces these cases through
`ClrXminRow`, `ShadowXminRow`, `GeneratedSearchRow` and `ExplicitComputedRow`. Their stored generated
values are queried separately, while the supplied computed properties retain their original values.

A CLR-backed default remains an insert column. `DefaultValueRow` verifies that zero, false and null
reach PostgreSQL even when the column has a database default. Keep omission decisions based on the
supported generation mapping. Introducing sentinel-based omission would change the usage contract.

Shadow properties can be omitted when nullable or backed by a database default. Required shadow
data without such a value fails during mapping. Field-only properties fail because their values
cannot be read through the property writers. [`GuardTests`](../PgYeet.Tests/GuardTests.cs) covers
`ShadowOwner`, `FieldOnlyRow`, `ReadOnlyIdentityRow` and other rejected shapes. Identity accessors
are checked while building the mapping for both insert paths.

## Building column writers

Each `EfColumn<T>.Write` delegate accepts an importer, entity and cancellation token. Both insert
paths invoke these delegates in column order. [`BuildWriter<T>`](../PgYeet/EfModel.cs) selects the
converter from the final type mapping, with the property's explicit converter as a fallback.

Without a converter, `BuildTypedWriter<T>` creates a typed getter and closes a generic helper once
while building the mapping. `ValueWriter` writes a scalar value, `NullableWriter` handles a nullable
struct, and `RefWriter` handles a reference value. Nulls use `WriteNullAsync`. Ordinary scalar
writers avoid per-row reflective getter calls and value boxing in PgYeet.

[`Person`](../PgYeet.Tests/TestModel.cs) provides a small trace through all three helpers.
`IsActive` uses `ValueWriter`, `Score` uses `NullableWriter`, and `Name` uses `RefWriter`.
Its string-converted `Status` follows the converted path. The round-trip case in
[`YeetTests`](../PgYeet.Tests/YeetTests.cs) checks the stored nullable and converted values.

Converted writers read through `PropertyInfo.GetValue`, call `ConvertToProvider`, then pass the
result to `BoxedWriter<T, TProvider>`. Its generic type is the final provider CLR type. The
`ConvertedRow.Flag` test composes a wrapper-to-Boolean converter with integer storage and verifies
raw integer values. Keep the final mapping converter when modifying this path. An intermediate
Boolean value cannot represent the configured integer binary payload.

`StripFacets` removes length or precision modifiers from the writer's data type name while preserving
the suffix. Full store types remain in `EfTableInfo<T>` for staging definitions and catalog checks.
[`DirectCopyTypeTests.CopyRow`](../PgYeet.Tests/DirectCopyTypeTests.cs) exercises quoted columns,
`varchar(40)`, `numeric(12,2)`, `int4[]` and `timestamptz(3)` against matching PostgreSQL types.

## Preparing and restoring keys

[`BulkInsert.ExecuteAsync`](../PgYeet/BulkInsert.cs) selects staging when a supported identity exists
and key return is enabled. `BufferGeneratedKeyInput` enumerates the source once into a private array.
A reference-equality set rejects repeated objects, and null and cancellation checks run during
buffering. The array fixes the object order used for staging ordinals and later assignments.

`StagedInsertAsync` reads returned values into a `long[]`, checks the count and tracks ascending order.
It sorts only when needed. After checking every value with `EfIdentity<T>.ValidateReserved`, it drops
the staging table and captures the original CLR keys. Assignment begins only after these steps.
The sequence and ordinal assumptions are explained in [POSTGRESQL.md](POSTGRESQL.md).

[`BuildIdAssigner<T>`](../PgYeet/EfModel.cs) uses typed setters for `int`, `long` and `short` identities.
The narrower conversions are checked. Converter-backed identities use `ConvertFromProvider` during
both validation and assignment, then set the property reflectively. Validation cannot prove that a
user setter will succeed.

`Order.Id` converts between `OrderId` and `int`. `BigOrder.Id` uses a `long` provider value with a
checked conversion back to `OrderId`. The corresponding [`YeetTests`](../PgYeet.Tests/YeetTests.cs)
cover successful conversion and overflow before mutation. Keep the reverse converter involved in
validation when changing identity preparation.

`BuildKeySnapshot` caches a factory that creates an original-key array per operation. Common integer
keys use typed arrays and accessors. Other keys use an `object?[]` and reflective accessors. Only the
returned restore callback captures that call's rows and keys. These references must remain outside
the cached mapping.

On failure, `StagedInsertAsync` attempts transaction or savepoint rollback with a non-cancelled token.
When a snapshot is available, it then restores every key in reverse order. A setter may store a new
key before throwing, so restoration includes the failing row and all other rows. Restoration failures
are collected in the original exception's `Data`.
[`KeyRestorationTests`](../PgYeet.Tests/KeyRestorationTests.cs) uses
`RestorableKeyRow` with nonzero original keys to exercise partial assignment and cancellation.
Successful return ends this recovery scope. A later caller rollback leaves assigned keys in memory.

## Memory and performance

The direct loop in [`BinaryCopy.WriteAsync`](../PgYeet/BinaryCopy.cs) keeps no batch-sized entity or
key array. It starts the importer after receiving the first row and completing the live type check.
Its source enumerable and Npgsql still contribute their own memory and I/O costs.

Generated-key buffering temporarily uses a list and reference set as well as the final entity array.
Staging also allocates the returned `long[]` and original-key snapshot. This extra managed storage
grows with row count. The array contains entity references, so property values are read later during
COPY. Converted value types add boxing and reflective access to the per-column work.

Use [BENCHMARKS.md](BENCHMARKS.md) to measure a performance change with the relevant scalar or
converted workload. Preserve round-trip validation and report managed allocations with their
measurement boundaries. Cache reuse and typed writers alone do not establish an allocation budget.

## Changing this code

- For mapping changes, add a focused runtime-model case and check both insert paths. Use
  `ProviderMappingTests` for provider-generated values and composed conversions, and `GuardTests`
  for a mapping that must fail before connection I/O.
- For cache-key changes, exercise separate models for the same CLR type and reuse within one model.
  For lifetime changes, verify collectability after releasing model owners. Keep caller objects and
  live catalog results outside reusable mapping entries.
- For writer changes, include null and non-null values, the final provider conversion and exact stored
  values. `DirectCopyTypeTests` also checks schema replacement while the same model remains active.
- For identity changes, preserve distinct-reference validation and test overflow, failure after partial
  assignment, cancellation and savepoint recovery. Follow `Written_back_key_points_at_the_matching_row`
  in [`PersistenceTests`](../PgYeet.Tests/PersistenceTests.cs) to verify each object's values through its
  assigned key from a fresh context. [`TransactionAndTriggerTests`](../PgYeet.Tests/TransactionAndTriggerTests.cs)
  covers single-use enumerators, disposal and transaction boundaries. Run the required checks described
  in [TESTING.md](TESTING.md), and update the public contract documents when behavior changes.
