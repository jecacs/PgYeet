# Testing PgYeet

This guide helps maintainers choose tests, add regressions and report reproducible results.
The [usage guide](USAGE.md) defines public behavior. [CONTRIBUTING.md](../CONTRIBUTING.md#build-and-test)
and the [CI workflow](../.github/workflows/ci.yml) define the complete quality gates.

## Quick workflow

Work from the repository root with the SDK selected by [global.json](../global.json).
Follow the [development prerequisites](../CONTRIBUTING.md#development-prerequisites), then complete
the locked restore and Release build in the contributor workflow before using `--no-build` below.
Rebuild after changing source files or copied workflow fixtures.

Run the relevant class or case while developing. Before handing off a change, run the complete
contributor quality gates and the applicable package checks. Record the command, selected tests,
outcome and environment. Use [TROUBLESHOOTING.md](TROUBLESHOOTING.md) to investigate failures.

## Focused runs

Use a fully qualified class name to select a module.

```bash
dotnet test PgYeet.Tests/PgYeet.Tests.csproj --no-build -c Release \
  --filter 'FullyQualifiedName~PgYeet.Tests.ProviderMappingTests' --verbosity normal
```

For a different change, replace the quoted expression after `--filter` with one of these.
Keep the single quotes around the expression so the shell passes the entire filter to the test runner.

- Model guards and public API — `'FullyQualifiedName~PgYeet.Tests.GuardTests|FullyQualifiedName~PgYeet.Tests.PublicApiTests'`
- Direct type checks — `'FullyQualifiedName~PgYeet.Tests.DirectCopyTypeTests|FullyQualifiedName~PgYeet.Tests.SchemaDriftTests'`
- Transaction recovery — `'FullyQualifiedName~PgYeet.Tests.KeyRestorationTests|FullyQualifiedName~PgYeet.Tests.TransactionAndTriggerTests'`
- Cancellation while waiting for the target insert — `'FullyQualifiedName~Cancellation_of_blocked_returning'`
- Release recovery — `'FullyQualifiedName~PgYeet.Tests.ReleaseWorkflowTests'`

Add `--list-tests` to confirm which cases the filter selects. A method filter selects all its theory cases.
Guard, public API and release-script tests run independently of Docker. The release-script tests
require the Bash and `jq` prerequisites documented in the contributor guide.

## Test map

| Module | What to verify |
| --- | --- |
| [YeetTests](../PgYeet.Tests/YeetTests.cs) | Both paths, streaming, duplicate references, sequence guards, trigger filtering and staging cleanup |
| [PersistenceTests](../PgYeet.Tests/PersistenceTests.cs) | Fresh reads, key-to-row correspondence, nulls, special characters and sequential batches |
| [ProviderMappingTests](../PgYeet.Tests/ProviderMappingTests.cs) | CLR and shadow `xmin`, generated search vectors, computed columns, defaults and composed converters |
| [DirectCopyTypeTests](../PgYeet.Tests/DirectCopyTypeTests.cs) | Aliases, facets, arrays and a replaced table with incompatible types even when all supplied values are null |
| [SchemaDriftTests](../PgYeet.Tests/SchemaDriftTests.cs) | Quoted names, integer key widths, serial defaults, sequence ownership and physical type changes |
| [TransactionAndTriggerTests](../PgYeet.Tests/TransactionAndTriggerTests.cs) | Enlisted scopes, savepoints, enumeration, cancellation during COPY or INSERT, secondary trigger writes and RLS |
| [KeyRestorationTests](../PgYeet.Tests/KeyRestorationTests.cs) | Partial setter failure, cancellation during assignment, nonzero original keys and caller transaction recovery |
| [GuardTests](../PgYeet.Tests/GuardTests.cs) | Rejected mappings and key strategies, pre-cancellation and cancellation during buffering |
| [PublicApiTests](../PgYeet.Tests/PublicApiTests.cs) | Exported type, method signature, generic constraint, parameter names and optional defaults |
| [ReleaseWorkflowTests](../PgYeet.Tests/ReleaseWorkflowTests.cs) | Script extraction, staged assets, retry recovery and preservation of the original package bytes |

Database tests use [PostgresFixture](../PgYeet.Tests/PostgresFixture.cs) to start and dispose their
PostgreSQL container. Its shared schema comes from [TestModel](../PgYeet.Tests/TestModel.cs), and
`ResetAsync` truncates the common tables. Mapping and schema-drift suites provide their additional
table setup. Temporary-table cases retain the session that owns those tables.

The fixture and [package smoke script](../scripts/test-package.sh) use a pinned PostgreSQL image.
Both accept `PGYEET_TEST_POSTGRES_IMAGE` for an explicit alternate image. Record the image and digest
with the result when using that override. A focused database run still requires Docker and may pull
the image before starting its container.

## Adding a regression

Choose the module whose invariant is changing and keep the reproduction small. Exercise both
`returnGeneratedKeys` settings when the behavior applies to both paths. Include the runtime EF
configuration and the actual PostgreSQL schema when reproducing a mapping or migration issue.
Keep unusual identifiers, converted values, nulls and explicit CLR defaults in cases that depend on them.

Use these assertion patterns when extending the suite.

- For persistence, dispose the writer after commit and query through a fresh context with
  `AsNoTracking`, or use an independent raw connection. For temporary tables and uncommitted work,
  query on the owning session and verify committed results separately when applicable.
- For generated keys, give each object distinct marker values. Read by each assigned key and compare
  that object's stored values. Include deliberately unordered markers to expose correlation mistakes.
- For direct COPY, assert the input keys and other CLR values remain unchanged. Use a single-use
  enumerable that records disposal when testing streaming, empty input or enumeration failures.
- For restoration, initialize keys with distinct nonzero sentinel values and fail after some
  assignments have occurred. Assert the original values and the stored database outcome. The setter
  callback in [KeyRestorationTests](../PgYeet.Tests/KeyRestorationTests.cs) provides this pattern.
- For caller-owned transactions, insert a sentinel row before the failing call and another after
  recovery. Commit and read both from a fresh context. Check rollback and temporary-table cleanup
  at the ownership boundary. A caller rollback after a successful call leaves assigned CLR keys intact.
- For schema validation, reuse the EF model and connection while changing the resolved table or
  sequence. Include all-null values for an incompatible nullable column to test the catalog check.
- For cancellation, synchronize with the phase being tested and bound waits and cleanup. The blocked
  RETURNING case observes PostgreSQL lock state before cancelling. Verify connection or transaction
  reuse with a subsequent operation and a fresh verification token.

When reporting a failure, include the commit and relevant working-tree changes, exact filter,
SDK/runtime, resolved EF Core and Npgsql versions, server image, model/schema, selected path and
transaction ownership. Include the exception chain and SQLSTATE where available. Remove credentials
and private data. Preserve the smallest failing case so the fix and its regression can be reviewed
together.

## Package verification

The test project references the library project. Verify the packed consumer as well when changing
packaging, dependencies or preparing a release.
Follow [RELEASING.md](RELEASING.md#6-pack-exactly-what-will-be-published)
to pack and inspect the local package. After packing into `artifacts`, run the shared smoke script.

```bash
package_version="$(dotnet msbuild PgYeet/PgYeet.csproj -getProperty:Version -nologo)"
bash scripts/test-package.sh "artifacts/PgYeet.${package_version}.nupkg"
```

The script restores the [smoke consumer](../samples/PgYeet.PackageSmoke/PgYeet.PackageSmoke.csproj)
in locked mode into a fresh package cache and compares the restored package bytes with the input.
It starts its own disposable PostgreSQL container and runs
[consumer assertions](../samples/PgYeet.PackageSmoke/Program.cs) for the public API, mapping guards,
generated-key correlation, direct COPY, nullable values and rollback.

Dependency changes require deliberate updates to the ordinary
[consumer lock](../samples/PgYeet.PackageSmoke/packages.lock.json) and the
[packed lock template](../samples/PgYeet.PackageSmoke/packages.packed.lock.template.json).
The script substitutes only the local PgYeet version and content hash into the template.
Keep locked restore enabled when investigating dependency drift.

## Evidence boundaries

The checked-in projects, lock files and default container image define the environment exercised by
the normal run. The suite uses representative mappings. New scalar or extension-type support claims
need focused coverage for the exact provider configuration and server extension involved.

The transaction tests exercise one database connection per operation. Distributed transaction
behavior requires separate evidence. Production deployments need checks with their exact role grants
and policies. The [usage contract](USAGE.md#identity-sequences-triggers-and-correlation) describes
the sequence assumptions and excludes identity-rewriting triggers. The catalog-check cases exercise
validation before COPY. Concurrent schema changes during an operation remain subject to the
[schema-stability requirement](USAGE.md#direct-streaming).

[ReleaseWorkflowTests](../PgYeet.Tests/ReleaseWorkflowTests.cs) replace `gh` and `curl` with local
fixtures, including [Fixtures/gh.sh](../PgYeet.Tests/Fixtures/gh.sh). They cover selected script
behavior. Live GitHub permissions, trusted publishing and NuGet availability are separate release
concerns covered by the [release guide](RELEASING.md).

Performance measurements follow [BENCHMARKS.md](BENCHMARKS.md) and require a disposable database.
Benchmark setup and cleanup create, truncate and drop objects. Correctness tests and local package
smoke require no release tag. Pushing a `v*` tag triggers the
[release workflow](../.github/workflows/release.yml).
