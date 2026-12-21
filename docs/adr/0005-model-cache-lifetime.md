# 0005 — Model cache lifetime

**Status** · Implemented in the [documented revision](README.md#scope).

## Context

Building writers, converters and SQL repeatedly adds avoidable work to an insert call.
The same context CLR type can use different runtime models, including mappings with different schemas.
A process-wide cache also needs a lifetime boundary for models that an application stops using.

## Decision

Use `ConditionalWeakTable<IModel, ConcurrentDictionary<Type, object>>` as the mapping cache.
The runtime model instance identifies the outer entry and entity CLR type identifies its mapping.
Each `EfTableInfo<T>` contains the table and column shape, COPY SQL, column definitions, writers
and supported key accessors derived from that model.

The weak outer key allows an entry to follow its model's reachability. It adds no eviction timer or
size limit. Models retained by EF or application code retain their PgYeet mapping entries as well.
The concurrent inner dictionary supports mapping reuse across separate contexts using the same model.
It does not change EF's rules against concurrent operations on one context.

Cache accessor and snapshot factories. The per-call key restoration callback captures that call's
entities and original values. Those references are absent from the cached mapping.
Keep connection-specific catalog results outside this cache, as recorded in
[0006](0006-database-schema-validation.md).

## Alternatives and trade-offs

Caching by entity or context CLR type alone would conflate distinct runtime models.
A strong global dictionary keyed by models would retain abandoned models until explicitly cleared.
Building the mapping on every call would repeat delegate and SQL construction.
Using model identity lets the cache follow the EF model lifetime without an invalidation API.
Database migrations can change a target while the runtime model remains reachable, so mapping reuse
does not establish that the database still matches it.

## Evidence

[EfModel.cs](../../PgYeet/EfModel.cs) defines `Cache`, `For<T>`, `EfTableInfo<T>` and `BuildKeySnapshot`.
The current test suite has no dedicated test for garbage collection of models or isolation
between dynamic models. Add focused coverage when changing the cache key or lifetime.
[KeyRestorationTests.cs](../../PgYeet.Tests/KeyRestorationTests.cs) exercises operation-local original-key restoration.

See [ARCHITECTURE.md](../ARCHITECTURE.md) for ownership boundaries and [INTERNALS.md](../INTERNALS.md)
for mapping construction and use.
