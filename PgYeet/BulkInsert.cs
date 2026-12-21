using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace PgYeet;

internal static class BulkInsert
{
    private static readonly Action<ILogger, string, Exception?> LogCopyStarting = LoggerMessage.Define<string>(
        LogLevel.Debug,
        new EventId(1, nameof(LogCopyStarting)),
        "PgYeet COPY: {Sql}");

    private static readonly Action<ILogger, int, Exception?> LogCopyCompleted = LoggerMessage.Define<int>(
        LogLevel.Debug,
        new EventId(2, nameof(LogCopyCompleted)),
        "PgYeet COPY done: {RowCount} rows");

    private static readonly Action<ILogger, int, string, Exception?> LogStagedCopyStarting =
        LoggerMessage.Define<int, string>(
            LogLevel.Debug,
            new EventId(3, nameof(LogStagedCopyStarting)),
            "PgYeet COPY {RowCount} rows: {Sql}");

    public static async Task<int> ExecuteAsync<T>(
        DbContext context, IEnumerable<T> rows,
        bool returnGeneratedKeys,
        CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (rows.TryGetNonEnumeratedCount(out var knownCount) && knownCount == 0)
            return 0;

        var info = EfModel.For<T>(context);
        var stagedRows = info.Identity is not null && returnGeneratedKeys
            ? BufferGeneratedKeyInput(rows, knownCount, ct)
            : null;
        if (stagedRows is { Length: 0 })
            return 0;

        if (context.Database.GetDbConnection() is not NpgsqlConnection connection)
            throw new NotSupportedException(
                "PgYeet supports PostgreSQL via the Npgsql EF Core provider only (Npgsql.EntityFrameworkCore.PostgreSQL).");
        var logger = context.GetService<ILoggerFactory>().CreateLogger("PgYeet");

        await context.Database.OpenConnectionAsync(ct);
        Exception? operationFailure = null;
        try
        {
            if (stagedRows is null)
                return await DirectCopyAsync(connection, info, rows, logger, ct);

            return await StagedInsertAsync(context, connection, info, stagedRows, logger, ct);
        }
        catch (Exception exception)
        {
            operationFailure = exception;
            throw;
        }
        finally
        {
            try
            {
                await context.Database.CloseConnectionAsync();
            }
            catch (Exception closeException) when (operationFailure is not null)
            {
                operationFailure.Data["PgYeet connection close failure"] = closeException;
            }
        }
    }

    private static async Task<int> DirectCopyAsync<T>(
        NpgsqlConnection connection,
        EfTableInfo<T> info,
        IEnumerable<T> rows,
        ILogger logger,
        CancellationToken ct)
    {
        LogCopyStarting(logger, info.DirectCopySql, null);
        var copied = await BinaryCopy.WriteAsync(connection, info, rows, ct);
        LogCopyCompleted(logger, copied, null);
        return copied;
    }

    private static async Task<int> StagedInsertAsync<T>(
        DbContext context,
        NpgsqlConnection connection,
        EfTableInfo<T> info,
        IReadOnlyList<T> rows,
        ILogger logger,
        CancellationToken ct) where T : class
    {
        var cols = info.InsertColumns;
        var identity = info.Identity!;
        var temp = $"_pgyeet_{Guid.NewGuid():N}";
        var ordinal = EfModel.QuoteIdent($"{temp}_ord");
        var columnList = info.ColumnList;

        var currentTransaction = context.Database.CurrentTransaction;
        var enlistmentManager = context.GetService<IRelationalConnection>() as ITransactionEnlistmentManager;
        var ownsTransaction = currentTransaction is null
            && enlistmentManager?.CurrentAmbientTransaction is null
            && enlistmentManager?.EnlistedTransaction is null;
        var transaction = currentTransaction is not null
            ? currentTransaction.GetDbTransaction() as NpgsqlTransaction
              ?? throw new NotSupportedException(
                  "PgYeet: the current DbContext transaction is not an NpgsqlTransaction " +
                  "(is the connection wrapped by a profiler or interceptor?).")
            : ownsTransaction ? await connection.BeginTransactionAsync(ct) : null;
        Action<int>? restoreKeys = null;
        Exception? operationFailure = null;
        var savepointCreated = false;
        try
        {
            if (!ownsTransaction)
            {
                // SQL savepoints also work for enlisted System.Transactions scopes, whose
                // underlying Npgsql transaction is not exposed by EF's CurrentTransaction.
                await ExecuteSavepointAsync(connection, transaction, "SAVEPOINT", temp, ct);
                savepointCreated = true;
            }
            await GuardIdentitySequenceAsync(connection, transaction, info, ct);

            await using (var cmd = new NpgsqlCommand($"CREATE TEMP TABLE {EfModel.QuoteIdent(temp)} ({info.ColumnDefinitions}, {ordinal} bigint) ON COMMIT DROP;", connection, transaction))
            {
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var copy = $"COPY {EfModel.QuoteIdent(temp)} ({columnList}, {ordinal}) FROM STDIN (FORMAT BINARY)";
            LogStagedCopyStarting(logger, rows.Count, copy, null);
            var importer = await connection.BeginBinaryImportAsync(copy, ct);
            Exception? copyFailure = null;
            try
            {
                long ord = 0;
                foreach (var row in rows)
                {
                    await importer.StartRowAsync(ct);
                    for (var i = 0; i < cols.Count; i++)
                        await cols[i].Write(importer, row, ct);
                    await importer.WriteAsync(ord++, NpgsqlDbType.Bigint, ct);
                }
                await importer.CompleteAsync(ct);
            }
            catch (Exception exception)
            {
                copyFailure = exception;
                throw;
            }
            finally
            {
                try
                {
                    await importer.DisposeAsync();
                }
                catch (Exception disposeException) when (copyFailure is not null)
                {
                    copyFailure.Data["PgYeet binary importer disposal failure"] = disposeException;
                }
            }

            var insert =
                $"INSERT INTO {info.QuotedTable} ({columnList}) " +
                $"SELECT {columnList} FROM {EfModel.QuoteIdent(temp)} ORDER BY {ordinal} " +
                $"RETURNING {EfModel.QuoteIdent(identity.Column)};";

            // Identity values are assigned in insertion order, so sorting the returned keys
            // ascending re-aligns them with the entities even if RETURNING comes back unordered.
            // The catalog preflight above proves that the actual backing sequence is positive and
            // non-cyclic. Identity-rewriting BEFORE INSERT triggers remain unsupported.
            var ids = new long[rows.Count];
            var keysAscending = true;
            await using (var cmd = new NpgsqlCommand(insert, connection, transaction))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                var keyType = reader.GetFieldType(0);
                if (keyType != typeof(short) && keyType != typeof(int) && keyType != typeof(long))
                    throw new NotSupportedException(
                        $"PgYeet: generated key column '{identity.Column}' on {info.QuotedTable} has PostgreSQL " +
                        $"type '{reader.GetDataTypeName(0)}'. Generated-key write-back supports smallint, integer and bigint.");

                var read = 0;
                while (await reader.ReadAsync(ct))
                {
                    if (read == ids.Length)
                        throw new InvalidOperationException(
                            $"PgYeet: INSERT ... RETURNING produced more than the expected {ids.Length} keys " +
                            "(a rule or trigger may be multiplying rows); generated keys cannot be correlated.");
                    var id = keyType == typeof(short) ? reader.GetInt16(0)
                        : keyType == typeof(int) ? reader.GetInt32(0)
                        : reader.GetInt64(0);
                    if (read > 0 && id < ids[read - 1])
                        keysAscending = false;
                    ids[read++] = id;
                }
                if (read != ids.Length)
                    throw new InvalidOperationException(
                        $"PgYeet: INSERT ... RETURNING produced {read} keys for {ids.Length} rows " +
                        "(a BEFORE INSERT trigger may be filtering rows); generated keys cannot be correlated.");
            }

            if (!keysAscending)
                Array.Sort(ids);
            for (var i = 0; i < rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                identity.ValidateReserved(ids[i]);
            }

            await using (var cmd = new NpgsqlCommand($"DROP TABLE {EfModel.QuoteIdent(temp)};", connection, transaction))
            {
                await cmd.ExecuteNonQueryAsync(ct);
            }

            restoreKeys = identity.CaptureOriginalKeys(rows, ct);

            for (var i = 0; i < rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                identity.AssignReserved(rows[i], ids[i]);
            }

            if (ownsTransaction) await transaction!.CommitAsync(ct);
            else await ExecuteSavepointAsync(connection, transaction, "RELEASE SAVEPOINT", temp, ct);
            return rows.Count;
        }
        catch (Exception operationException)
        {
            operationFailure = operationException;
            List<Exception>? cleanupFailures = null;
            if (ownsTransaction)
            {
                try
                {
                    await transaction!.RollbackAsync(CancellationToken.None); // ct may already be cancelled
                }
                catch (Exception ex)
                {
                    (cleanupFailures ??= []).Add(ex);
                }
            }
            else if (savepointCreated)
            {
                try
                {
                    await ExecuteSavepointAsync(connection, transaction, "ROLLBACK TO SAVEPOINT", temp, CancellationToken.None);
                    await ExecuteSavepointAsync(connection, transaction, "RELEASE SAVEPOINT", temp, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    (cleanupFailures ??= []).Add(ex);
                }
            }

            if (restoreKeys is not null)
            {
                for (var i = rows.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        restoreKeys(i);
                    }
                    catch (Exception ex)
                    {
                        (cleanupFailures ??= []).Add(ex);
                    }
                }
            }

            if (cleanupFailures is not null)
                operationException.Data["PgYeet cleanup failures"] = new AggregateException(cleanupFailures);

            throw;
        }
        finally
        {
            if (ownsTransaction)
            {
                try
                {
                    await transaction!.DisposeAsync();
                }
                catch (Exception disposeException) when (operationFailure is not null)
                {
                    operationFailure.Data["PgYeet transaction disposal failure"] = disposeException;
                }
            }
        }
    }

    private static async Task ExecuteSavepointAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string operation,
        string name,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"{operation} {EfModel.QuoteIdent(name)};", connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task GuardIdentitySequenceAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        EfTableInfo<T> info,
        CancellationToken ct)
    {
        // Match PostgreSQL's deparser, including function visibility and string escaping;
        // quote_literal/format %L use E-prefixed literals for backslashes instead.
        const string sql =
            """
            SELECT sequence.seqincrement, sequence.seqcycle,
                   attribute.attidentity IN ('a', 'd') OR COALESCE(
                       pg_catalog.pg_get_expr(definition.adbin, definition.adrelid, false) =
                       pg_catalog.format('%s(''%s''::%s)',
                           CASE WHEN pg_catalog.pg_function_is_visible(
                               'pg_catalog.nextval(pg_catalog.regclass)'::pg_catalog.regprocedure)
                               THEN 'nextval' ELSE 'pg_catalog.nextval' END,
                           pg_catalog.replace(
                               CASE pg_catalog.current_setting('standard_conforming_strings')
                                   WHEN 'on' THEN sequence.seqrelid::pg_catalog.regclass::pg_catalog.text
                                   ELSE pg_catalog.replace(sequence.seqrelid::pg_catalog.regclass::pg_catalog.text,
                                       pg_catalog.chr(92), pg_catalog.chr(92) || pg_catalog.chr(92))
                               END,
                               pg_catalog.chr(39), pg_catalog.chr(39) || pg_catalog.chr(39)),
                           pg_catalog.format_type('pg_catalog.regclass'::pg_catalog.regtype, NULL)),
                       false)
            FROM pg_catalog.pg_sequence AS sequence
            JOIN pg_catalog.pg_attribute AS attribute
                ON attribute.attrelid = @table_name::pg_catalog.regclass
                AND attribute.attname = @column_name
                AND NOT attribute.attisdropped
            LEFT JOIN pg_catalog.pg_attrdef AS definition
                ON definition.adrelid = attribute.attrelid AND definition.adnum = attribute.attnum
            WHERE sequence.seqrelid = pg_catalog.pg_get_serial_sequence(@table_name, @column_name)::pg_catalog.regclass;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("table_name", NpgsqlDbType.Text, info.QuotedTable);
        command.Parameters.AddWithValue("column_name", NpgsqlDbType.Text, info.Identity!.Column);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new NotSupportedException(
                $"PgYeet: PostgreSQL did not expose a backing sequence for identity/serial column " +
                $"'{info.Identity.Column}' on {info.QuotedTable}. The database schema may not match the EF model.");

        var increment = reader.GetInt64(0);
        var isCyclic = reader.GetBoolean(1);
        if (increment <= 0)
            throw new NotSupportedException(
                $"PgYeet: identity/serial column '{info.Identity.Column}' on {info.QuotedTable} uses a " +
                "non-positive sequence increment. Generated-key write-back requires a positive increment.");

        if (isCyclic)
            throw new NotSupportedException(
                $"PgYeet: identity/serial column '{info.Identity.Column}' on {info.QuotedTable} uses a " +
                "cyclic sequence. Generated-key write-back does not support sequence wraparound.");

        if (!reader.GetBoolean(2))
            throw new NotSupportedException(
                $"PgYeet: serial column '{info.Identity.Column}' on {info.QuotedTable} does not use a " +
                "direct nextval DEFAULT from its owned sequence. Generated-key write-back requires an " +
                "identity column or an unmodified serial DEFAULT.");
    }

    private static T[] BufferGeneratedKeyInput<T>(IEnumerable<T> entities, int capacity, CancellationToken ct) where T : class
    {
        var unique = new HashSet<T>(capacity, ReferenceEqualityComparer.Instance);
        var buffered = new List<T>(capacity);
        foreach (var row in entities)
        {
            ct.ThrowIfCancellationRequested();
            if (row is null)
                throw new ArgumentException("The entities sequence contains a null element.", nameof(entities));

            if (!unique.Add(row))
                throw new ArgumentException(
                    "The entities sequence contains the same object reference more than once. " +
                    "Generated keys cannot be written back unambiguously; use distinct objects or set " +
                    "returnGeneratedKeys to false.",
                    nameof(entities));
            buffered.Add(row);
        }
        return buffered.ToArray();
    }
}
