using Microsoft.EntityFrameworkCore;
using Xunit;

namespace PgYeet.Tests;

public sealed class DirectCopyTypeTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Direct_copy_accepts_matching_type_aliases_and_facets()
    {
        await using var db = NewContext();
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await CreateMatchingTempTableAsync(db);
        var rows = new[] { MakeRow(1, 42), MakeRow(2, null) };

        Assert.Equal(rows.Length, await db.Set<CopyRow>().YeetAsync(rows, returnGeneratedKeys: false));

        var stored = await db.Set<CopyRow>().AsNoTracking().OrderBy(row => row.Id).ToArrayAsync();
        Assert.Equal(rows.Length, stored.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i].Id, stored[i].Id);
            Assert.Equal(rows[i].Label, stored[i].Label);
            Assert.Equal(rows[i].Amount, stored[i].Amount);
            Assert.Equal(rows[i].OptionalNumber, stored[i].OptionalNumber);
            Assert.Equal(rows[i].Numbers, stored[i].Numbers);
            Assert.Equal(rows[i].RecordedAt, stored[i].RecordedAt);
        }
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Direct_copy_rechecks_recreated_table_even_when_mismatched_values_are_all_null()
    {
        await using var db = NewContext();
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await CreateMatchingTempTableAsync(db);
        Assert.Equal(1, await db.Set<CopyRow>().YeetAsync([MakeRow(1, 42)], returnGeneratedKeys: false));

        // Keep the connection, EF model and table name; replace only the relation it resolves to.
        await db.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE pg_temp."Direct Copy Rows" RENAME TO "Original Copy Rows";
            CREATE TEMP TABLE "Direct Copy Rows"
                (LIKE pg_temp."Original Copy Rows" INCLUDING ALL) ON COMMIT DROP;
            ALTER TABLE pg_temp."Direct Copy Rows" ALTER COLUMN "Optional Number" TYPE real;
            """);
        var rejected = new[] { MakeRow(2, null), MakeRow(3, null) };

        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => db.Set<CopyRow>().YeetAsync(rejected, returnGeneratedKeys: false));

        Assert.Contains("Optional Number", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, await db.Set<CopyRow>().CountAsync());
        Assert.Equal(1, await db.Database.SqlQueryRaw<long>(
            "SELECT count(*) AS \"Value\" FROM pg_temp.\"Original Copy Rows\"").SingleAsync());

        await db.Database.ExecuteSqlRawAsync(
            """
            DROP TABLE pg_temp."Direct Copy Rows";
            ALTER TABLE pg_temp."Original Copy Rows" RENAME TO "Direct Copy Rows";
            """);
        Assert.Equal(1, await db.Set<CopyRow>().YeetAsync([MakeRow(4, null)], returnGeneratedKeys: false));
        var stored = await db.Set<CopyRow>().AsNoTracking().OrderBy(row => row.Id).ToArrayAsync();
        Assert.Equal(new[] { 1, 4 }, stored.Select(row => row.Id));
        Assert.Equal(42, stored[0].OptionalNumber);
        Assert.Null(stored[1].OptionalNumber);
    }

    private CopyContext NewContext() => new(pg.CreateOptions<CopyContext>());

    private static Task<int> CreateMatchingTempTableAsync(CopyContext db) =>
        db.Database.ExecuteSqlRawAsync(
            """
            CREATE TEMP TABLE "Direct Copy Rows" (
                "Key" integer PRIMARY KEY,
                "Label value" character varying(40) NOT NULL,
                "Amount" decimal(12,2) NOT NULL,
                "Optional Number" int4,
                "Numbers" int4[] NOT NULL,
                "Recorded At" timestamptz(3) NOT NULL
            ) ON COMMIT DROP;
            """);

    private static CopyRow MakeRow(int id, int? optionalNumber) => new()
    {
        Id = id,
        Label = $"quoted row {id}: '☃'",
        Amount = 1234.56m,
        OptionalNumber = optionalNumber,
        Numbers = [id, 0, -id],
        RecordedAt = new DateTime(2024, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc)
    };

    private sealed class CopyContext(DbContextOptions<CopyContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<CopyRow>(entity =>
            {
                entity.ToTable("Direct Copy Rows");
                entity.Property(row => row.Id).HasColumnName("Key").HasColumnType("int4").ValueGeneratedNever();
                entity.Property(row => row.Label).HasColumnName("Label value").HasColumnType("varchar(40)");
                entity.Property(row => row.Amount).HasColumnType("numeric(12,2)");
                entity.Property(row => row.OptionalNumber).HasColumnName("Optional Number").HasColumnType("integer");
                entity.Property(row => row.Numbers).HasColumnType("integer[]");
                entity.Property(row => row.RecordedAt).HasColumnName("Recorded At")
                    .HasColumnType("timestamp(3) with time zone");
            });
        }
    }

    private sealed class CopyRow
    {
        public int Id { get; init; }
        public string Label { get; init; } = "";
        public decimal Amount { get; init; }
        public int? OptionalNumber { get; init; }
        public int[] Numbers { get; init; } = [];
        public DateTime RecordedAt { get; init; }
    }
}
