# PgYeet documentation

PgYeet inserts one mapped entity type into PostgreSQL with `DbSet<T>.YeetAsync`.
Start with the [minimal EF model](USAGE.md#minimal-model) and the
[first insert](USAGE.md#insert-and-return-generated-keys).

**Which version are you using?** These pages describe the source at the revision you are reading.
For an installed package, use the guide at the matching tag, for example
[the 2.1.0 usage guide](https://github.com/jecacs/PgYeet/blob/v2.1.0/docs/USAGE.md).
The [changelog](../CHANGELOG.md) separates unreleased changes from shipped behavior.

## Using PgYeet

| Task | Start here |
| --- | --- |
| Decide whether objects need generated keys | [Insertion paths](../README.md#direct-streaming) |
| Check a key strategy, converter or generated property | [Mapping support](USAGE.md#supported-mappings-and-limitations) |
| Combine inserts with other database work | [Transactions](USAGE.md#transactions) and [cancellation](USAGE.md#cancellation) |
| Configure the application role | [Permissions](USAGE.md#permissions) and [security boundaries](../SECURITY.md#security-boundaries) |
| Investigate a failed call, unexpected ID or count | [Troubleshooting](TROUBLESHOOTING.md) |
| Evaluate a batch size or compare workloads | [Benchmarks and methodology](BENCHMARKS.md) |

## Working on the library

Follow a call through the [architecture diagrams](ARCHITECTURE.md), then look up the part you
intend to change.

| Question | Guide |
| --- | --- |
| How does the runtime model become column writers and key accessors? | [Internals](INTERNALS.md) |
| What does the server receive and what do the catalog checks prove? | [PostgreSQL](POSTGRESQL.md) |
| Why does a behavior exist and what would a replacement need to preserve? | [Architecture decision records](adr/README.md) |
| Which test catches a regression and how do I run it? | [Testing](TESTING.md) |
| What belongs in a pull request? | [Contributing](../CONTRIBUTING.md) and [agent instructions](../AGENTS.md) |
| How do I verify a local package or recover a release? | [Releasing](RELEASING.md) |

The [usage guide](USAGE.md) defines the public contract. Implementation details and decision
records explain how PgYeet meets it. When behavior changes, update the contract, relevant tests
and [release notes](../CHANGELOG.md#unreleased) together. Use the
[private reporting process](../SECURITY.md#reporting-a-vulnerability) for suspected vulnerabilities.
