using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using NpgsqlTypes;
using Xunit;

namespace PgYeet.Tests;

public sealed class ProviderMappingTests(ProviderMappingFixture fixture)
    : IClassFixture<ProviderMappingFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clr_xmin_is_generated_without_hydrating_the_version(bool returnGeneratedKeys)
    {
        var row = new ClrXminRow { Content = "clr xmin", UnsignedValue = 42 };

        await using (var writer = fixture.NewContext())
        {
            Assert.Equal(1, await writer.Set<ClrXminRow>().YeetAsync([row], returnGeneratedKeys));
            Assert.Equal(0u, row.Version);
            Assert.Equal(42u, row.UnsignedValue);
            Assert.Empty(writer.ChangeTracker.Entries());
        }

        await using var reader = fixture.NewContext();
        var stored = await reader.Set<ClrXminRow>().AsNoTracking().SingleAsync();
        AssertKey(row.Id, stored.Id, returnGeneratedKeys);
        Assert.Equal(row.Content, stored.Content);
        Assert.True(stored.Version > 0);
        Assert.Equal(42u, stored.UnsignedValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shadow_xmin_is_generated_without_hydrating_the_version(bool returnGeneratedKeys)
    {
        var row = new ShadowXminRow { Content = "shadow xmin" };

        await using (var writer = fixture.NewContext())
        {
            Assert.Equal(1, await writer.Set<ShadowXminRow>().YeetAsync([row], returnGeneratedKeys));
            Assert.Equal(0u, writer.Entry(row).Property<uint>("Version").CurrentValue);
            Assert.Empty(writer.ChangeTracker.Entries());
        }

        await using var reader = fixture.NewContext();

        var stored = await reader.Set<ShadowXminRow>().AsNoTracking()
            .Select(r => new { r.Id, r.Content, Version = EF.Property<uint>(r, "Version") })
            .SingleAsync();

        AssertKey(row.Id, stored.Id, returnGeneratedKeys);
        Assert.Equal(row.Content, stored.Content);
        Assert.True(stored.Version > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Npgsql_generated_search_vector_is_computed_without_hydration(bool returnGeneratedKeys)
    {
        var clientVector = NpgsqlTsVector.Empty;
        var row = new GeneratedSearchRow { Content = "alpha beta", Search = clientVector };

        await using (var writer = fixture.NewContext())
        {
            Assert.Equal(1, await writer.Set<GeneratedSearchRow>().YeetAsync([row], returnGeneratedKeys));
            Assert.Same(clientVector, row.Search);
            Assert.Empty(writer.ChangeTracker.Entries());
        }

        await using var reader = fixture.NewContext();
        var stored = await reader.Set<GeneratedSearchRow>().AsNoTracking().SingleAsync();
        AssertKey(row.Id, stored.Id, returnGeneratedKeys);
        Assert.Equal(row.Content, stored.Content);
        Assert.Equal("'alpha':1 'beta':2", stored.Search?.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_computed_columns_are_computed_without_hydration(bool returnGeneratedKeys)
    {
        var clientVector = NpgsqlTsVector.Empty;

        var row = new ExplicitComputedRow
        {
            Content = "alpha beta",
            Search = clientVector,
            Derived = "client value"
        };

        await using (var writer = fixture.NewContext())
        {
            Assert.Equal(1, await writer.Set<ExplicitComputedRow>().YeetAsync([row], returnGeneratedKeys));
            Assert.Same(clientVector, row.Search);
            Assert.Equal("client value", row.Derived);
            Assert.Empty(writer.ChangeTracker.Entries());
        }

        await using var reader = fixture.NewContext();
        var stored = await reader.Set<ExplicitComputedRow>().AsNoTracking().SingleAsync();
        AssertKey(row.Id, stored.Id, returnGeneratedKeys);
        Assert.Equal(row.Content, stored.Content);
        Assert.Equal("'alpha':1 'beta':2", stored.Search?.ToString());
        Assert.Equal("alpha beta!", stored.Derived);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clr_defaults_and_nullable_strings_are_copied_instead_of_server_defaults(bool returnGeneratedKeys)
    {
        var rows = new[]
        {
            new DefaultValueRow(),
            new DefaultValueRow { Quantity = 23, Enabled = true, Label = "client label", Note = "text ☃" }
        };

        await using (var writer = fixture.NewContext())
        {
            Assert.Equal(2, await writer.Set<DefaultValueRow>().YeetAsync(rows, returnGeneratedKeys));
            Assert.Equal(0, rows[0].Quantity);
            Assert.False(rows[0].Enabled);
            Assert.Null(rows[0].Label);
            Assert.Null(rows[0].Note);
            Assert.Empty(writer.ChangeTracker.Entries());
        }

        await using var reader = fixture.NewContext();
        var stored = await reader.Set<DefaultValueRow>().AsNoTracking().OrderBy(r => r.Id).ToArrayAsync();
        Assert.Equal(rows.Length, stored.Length);

        for (var i = 0; i < rows.Length; i++)
        {
            AssertKey(rows[i].Id, stored[i].Id, returnGeneratedKeys);
            Assert.Equal(rows[i].Quantity, stored[i].Quantity);
            Assert.Equal(rows[i].Enabled, stored[i].Enabled);
            Assert.Equal(rows[i].Label, stored[i].Label);
            Assert.Equal(rows[i].Note, stored[i].Note);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Composed_converters_write_the_final_integer_provider_values(bool returnGeneratedKeys)
    {
        var rows = new[]
        {
            new ConvertedRow { Flag = new(true), State = new(MappingState.Active), DirectFlag = new(true), PlainFlag = true },
            new ConvertedRow
                { Flag = new(false), State = new(MappingState.Inactive), DirectFlag = new(false), PlainFlag = false }
        };

        await using (var writer = fixture.NewContext())
        {
            Assert.Equal(2, await writer.Set<ConvertedRow>().YeetAsync(rows, returnGeneratedKeys));
            Assert.Empty(writer.ChangeTracker.Entries());
        }

        await using var reader = fixture.NewContext();
        var stored = await reader.Set<ConvertedRow>().AsNoTracking().OrderBy(r => r.Id).ToArrayAsync();
        Assert.Equal(rows.Length, stored.Length);

        for (var i = 0; i < rows.Length; i++)
        {
            AssertKey(rows[i].Id, stored[i].Id, returnGeneratedKeys);
            Assert.Equal(rows[i].Flag, stored[i].Flag);
            Assert.Equal(rows[i].State, stored[i].State);
            Assert.Equal(rows[i].DirectFlag, stored[i].DirectFlag);
            Assert.Equal(rows[i].PlainFlag, stored[i].PlainFlag);
        }

        Assert.Equal(new[] { 1, 0 }, await reader.Database.SqlQueryRaw<int>(
            "SELECT \"Flag\" AS \"Value\" FROM provider_mapping_converted ORDER BY \"Id\"").ToArrayAsync());

        Assert.Equal(new[] { 7, 12 }, await reader.Database.SqlQueryRaw<int>(
            "SELECT \"State\" AS \"Value\" FROM provider_mapping_converted ORDER BY \"Id\"").ToArrayAsync());
    }

    private static void AssertKey(int supplied, int stored, bool returnGeneratedKeys)
    {
        Assert.True(stored > 0);
        Assert.Equal(returnGeneratedKeys ? stored : 0, supplied);
    }
}

/// <summary>Reuses the PostgreSQL fixture and creates this isolated model's tables once per class.</summary>
public sealed class ProviderMappingFixture : IAsyncLifetime
{
    private readonly PostgresFixture _postgres = new();
    private DbContextOptions<ProviderMappingDbContext> _options = null!;

    public async Task InitializeAsync()
    {
        await _postgres.InitializeAsync();
        _options = _postgres.CreateOptions<ProviderMappingDbContext>();
        await using var db = NewContext();
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }

    public ProviderMappingDbContext NewContext() => new(_options);

    public async Task ResetAsync()
    {
        await using var db = NewContext();

        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE provider_mapping_clr_xmin, provider_mapping_shadow_xmin, " +
            "provider_mapping_generated_search, provider_mapping_explicit_computed, " +
            "provider_mapping_defaults, provider_mapping_converted RESTART IDENTITY;");
    }

    public Task DisposeAsync() => _postgres.DisposeAsync();
}

public sealed class ProviderMappingDbContext(DbContextOptions<ProviderMappingDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ClrXminRow>(e =>
        {
            e.ToTable("provider_mapping_clr_xmin");
            e.Property(r => r.Version).IsRowVersion();
            e.Property(r => r.UnsignedValue).HasColumnType("oid");
        });

        b.Entity<ShadowXminRow>(e =>
        {
            e.ToTable("provider_mapping_shadow_xmin");
            e.Property<uint>("Version").IsRowVersion();
        });

        b.Entity<GeneratedSearchRow>(e =>
        {
            e.ToTable("provider_mapping_generated_search");
            e.HasGeneratedTsVectorColumn(r => r.Search!, "simple", r => r.Content);
        });

        b.Entity<ExplicitComputedRow>(e =>
        {
            e.ToTable("provider_mapping_explicit_computed");
            e.Property(r => r.Search).HasComputedColumnSql("to_tsvector('simple', \"Content\")", stored: true);
            e.Property(r => r.Derived).HasComputedColumnSql("\"Content\" || '!'", stored: true);
        });

        b.Entity<DefaultValueRow>(e =>
        {
            e.ToTable("provider_mapping_defaults");
            e.Property(r => r.Quantity).HasDefaultValue(7);
            e.Property(r => r.Enabled).HasDefaultValue(true);
            e.Property(r => r.Label).HasDefaultValue("db default");
        });

        b.Entity<ConvertedRow>(e =>
        {
            e.ToTable("provider_mapping_converted");
            e.Property(r => r.Flag).HasConversion(v => v.Value, v => new MappingFlag(v)).HasColumnType("integer");
            e.Property(r => r.State).HasConversion(v => v.Value, v => new MappingStateValue(v)).HasColumnType("integer");
            e.Property(r => r.DirectFlag).HasConversion(v => v.Value ? 1 : 0, v => new MappingFlag(v != 0));
            e.Property(r => r.PlainFlag).HasColumnType("integer");
        });
    }
}

public sealed class ClrXminRow
{
    public int Id { get; set; }
    public string Content { get; set; } = "";
    public uint Version { get; set; }
    public uint UnsignedValue { get; set; }
}

public sealed class ShadowXminRow
{
    public int Id { get; set; }
    public string Content { get; set; } = "";
}

public sealed class GeneratedSearchRow
{
    public int Id { get; set; }
    public string Content { get; set; } = "";
    public NpgsqlTsVector? Search { get; set; }
}

public sealed class ExplicitComputedRow
{
    public int Id { get; set; }
    public string Content { get; set; } = "";
    public NpgsqlTsVector? Search { get; set; }
    public string? Derived { get; set; }
}

public sealed class DefaultValueRow
{
    public int Id { get; set; }
    public int Quantity { get; set; }
    public bool Enabled { get; set; }
    public string? Label { get; set; }
    public string? Note { get; set; }
}

public readonly record struct MappingFlag(bool Value);

public enum MappingState { Active = 7, Inactive = 12 }

public readonly record struct MappingStateValue(MappingState Value);

public sealed class ConvertedRow
{
    public int Id { get; set; }
    public MappingFlag Flag { get; set; }
    public MappingStateValue State { get; set; }
    public MappingFlag DirectFlag { get; set; }
    public bool PlainFlag { get; set; }
}
