using System.Collections;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace PgYeet.Tests;

public sealed class TransactionAndTriggerTests(PostgresFixture pg)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => pg.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private TestDbContext NewContext() => new(pg.Options);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TransactionScope_respects_commit_and_rollback(bool returnGeneratedKeys, bool commit)
    {
        var people = MakePeople(2);

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var db = NewContext();
            await db.Database.OpenConnectionAsync();
            Assert.NotNull(Transaction.Current);
            Assert.Null(db.Database.CurrentTransaction);

            Assert.Equal(people.Length, await db.People.YeetAsync(people, returnGeneratedKeys));
            Assert.Equal(people.Length, await db.People.CountAsync());
            Assert.All(people, person => Assert.Equal(returnGeneratedKeys, person.Id > 0));

            if (commit)
                scope.Complete();
        }

        await using var reader = NewContext();
        var stored = await reader.People.AsNoTracking().OrderBy(person => person.Id).ToArrayAsync();
        Assert.Equal(commit ? people.Length : 0, stored.Length);

        if (commit)
        {
            Assert.Equal(people.Select(person => person.Name), stored.Select(person => person.Name));

            if (returnGeneratedKeys)
                Assert.Equal(people.Select(person => person.Id), stored.Select(person => person.Id));
        }

        // An external rollback does not undo generated keys already assigned to the objects.
        Assert.All(people, person => Assert.Equal(returnGeneratedKeys, person.Id > 0));
    }

    [Fact]
    public async Task Generated_key_error_rolls_back_its_savepoint_and_keeps_TransactionScope_usable()
    {
        var before = MakePeople(1, "before");
        var invalid = MakePeople(1, new string('x', 201));
        var after = MakePeople(1, "after");

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var db = NewContext();
            await db.Database.OpenConnectionAsync();
            Assert.Null(db.Database.CurrentTransaction);
            await db.People.YeetAsync(before);

            var error = await Assert.ThrowsAsync<PostgresException>(() => db.People.YeetAsync(invalid));
            Assert.Equal(PostgresErrorCodes.StringDataRightTruncation, error.SqlState);
            Assert.Equal(0, invalid[0].Id);
            Assert.Equal(before[0].Name, (await db.People.AsNoTracking().SingleAsync()).Name);

            Assert.Equal(1, await db.People.YeetAsync(after));
            scope.Complete();
        }

        await using var reader = NewContext();
        var stored = await reader.People.AsNoTracking().OrderBy(person => person.Id).ToArrayAsync();
        Assert.Equal(new[] { before[0].Name, after[0].Name }, stored.Select(person => person.Name));
        Assert.Equal(new[] { before[0].Id, after[0].Id }, stored.Select(person => person.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_array_and_iterator_do_not_fire_a_statement_trigger(bool returnGeneratedKeys)
    {
        await using var db = NewContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await InstallStatementTriggerAsync(db);

        Assert.Equal(0, await db.People.YeetAsync(Array.Empty<Person>(), returnGeneratedKeys));
        Assert.Equal(0, await StatementTriggerCountAsync(db));

        var iterator = new SingleUsePeople(Array.Empty<Person>());
        Assert.Equal(0, await db.People.YeetAsync(iterator, returnGeneratedKeys));
        Assert.Equal(1, iterator.EnumerationCount);
        Assert.True(iterator.Disposed);
        Assert.Equal(0, await StatementTriggerCountAsync(db));
        Assert.Equal(0, await db.People.CountAsync());
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 3)]
    [InlineData(true, 1)]
    [InlineData(true, 3)]
    public async Task Single_use_iterator_preserves_first_row_and_is_disposed(bool returnGeneratedKeys, int count)
    {
        await using var db = NewContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await InstallStatementTriggerAsync(db);
        var people = MakePeople(count);
        var iterator = new SingleUsePeople(people);

        Assert.Equal(count, await db.People.YeetAsync(iterator, returnGeneratedKeys));

        Assert.Equal(1, iterator.EnumerationCount);
        Assert.True(iterator.Disposed);
        Assert.Equal(1, await StatementTriggerCountAsync(db));
        var stored = await db.People.AsNoTracking().OrderBy(person => person.Id).ToArrayAsync();
        Assert.Equal(people.Select(person => person.Name), stored.Select(person => person.Name));

        if (returnGeneratedKeys)
            Assert.Equal(people.Select(person => person.Id), stored.Select(person => person.Id));
        else
            Assert.All(people, person => Assert.Equal(0, person.Id));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Throwing_iterator_is_disposed_and_connection_remains_usable(bool returnGeneratedKeys, int count)
    {
        await using var db = NewContext();
        await db.Database.OpenConnectionAsync();
        var expected = new InvalidOperationException("Enumeration failed.");
        var people = MakePeople(count);
        var iterator = new SingleUsePeople(people, expected);

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.People.YeetAsync(iterator, returnGeneratedKeys));

        Assert.Same(expected, actual);
        Assert.Equal(1, iterator.EnumerationCount);
        Assert.True(iterator.Disposed);
        Assert.All(people, person => Assert.Equal(0, person.Id));
        Assert.Equal(System.Data.ConnectionState.Open, db.Database.GetDbConnection().State);
        Assert.Equal(0, await db.People.CountAsync());
        Assert.Equal(1, await db.People.YeetAsync(MakePeople(1)));
    }

    [Fact]
    public async Task Cancellation_between_direct_copy_rows_aborts_copy_and_keeps_connection_usable()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var db = NewContext();
        await db.Database.OpenConnectionAsync(cancellation.Token);
        var people = MakePeople(2);
        var firstRowWritten = false;
        var disposed = false;

        IEnumerable<Person> Rows()
        {
            try
            {
                yield return people[0];
                firstRowWritten = true;
                cancellation.Cancel();
                yield return people[1];
            }
            finally
            {
                disposed = true;
            }
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            db.People.YeetAsync(Rows(), returnGeneratedKeys: false, ct: cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(firstRowWritten);
        Assert.True(disposed);
        Assert.All(people, person => Assert.Equal(0, person.Id));
        Assert.Equal(System.Data.ConnectionState.Open, db.Database.GetDbConnection().State);
        using var verification = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reader = NewContext();
        Assert.Equal(0, await reader.People.CountAsync(verification.Token));
        Assert.Equal(0, await db.People.CountAsync(verification.Token));
        Assert.Equal(1, await db.People.YeetAsync(MakePeople(1), ct: verification.Token));
        Assert.Equal(1, await reader.People.CountAsync(verification.Token));
    }

    [Fact]
    public async Task Cancellation_of_blocked_returning_rolls_back_savepoint_and_keeps_transaction_usable()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var db = NewContext();
        await db.Database.OpenConnectionAsync(deadline.Token);
        await using var transaction = await db.Database.BeginTransactionAsync(deadline.Token);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '15s';", deadline.Token);
        var previous = new Item { Id = 1, Code = "before cancellation", Quantity = 1 };
        await db.Items.YeetAsync([previous], ct: deadline.Token);

        await using var blocker = new NpgsqlConnection(db.Database.GetConnectionString());
        await blocker.OpenAsync(deadline.Token);
        await using var blockingTransaction = await blocker.BeginTransactionAsync(deadline.Token);

        await using (var command = new NpgsqlCommand("LOCK TABLE people IN SHARE MODE", blocker, blockingTransaction))
            await command.ExecuteNonQueryAsync(deadline.Token);

        var people = MakePeople(2, "cancelled");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var insertion = db.People.YeetAsync(people, ct: cancellation.Token);

        try
        {
            var writerPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            await WaitForBlockedInsertAsync(blocker, blockingTransaction, writerPid, insertion, deadline.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => insertion.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            cancellation.Cancel();
            await blockingTransaction.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(5));

            try
            {
                await insertion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                // Observe the cancelled task even when polling or an assertion failed.
            }
        }

        Assert.All(people, person => Assert.Equal(0, person.Id));
        Assert.Equal(System.Data.ConnectionState.Open, db.Database.GetDbConnection().State);
        Assert.Equal(0, await db.People.CountAsync(deadline.Token));
        Assert.Equal(previous.Code, (await db.Items.AsNoTracking().SingleAsync(deadline.Token)).Code);
        Assert.Equal(1, await db.People.YeetAsync(MakePeople(1, "after"), ct: deadline.Token));
        await transaction.CommitAsync(deadline.Token);

        await using var reader = NewContext();
        Assert.Equal("after-0", (await reader.People.AsNoTracking().SingleAsync(deadline.Token)).Name);
        Assert.Equal(previous.Code, (await reader.Items.AsNoTracking().SingleAsync(deadline.Token)).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_insert_secondary_rows_do_not_inflate_returned_count(bool returnGeneratedKeys)
    {
        await using var db = NewContext();
        await using var transaction = await db.Database.BeginTransactionAsync();

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE FUNCTION _pgyeet_insert_secondary() RETURNS trigger AS $$
            BEGIN
                IF NEW."Name" NOT LIKE 'secondary:%' THEN
                    INSERT INTO people ("Name", "Email", "IsActive", "CreatedAt", "Score", "Status")
                    VALUES ('secondary:' || NEW."Name", NEW."Email", NEW."IsActive",
                            NEW."CreatedAt", NEW."Score", NEW."Status");
                END IF;
                RETURN NULL;
            END $$ LANGUAGE plpgsql;
            CREATE TRIGGER _pgyeet_insert_secondary AFTER INSERT ON people
                FOR EACH ROW EXECUTE FUNCTION _pgyeet_insert_secondary();
            """);

        var people = MakePeople(2);

        Assert.Equal(people.Length, await db.People.YeetAsync(people, returnGeneratedKeys));

        var stored = await db.People.AsNoTracking().ToArrayAsync();
        Assert.Equal(people.Length * 2, stored.Length);

        foreach (var person in people)
        {
            var original = Assert.Single(stored, row => row.Name == person.Name);
            Assert.Single(stored, row => row.Name == "secondary:" + person.Name);
            Assert.Equal(person.Email, original.Email);
            Assert.Equal(returnGeneratedKeys ? original.Id : 0, person.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rls_returning_requires_select_visibility_and_direct_copy_is_unsupported(bool allowSelect)
    {
        await using var db = NewContext();
        await using var transaction = await db.Database.BeginTransactionAsync();

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE ROLE pgyeet_rls_writer NOLOGIN NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA public TO pgyeet_rls_writer;
            GRANT INSERT ON people TO pgyeet_rls_writer;
            GRANT SELECT ("Id") ON people TO pgyeet_rls_writer;
            GRANT USAGE ON SEQUENCE "people_Id_seq" TO pgyeet_rls_writer;
            ALTER TABLE people ENABLE ROW LEVEL SECURITY;
            CREATE POLICY pgyeet_insert ON people FOR INSERT TO pgyeet_rls_writer WITH CHECK (true);
            """);

        if (allowSelect)
            await db.Database.ExecuteSqlRawAsync(
                "CREATE POLICY pgyeet_select ON people FOR SELECT TO pgyeet_rls_writer USING (true);");

        await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE pgyeet_rls_writer;");

        Assert.False(await db.Database.SqlQueryRaw<bool>(
            "SELECT rolsuper OR rolbypassrls AS \"Value\" FROM pg_roles WHERE rolname = current_user").SingleAsync());

        Assert.False(await db.Database.SqlQueryRaw<bool>(
                "SELECT relowner = current_user::regrole AS \"Value\" FROM pg_class WHERE oid = 'people'::regclass")
            .SingleAsync());

        Assert.True(await db.Database.SqlQueryRaw<bool>(
            "SELECT has_database_privilege(current_user, current_database(), 'TEMP') AS \"Value\"").SingleAsync());

        // INSERT without RETURNING needs only the INSERT policy, even when SELECT is granted on Id.
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO people ("Name", "Email", "IsActive", "CreatedAt", "Status")
            VALUES ('ordinary-insert', '', true, NOW(), 'Active');
            """);

        await transaction.CreateSavepointAsync("before_direct_copy");
        var direct = MakePeople(1, "direct");

        var directError =
            await Assert.ThrowsAsync<PostgresException>(() => db.People.YeetAsync(direct, returnGeneratedKeys: false));

        Assert.Equal(PostgresErrorCodes.FeatureNotSupported, directError.SqlState);
        Assert.Equal(0, direct[0].Id);
        await transaction.RollbackToSavepointAsync("before_direct_copy");
        await transaction.ReleaseSavepointAsync("before_direct_copy");

        var generated = MakePeople(2);

        if (allowSelect)
        {
            Assert.Equal(generated.Length, await db.People.YeetAsync(generated));
            Assert.All(generated, person => Assert.True(person.Id > 0));
        }
        else
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.People.YeetAsync(generated));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            Assert.All(generated, person => Assert.Equal(0, person.Id));
        }

        await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE NONE;");
        var stored = await db.People.AsNoTracking().ToArrayAsync();
        Assert.Equal(allowSelect ? generated.Length + 1 : 1, stored.Length);
        Assert.Single(stored, person => person.Name == "ordinary-insert");

        if (allowSelect)
            foreach (var person in generated)
                Assert.Equal(person.Name, Assert.Single(stored, row => row.Id == person.Id).Name);
    }

    private static async Task WaitForBlockedInsertAsync(
        NpgsqlConnection blocker,
        NpgsqlTransaction transaction,
        int writerPid,
        Task insertion,
        CancellationToken ct)
    {
        using var polling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        polling.CancelAfter(TimeSpan.FromSeconds(5));
        await using var clearSnapshot = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", blocker, transaction);

        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT FROM pg_stat_activity
                WHERE pid = @writer_pid AND state = 'active' AND wait_event_type = 'Lock'
                    AND starts_with(query, 'INSERT INTO "people"') AND strpos(query, 'RETURNING') > 0
                    AND @blocker_pid = ANY(pg_blocking_pids(pid))
            )
            """, blocker, transaction);

        command.Parameters.AddWithValue("writer_pid", writerPid);
        command.Parameters.AddWithValue("blocker_pid", blocker.ProcessID);

        while (true)
        {
            polling.Token.ThrowIfCancellationRequested();

            if (insertion.IsCompleted)
                throw new InvalidOperationException("The INSERT finished before its blocking lock was observed.");

            await clearSnapshot.ExecuteNonQueryAsync(polling.Token);

            if ((bool)(await command.ExecuteScalarAsync(polling.Token))!)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(20), polling.Token);
        }
    }

    private static Task<int> InstallStatementTriggerAsync(TestDbContext db) =>
        db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE _pgyeet_statement_log (value integer NOT NULL);
            CREATE FUNCTION _pgyeet_record_statement() RETURNS trigger AS $$
            BEGIN
                INSERT INTO _pgyeet_statement_log VALUES (1);
                RETURN NULL;
            END $$ LANGUAGE plpgsql;
            CREATE TRIGGER _pgyeet_record_statement AFTER INSERT ON people
                FOR EACH STATEMENT EXECUTE FUNCTION _pgyeet_record_statement();
            """);

    private static Task<long> StatementTriggerCountAsync(TestDbContext db) =>
        db.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM _pgyeet_statement_log").SingleAsync();

    private static Person[] MakePeople(int count, string prefix = "person") =>
        Enumerable.Range(0, count).Select(i => new Person
        {
            Name = $"{prefix}-{i}",
            Email = $"person{i}@example.com",
            IsActive = true,
            CreatedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Status = Status.Active,
        }).ToArray();

    private sealed class SingleUsePeople(Person[] people, Exception? failure = null) : IEnumerable<Person>
    {
        public int EnumerationCount { get; private set; }
        public bool Disposed { get; private set; }

        public IEnumerator<Person> GetEnumerator()
        {
            if (++EnumerationCount != 1)
                throw new InvalidOperationException("The input can only be enumerated once.");

            return Enumerate().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private IEnumerable<Person> Enumerate()
        {
            try
            {
                foreach (var person in people)
                    yield return person;

                if (failure is not null)
                    throw failure;
            }
            finally
            {
                Disposed = true;
            }
        }
    }
}
