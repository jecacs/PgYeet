using Npgsql;
using NpgsqlTypes;

namespace PgYeet;

internal static class BinaryCopy
{
    public static async Task<int> WriteAsync<T>(
        NpgsqlConnection connection,
        EfTableInfo<T> info,
        IEnumerable<T> entities,
        CancellationToken ct)
    {
        NpgsqlBinaryImporter? importer = null;
        Exception? operationFailure = null;
        try
        {
            var rowCount = 0;
            var columns = info.InsertColumns;
            foreach (var row in entities)
            {
                ct.ThrowIfCancellationRequested();
                if (row is null)
                    throw new ArgumentException("The entities sequence contains a null element.", nameof(entities));
                if (rowCount == int.MaxValue)
                    throw new ArgumentOutOfRangeException(
                        nameof(entities),
                        "A single PgYeet operation cannot insert more than Int32.MaxValue rows.");

                // A lazy empty sequence must not start COPY or fire statement-level triggers.
                if (importer is null)
                {
                    await CheckColumnTypesAsync(connection, info, ct);
                    importer = await connection.BeginBinaryImportAsync(info.DirectCopySql, ct);
                }

                await importer.StartRowAsync(ct);
                for (var i = 0; i < columns.Count; i++)
                    await columns[i].Write(importer, row, ct);
                rowCount++;
            }

            if (importer is null) return 0;

            // PostgreSQL reports the rows actually inserted, which can be lower than the input count
            // when a BEFORE INSERT trigger returns NULL. The input limit above makes the conversion safe.
            return checked((int)await importer.CompleteAsync(ct));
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
                if (importer is not null) await importer.DisposeAsync();
            }
            catch (Exception disposeException) when (operationFailure is not null)
            {
                operationFailure.Data["PgYeet binary importer disposal failure"] = disposeException;
            }
        }
    }

    private static async Task CheckColumnTypesAsync<T>(NpgsqlConnection connection, EfTableInfo<T> info, CancellationToken ct)
    {
        // COPY carries bytes, not type OIDs. Resolve the names again on the active connection
        // because a migration or search_path change can invalidate a previously valid EF mapping.
        const string sql = """
            SELECT expected.name, expected.store_type, pg_catalog.format_type(a.atttypid, a.atttypmod)
            FROM ROWS FROM (
                pg_catalog.unnest(@names::pg_catalog.text[]),
                pg_catalog.unnest(@types::pg_catalog.text[])
            ) AS expected(name, store_type)
            LEFT JOIN pg_catalog.pg_attribute AS a
                ON a.attrelid = pg_catalog.to_regclass(@table_name)
                AND a.attname = expected.name AND a.attnum > 0 AND NOT a.attisdropped
            WHERE a.attnum IS NULL OR a.atttypid IS DISTINCT FROM pg_catalog.to_regtype(expected.store_type)::pg_catalog.oid
            LIMIT 1
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("names", info.ColumnNames);
        command.Parameters.AddWithValue("types", info.StoreTypes);
        command.Parameters.AddWithValue("table_name", NpgsqlDbType.Text, info.QuotedTable);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            var actual = reader.IsDBNull(2) ? "<missing>" : reader.GetString(2);
            throw new NotSupportedException(
                $"PgYeet: column '{reader.GetString(0)}' on {info.QuotedTable} requires type '{reader.GetString(1)}' " +
                $"for binary COPY, but PostgreSQL reports '{actual}'. Check the EF model and database schema.");
        }
    }
}
