# 0002 — EF Core runtime model

**Status** · Implemented in the [documented revision](README.md#scope).

## Context

CLR names and attributes cannot describe every EF mapping. Fluent configuration can rename tables
and columns, select schemas and store types, compose converters, and configure server generation.
PgYeet bypasses EF's change tracker and therefore needs an explicit rule for each column it can write.

## Decision

Derive the insert shape from the active `DbContext.Model` and its relational metadata.
Use the final type mapping's converter when available so composed conversions reach the provider CLR
type. Quote table, schema and column identifiers. Send entity values through the binary importer.

Copy the current value of each insertable CLR property, including values equal to CLR defaults.
Server defaults on those columns do not replace supplied values. Omit the supported identity key,
explicit computed columns, and the recognized generated `xmin` and `tsvector` mappings.
Only the supported identity primary key is written back. Reload other generated values when needed.

Reject mappings whose data cannot be represented completely by this single-table operation.
The guards cover inheritance, owned and complex types, splitting, field-only insertable properties,
required shadow values without database defaults, and unsupported generated keys.
Nullable or default-backed non-key shadow columns can be omitted. An identity key requires a CLR
getter and setter even when the caller chooses direct COPY.

## Alternatives and trade-offs

Reflection over CLR properties would lose fluent configuration, relational names and composed
provider conversions. A separate PgYeet mapping registry would duplicate configuration already owned
by EF. Reading tracked values would couple the operation to the lifetime and state of tracked entities.
Using the runtime model preserves one mapping authority while requiring explicit support boundaries
and tests for each promised provider mapping.

## Evidence

- [EfModel.cs](../../PgYeet/EfModel.cs) builds the mapping and validates unsupported shapes.
- [ProviderMappingTests.cs](../../PgYeet.Tests/ProviderMappingTests.cs) checks composed converters, explicit CLR
  defaults and generated columns through fresh contexts.
- [GuardTests.cs](../../PgYeet.Tests/GuardTests.cs) checks mapping rejection before database work.
- [SchemaDriftTests.cs](../../PgYeet.Tests/SchemaDriftTests.cs) exercises quoted schema, table and key names.

See [USAGE.md](../USAGE.md) for the mapping contract and [0005](0005-model-cache-lifetime.md) for reuse.
