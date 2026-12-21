# PostgreSQL and driver mechanics

This guide explains the SQL and Npgsql assumptions behind PgYeet. The public behavior belongs in
[USAGE.md](USAGE.md). Use [ARCHITECTURE.md](ARCHITECTURE.md) for the execution flow and
[TROUBLESHOOTING.md](TROUBLESHOOTING.md) for failure diagnosis.

## Binary COPY and live type identity

[EfModel.cs](../PgYeet/EfModel.cs) builds writers from the runtime EF model and its final provider
converters. Each non-null mapped value goes to Npgsql with an explicit PostgreSQL type name. Writer
type names have facets removed, so `numeric(12,2)` becomes `numeric` and
`timestamp(3) with time zone` becomes `timestamp with time zone`. PostgreSQL enforces length,
precision, nullability and other column constraints.

Binary COPY column framing carries lengths and bytes without a column type OID. Equal-sized
representations can therefore be interpreted as a different type when the database and model drift.
For example, the bytes of an `integer` value can be accepted by a `real` column with an unintended
value. Ordinary SQL assignment conversion does not establish compatibility for binary COPY.

Before each nonempty direct COPY, [BinaryCopy.cs](../PgYeet/BinaryCopy.cs) queries `pg_attribute`
on the active connection. It compares each selected column's `atttypid` with the OID resolved by
`to_regtype` from the EF store type. Aliases such as `int4` and `integer` resolve to the same identity.
Type modifiers such as the length in `varchar(200)` are outside this comparison. The check covers
every copied column, including columns whose input values are all `NULL`. Writing a null supplies
no value bytes that could establish type compatibility.

The mapping cache is scoped to the runtime EF model and CLR type. Live database validation runs
again for every nonempty direct call. It observes the connection's current relation and type-name
resolution, including its `search_path`. This catches a recreated table even when the EF model and
connection are reused. The check and COPY are separate commands, so concurrent DDL or a changed
search path can invalidate the result between them. Coordinate schema changes with writers and
keep resolution stable throughout each call.

The generated-key path creates staging columns with the complete EF store-type declarations.
PostgreSQL applies ordinary assignment rules during the final target `INSERT`. Its separate live
preflight validates the key's backing sequence. See
[ADR 0006](adr/0006-database-schema-validation.md) and
[DirectCopyTypeTests.cs](../PgYeet.Tests/DirectCopyTypeTests.cs) for the validation boundary.

## SQL construction and trusted metadata

Schema, table and column identifiers come from the runtime EF mapping. PgYeet quotes each
identifier and doubles embedded double quotes. Entity values travel through the binary importer.
Catalog query inputs use parameters.

Store-type declarations are inserted into staging-table DDL as SQL type syntax. The EF model is
trusted application configuration, including custom store-type declarations and converters.
Application input must stay out of that configuration. An unspecified EF schema leaves the table
name unqualified, so the active session chooses the relation through `search_path`.

## Statement shapes for the test model

The following non-runnable shapes use `Person` from
[TestModel.cs](../PgYeet.Tests/TestModel.cs). Its table name is `people`, its property names retain
their case, and its default fixture resolves the table to `public.people`. `<token>` represents the
per-call random suffix. Npgsql supplies the binary COPY payload. Column order comes from the EF
mapping and remains consistent across each call's commands.

Direct insertion has one COPY command after the type check. The identity key is omitted and every
selected CLR value is copied, including explicit values for properties with database defaults.

```text
COPY "people" ("CreatedAt", "Email", "IsActive", "Name", "Score", "Status")
FROM STDIN (FORMAT BINARY)
```

Generated-key insertion uses these shapes within a transaction or savepoint.

```text
CREATE TEMP TABLE "_pgyeet_<token>" (
    "CreatedAt" timestamp with time zone,
    "Email" character varying(320),
    "IsActive" boolean,
    "Name" character varying(200),
    "Score" integer,
    "Status" character varying(20),
    "_pgyeet_<token>_ord" bigint
) ON COMMIT DROP;

COPY "_pgyeet_<token>"
    ("CreatedAt", "Email", "IsActive", "Name", "Score", "Status", "_pgyeet_<token>_ord")
FROM STDIN (FORMAT BINARY)

INSERT INTO "people" ("CreatedAt", "Email", "IsActive", "Name", "Score", "Status")
SELECT "CreatedAt", "Email", "IsActive", "Name", "Score", "Status"
FROM "_pgyeet_<token>"
ORDER BY "_pgyeet_<token>_ord"
RETURNING "Id";

DROP TABLE "_pgyeet_<token>";
```

The private ordinal starts at zero and follows the buffered input references. Its name includes the
temporary-table suffix, avoiding a collision with a mapped column named `__ord`. The staging table
contains the insertable columns and the ordinal. Defaults for omitted columns, target constraints and triggers
take effect during the final insert.

## Sequence validation and key correlation

[BulkInsert.cs](../PgYeet/BulkInsert.cs) buffers distinct object references and validates the live
sequence before creating the staging table. `pg_get_serial_sequence` resolves the sequence owned
by the mapped identity or serial column. The guard reads `pg_sequence` and requires a positive
increment with cycling disabled. EF identity annotations receive corresponding model checks.

A serial column also requires its current default to be the canonical direct call to PostgreSQL's
built-in `nextval` on that owned sequence. Ownership survives some default changes. The guard
therefore compares `pg_get_expr` output with a reconstructed canonical expression, accounting for
function visibility, regclass rendering, string quoting and `standard_conforming_strings`.
An alternate sequence, arithmetic around `nextval`, a missing default, or a shadowing function
fails this check. Identity columns are recognized through `attidentity`.
[SchemaDriftTests.cs](../PgYeet.Tests/SchemaDriftTests.cs) covers these cases and quoted identifiers.

`ORDER BY` supplies rows to the insert in ordinal order. `RETURNING` has no ordering guarantee.
PgYeet collects the returned `smallint`, `integer` or `bigint` keys and sorts them when needed,
then assigns them to the buffered references in input order. This relies on increasing generated
values for the inserted rows. Gaps and positive increments greater than one preserve that ordering.
Sequence consumption by other sessions or secondary trigger inserts can create gaps.

Exactly one returned key is required per buffered row. All keys are checked for CLR range and
converter compatibility before assignment. Sequence reset, alteration or key rewriting during a
call can break the correlation assumptions. Coordinate those operations with writers. See
[ADR 0003](adr/0003-generated-key-correlation.md) for the correlation decision.

## Transactions, triggers and locks

The generated-key path starts an Npgsql transaction when the caller has none. Within an EF
transaction or an enlisted transaction scope, it issues a quoted SQL savepoint on the same
connection. SQL savepoints also cover enlisted scopes whose transaction is absent from EF's
`CurrentTransaction`.

On success, PgYeet drops the staging table, snapshots original CLR keys, assigns generated keys,
then commits its transaction or releases its savepoint. `ON COMMIT DROP` also bounds the temporary
table's lifetime. On failure it attempts rollback with a non-cancelled token, followed by restoration
of every original key when a snapshot exists. A caller rollback after a successful call leaves the
assigned CLR keys in memory. The direct path creates no savepoint, so the caller owns transaction
recovery after a PostgreSQL error. See
[KeyRestorationTests.cs](../PgYeet.Tests/KeyRestorationTests.cs) for partial-assignment failures.

Both target COPY and INSERT run PostgreSQL triggers and constraints. A filtering `BEFORE INSERT`
trigger reduces the direct path's returned count. On the generated-key path it causes a key-count
mismatch and rollback. Same-count key rewriting can evade that check and is unsupported. Separate
inserts executed by a trigger contribute their own rows without increasing the top-level result
count. Empty input starts no target statement and fires no statement trigger.

Target writes acquire PostgreSQL locks and may wait on concurrent transactions. The generated
path can finish copying to its private temporary table before waiting on the target insert. A
`SHARE` table lock blocks that insert in
[TransactionAndTriggerTests.cs](../PgYeet.Tests/TransactionAndTriggerTests.cs), which also verifies
cancellation, savepoint recovery, secondary trigger inserts and transaction-scope ownership.
PgYeet adds no migration lock spanning its catalog preflight and write.

For a role subject to row-level security, PostgreSQL rejects direct `COPY FROM` on the protected
target. The generated-key path copies into its private staging table and then uses an ordinary
target `INSERT ... RETURNING`. The role needs an accepting insert policy and SELECT policy
visibility for the returned row, alongside the required grants. Table owners and roles with RLS
bypass privileges can observe different behavior. The same integration test exercises a restricted
role with and without SELECT visibility.

## Read-only catalog diagnostics

These `psql` examples use the `public.people` table from the
[test fixture](../PgYeet.Tests/PostgresFixture.cs). They read catalog and session state without
advancing the sequence. For another model, substitute its schema, table, column names and expected
types throughout. Match the application's database, role and search path. A separate diagnostic
session cannot see another session's temporary tables.

Check session resolution and all six copied column identities. A matching fixture reports
`type_identity_matches = true` for each row.

```sql
SELECT current_database(), current_user,
       pg_catalog.current_setting('search_path') AS search_path,
       pg_catalog.current_setting('standard_conforming_strings') AS standard_conforming_strings;

WITH expected(name, store_type) AS (
    VALUES ('CreatedAt', 'timestamp with time zone'),
           ('Email', 'character varying(320)'),
           ('IsActive', 'boolean'),
           ('Name', 'character varying(200)'),
           ('Score', 'integer'),
           ('Status', 'character varying(20)')
)
SELECT expected.name, expected.store_type,
       pg_catalog.format_type(a.atttypid, a.atttypmod) AS actual_type,
       COALESCE(a.atttypid = pg_catalog.to_regtype(expected.store_type)::pg_catalog.oid, false)
           AS type_identity_matches
FROM expected
LEFT JOIN pg_catalog.pg_attribute AS a
    ON a.attrelid = pg_catalog.to_regclass('public.people')
    AND a.attname = expected.name AND a.attnum > 0 AND NOT a.attisdropped
ORDER BY expected.name;
```

Inspect the owned sequence and the deparsed default. The unmodified fixture has identity kind `d`,
increment `1` and `seqcycle = false`. Its identity column can have a null `column_default`.
For serial mappings, the runtime guard additionally performs the canonical-default comparison
described above.

```sql
SELECT a.attidentity AS identity_kind,
       pg_catalog.pg_get_serial_sequence('public.people', 'Id') AS owned_sequence,
       s.seqincrement, s.seqcycle,
       pg_catalog.pg_get_expr(d.adbin, d.adrelid, false) AS column_default
FROM pg_catalog.pg_attribute AS a
LEFT JOIN pg_catalog.pg_attrdef AS d
    ON d.adrelid = a.attrelid AND d.adnum = a.attnum
LEFT JOIN pg_catalog.pg_sequence AS s
    ON s.seqrelid = pg_catalog.pg_get_serial_sequence('public.people', 'Id')::pg_catalog.regclass
WHERE a.attrelid = 'public.people'::pg_catalog.regclass
    AND a.attname = 'Id' AND NOT a.attisdropped;
```

Inspect application triggers and RLS state. `rls_applies_to_current_user` reflects the diagnostic
role. Policy expressions and grants still need to admit the application's specific rows.

```sql
SELECT tgname, tgenabled, pg_catalog.pg_get_triggerdef(oid, true) AS definition
FROM pg_catalog.pg_trigger
WHERE tgrelid = 'public.people'::pg_catalog.regclass AND NOT tgisinternal
ORDER BY tgname;

SELECT relrowsecurity, relforcerowsecurity,
       pg_catalog.row_security_active(oid) AS rls_applies_to_current_user
FROM pg_catalog.pg_class
WHERE oid = 'public.people'::pg_catalog.regclass;

SELECT policyname, roles, cmd, qual, with_check
FROM pg_catalog.pg_policies
WHERE schemaname = 'public' AND tablename = 'people'
ORDER BY policyname;
```

Inspect sessions holding or waiting for locks on the target relation. Visibility of other sessions'
activity depends on the diagnostic role's privileges.

```sql
SELECT a.pid, a.state, a.wait_event_type, a.wait_event,
       pg_catalog.pg_blocking_pids(a.pid) AS blocking_pids
FROM pg_catalog.pg_stat_activity AS a
WHERE a.datname = current_database()
    AND EXISTS (
        SELECT FROM pg_catalog.pg_locks AS l
        WHERE l.pid = a.pid AND l.relation = 'public.people'::pg_catalog.regclass
    )
ORDER BY a.pid;
```
