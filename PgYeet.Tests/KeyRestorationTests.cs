using Microsoft.EntityFrameworkCore;
using Xunit;

namespace PgYeet.Tests;

public sealed class KeyRestorationTests(PostgresFixture pg) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => pg.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private KeyRestorationDbContext NewContext() => new(pg.CreateOptions<KeyRestorationDbContext>());

    [Fact]
    public async Task Setter_failure_restores_nonzero_keys_and_preserves_the_callers_transaction()
    {
        await using var db = NewContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var before = new RestorableKeyRow { Value = "before" };
        await db.Set<RestorableKeyRow>().YeetAsync([before]);
        var rows = MakeRows();
        var failure = new InvalidOperationException("setter failed after storing the new key");
        int[] partialKeys = [];

        rows[1].AfterKeyAssigned = () =>
        {
            partialKeys = rows.Select(r => r.Id).ToArray();
            throw failure;
        };

        Assert.Same(failure,
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.Set<RestorableKeyRow>().YeetAsync(rows)));

        Assert.Collection(partialKeys, id => Assert.True(id > 0), id => Assert.True(id > 0), id => Assert.Equal(-33, id));
        Assert.Equal(new[] { -11, -22, -33 }, rows.Select(r => r.Id));
        Assert.Same(transaction, db.Database.CurrentTransaction);
        Assert.Equal("before", (await db.Set<RestorableKeyRow>().AsNoTracking().SingleAsync()).Value);
        var after = new RestorableKeyRow { Value = "after" };
        Assert.Equal(1, await db.Set<RestorableKeyRow>().YeetAsync([after]));
        await transaction.CommitAsync();

        await using var reader = NewContext();
        var stored = await reader.Set<RestorableKeyRow>().AsNoTracking().OrderBy(r => r.Id).ToArrayAsync();
        Assert.Equal(new[] { before.Id, after.Id }, stored.Select(r => r.Id));
        Assert.Equal(new[] { "before", "after" }, stored.Select(r => r.Value));
    }

    [Fact]
    public async Task Cancellation_during_write_back_restores_nonzero_keys_and_rolls_back_the_owned_transaction()
    {
        using var cts = new CancellationTokenSource();
        var rows = MakeRows();
        rows[0].AfterKeyAssigned = cts.Cancel;

        await using (var db = NewContext())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                db.Set<RestorableKeyRow>().YeetAsync(rows, ct: cts.Token));

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(new[] { -11, -22, -33 }, rows.Select(r => r.Id));

        await using var reader = NewContext();
        Assert.Empty(await reader.Set<RestorableKeyRow>().AsNoTracking().ToArrayAsync());
    }

    private static RestorableKeyRow[] MakeRows() =>
    [
        new() { Id = -11, Value = "first" },
        new() { Id = -22, Value = "second" },
        new() { Id = -33, Value = "third" }
    ];
}

public sealed class KeyRestorationDbContext(DbContextOptions<KeyRestorationDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<RestorableKeyRow>(e =>
        {
            e.ToTable("ordinal_rows");
            e.Property(r => r.Value).HasColumnName("__ord");
            e.Ignore(r => r.AfterKeyAssigned);
        });
    }
}

public sealed class RestorableKeyRow
{
    private int _id;

    public int Id
    {
        get => _id;
        set
        {
            _id = value;
            var callback = AfterKeyAssigned;
            AfterKeyAssigned = null;
            callback?.Invoke();
        }
    }

    public string Value { get; set; } = "";
    public Action? AfterKeyAssigned { get; set; }
}
