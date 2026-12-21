# 0007 — Public API and compatibility

**Status** · Implemented in the [documented revision](README.md#scope).

## Context

PgYeet inserts PostgreSQL rows from EF Core mappings. Its transport and key protocol are provider-specific.
Exposing those internals would expand the compatibility contract beyond the operation consumers need.

## Decision

Keep `PgYeetExtensions` as the only exported type and `DbSet<T>.YeetAsync` as its only operation.
Preserve `Task<int>`, the `class` constraint on `T`, and the ordered parameters `dbSet`, `entities`,
`returnGeneratedKeys`, `ct`. The optional defaults remain `true` and `default` respectively.
Parameter names are compatibility surface because callers can use named arguments.

Accept synchronous `IEnumerable<T>`, insert immediately, and use the runtime EF mapping.
Bypass change tracking, SaveChanges interceptors, client value generation and navigation graph
persistence. Helpers, writers and transaction machinery remain internal.
Updates, deletes, merge, upsert and other providers are outside the supported operation.

The current package project targets `net11.0`. EF Core Relational, Npgsql and the Npgsql EF provider
each use `[11.0.0,12.0.0)` dependency ranges. PostgreSQL server support follows the matching provider.
The integration fixture uses PostgreSQL 18, which identifies the test baseline. Other server versions
and extension types require separate verification.

Apply the project's semantic versioning policy to public signatures and documented behavior.
Removing a target framework requires a major version. Service a dependency line while its .NET,
EF Core and Npgsql upstreams remain supported, and document compatibility changes explicitly.

## Alternatives and trade-offs

A public low-level COPY API would expose transport and lifetime details to consumers.
Additional providers or write operations would require their own mapping and correctness contracts.
Supporting multiple framework/provider majors would require separate compatibility and validation coverage.
The narrow API keeps behavior reviewable while applications own those broader persistence choices.

## Evidence

- [PgYeetExtensions.cs](../../PgYeet/PgYeetExtensions.cs) declares the public signature and XML contract.
- [Public API tests](../../PgYeet.Tests/PublicApiTests.cs) lock members, parameter names and defaults.
- [PgYeet.csproj](../../PgYeet/PgYeet.csproj) defines the framework and bounded dependencies.
- [PostgresFixture.cs](../../PgYeet.Tests/PostgresFixture.cs) defines the integration database baseline.

See [USAGE.md](../USAGE.md) for normative behavior and [ARCHITECTURE.md](../ARCHITECTURE.md) for scope.
