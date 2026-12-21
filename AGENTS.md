# PgYeet contributor notes

Read [CONTRIBUTING.md](CONTRIBUTING.md) and the [usage contract](docs/USAGE.md) before changing
behavior. Keep the public surface focused on `DbSet<T>.YeetAsync` for EF Core and PostgreSQL.
Document public behavior in the XML comments, both READMEs and the usage guide. Record changes
under `Unreleased` in [CHANGELOG.md](CHANGELOG.md).

Use the [documentation index](docs/README.md) to find the [execution paths](docs/ARCHITECTURE.md),
[design decisions](docs/adr/README.md) and [test map](docs/TESTING.md#test-map) for a change.

## Invariants to test

- Enumerate the input once. Direct COPY must stream without modifying the objects. Check the
  target's binary types on the active connection and preserve explicit CLR values for defaults.
- Derive the mapping from the runtime EF model. Quote identifiers and keep entity values out of SQL.
  Avoid caching database validation by model or CLR type.
- For generated keys, verify each object's key against its own stored values from a fresh connection.
  Preserve distinct-reference validation, the staging ordinal and the sequence checks.
- Respect transaction ownership. Test failure after partial key assignment, savepoint recovery,
  cancellation and cleanup. An outer rollback after a successful call leaves CLR keys assigned.

## Local checks

Select the exact SDK in [global.json](global.json). Run the [CI checks](.github/workflows/ci.yml)
from the repository root with Docker available for disposable PostgreSQL instances.

```sh
dotnet --version
dotnet restore PgYeet.sln --locked-mode -p:NuGetAudit=true -p:NuGetAuditMode=all -warnaserror
dotnet build PgYeet.sln --no-restore -c Release -warnaserror
dotnet format whitespace PgYeet.sln --no-restore --verify-no-changes
dotnet test PgYeet.Tests/PgYeet.Tests.csproj --no-build -c Release
```

The [smoke consumer](samples/PgYeet.PackageSmoke/PgYeet.PackageSmoke.csproj) is outside the solution.
Follow [the packing and smoke steps](docs/RELEASING.md) to verify the exact local package.
Keep dependency locks and the packed-consumer template in sync.

Use [the benchmark instructions](docs/BENCHMARKS.md) only with a disposable database. Benchmark
setup and cleanup create, truncate and drop database objects. Pushing a `v*` tag triggers the
[release workflow](.github/workflows/release.yml). Local validation requires no tag or publication.
