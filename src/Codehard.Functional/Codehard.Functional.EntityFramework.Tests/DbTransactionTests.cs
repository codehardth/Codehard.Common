using System.Data;
using System.Data.Common;
using Codehard.Functional.EntityFramework.Monads;
using LanguageExt;
using LanguageExt.Common;
using LanguageExt.Traits;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Codehard.Functional.EntityFramework.Tests;

public sealed class DbTransactionTests : IAsyncLifetime
{
    private readonly TransactionProbe probe = new();
    private readonly Guid batch = Guid.NewGuid();
    private readonly SqliteConnection? sqlite;
    private readonly DbContextOptions<Store> options;
    private readonly Store db;

    public DbTransactionTests()
    {
        var builder = new DbContextOptionsBuilder<Store>();
        var connection = Environment.GetEnvironmentVariable("DB_TRANSACTION_TEST_CONNECTION");
        switch (Environment.GetEnvironmentVariable("DB_TRANSACTION_TEST_PROVIDER"))
        {
            case null:
                sqlite = new SqliteConnection("Data Source=:memory:");
                builder.UseSqlite(sqlite);
                break;
            case "PostgreSQL": builder.UseNpgsql(connection); break;
            case "SqlServer": builder.UseSqlServer(connection); break;
            default: throw new InvalidOperationException("Unknown DB_TRANSACTION_TEST_PROVIDER");
        }
        options = builder.AddInterceptors(probe).Options;
        db = new Store(options);
    }

    public async Task InitializeAsync()
    {
        if (sqlite is not null) await sqlite.OpenAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await db.DisposeAsync();
        if (sqlite is not null) await sqlite.DisposeAsync();
    }

    // Always verify persisted state independently of the writer's change tracker.
    private async Task<string[]> SavedLabels()
    {
        await using var reader = new Store(options);
        return await reader.Set<Item>().Where(x => x.Batch == batch)
            .OrderBy(x => x.Id).Select(x => x.Label).ToArrayAsync();
    }

    private Db<Store, int> Insert(string label) =>
        from added in Db<Store>.Add(new Item { Batch = batch, Label = label })
        from saved in Db<Store>.Save()
        select added.Entity.Id;

    private static Db<Store, Guid> CurrentId() =>
        Db<Store>.Asks(ctx => ctx.Database.CurrentTransaction!.TransactionId).As();

    [Fact]
    public async Task ComposedSavesCommitInOneDeferredTransaction()
    {
        var workflow =
            from before in CurrentId()
            from first in Insert("first")
            from second in Insert("second")
            from after in CurrentId()
            select (before, after, first, second);

        var io = workflow.InTransaction().Run(db);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Empty(await SavedLabels());

        var result = await io.RunAsync();

        Assert.Equal(result.before, result.after);
        Assert.True(result.first > 0 && result.second > result.first);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(new[] { "first", "second" }, await SavedLabels());
    }

    [Fact]
    public async Task ToEffCommitsBeforeNotificationAndPreservesNotificationFailure()
    {
        var failure = Error.New(7102, "Notification failed");
        int? notifiedId = null;
        Eff<Unit> Notify(int id)
        {
            Assert.Null(db.Database.CurrentTransaction);
            notifiedId = id;
            return Prelude.FailEff<Unit>(failure);
        }

        K<Db<Store>, int> insert = Insert("order").InTransaction();
        Eff<int> workflow =
            from id in insert.ToEff(db)
            from _ in Notify(id)
            select id;

        Assert.Null(notifiedId);
        Assert.Empty(await SavedLabels());
        var result = await workflow.RunAsync();

        Assert.True(notifiedId > 0);
        Assert.True(result.Match(_ => false, error => error == failure));
        Assert.Equal(new[] { "order" }, await SavedLabels());
    }

    [Fact]
    public async Task ToEffRollsBackDomainFailureAndSkipsTheNextEffect()
    {
        var rejected = Error.New(7103, "Rejected");
        var notified = false;
        var create =
            from id in Insert("rejected")
            from value in Db<Store>.Fail<int>(rejected)
            select value;
        Eff<int> workflow =
            from id in create.InTransaction().ToEff(db)
            from _ in Eff<bool>.LiftIO(IO.lift(() => notified = true))
            select id;

        var result = await workflow.RunAsync();

        Assert.True(result.Match(_ => false, error => error == rejected));
        Assert.False(notified);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(await SavedLabels());
    }

    [Fact]
    public async Task FailureRollsBackAllSavesBeforeOuterRecoveryAndPreservesDomainError()
    {
        var rejected = Error.New(7101, "Rejected");
        var workflow =
            from first in Insert("first")
            from second in Insert("second")
            from result in Db<Store>.Fail<int>(rejected)
            select result;
        var recovered = Db<Store>.Catch(workflow.InTransaction(),
            error => error == rejected,
            _ => Db<Store>.Asks(ctx => ctx.Database.CurrentTransaction is null ? -1 : -2));

        Assert.Equal(-1, await recovered.Run(db).RunAsync());
        Assert.Empty(await SavedLabels());
    }

    [Fact]
    public async Task UniqueConstraintFailureRollsBackAnEarlierSave()
    {
        var workflow =
            from first in Insert("duplicate")
            from second in Insert("duplicate")
            select second;

        await Assert.ThrowsAsync<DbUpdateException>(async () =>
            await workflow.InTransaction().Run(db).RunAsync());

        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(await SavedLabels());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterSaveRollsBackEvenIfLastOperationReturnsSuccess(bool asEffect)
    {
        using var source = new CancellationTokenSource();
        using var env = EnvIO.New(token: source.Token);
        var cancel = Db<Store>.LiftAsync((ctx, token) =>
        {
            Assert.Same(db, ctx);
            Assert.Equal(env.Token, token);
            source.Cancel();
            return Task.FromResult(42);
        });
        var workflow =
            from id in Insert("cancel")
            from result in cancel
            select result;

        var transaction = workflow.InTransaction();
        if (asEffect)
        {
            var result = await transaction.ToEff(db).RunAsync(env);
            Assert.True(result.IsFail);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await transaction.Run(db).RunAsync(env));
        }

        Assert.True(source.IsCancellationRequested);
        Assert.Equal(CancellationToken.None, probe.RollbackToken);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(await SavedLabels());
    }

    [Fact]
    public async Task CommitFailurePropagatesAndReleasesTheTransactionWithoutRetry()
    {
        probe.FailCommit = true;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Insert("commit").InTransaction().Run(db).RunAsync());

        Assert.Equal("Simulated commit failure", failure.Message);
        Assert.Equal(1, probe.FailedCommits);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(await SavedLabels());
    }

    [Fact]
    public async Task AmbientTransactionIsRejectedBeforeStartingTheWorkflow()
    {
        using var scope = new System.Transactions.TransactionScope(
            System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        var ran = false;
        var workflow = Db<Store>.Asks(_ => ran = true);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await workflow.InTransaction().Run(db).RunAsync());

        Assert.False(ran);
        Assert.Null(db.Database.CurrentTransaction);
    }

    [Fact]
    public async Task StaticTransactionUsesRequestedIsolationAndStartsFreshOnReplay()
    {
        var inspect = Db<Store>.Asks(ctx =>
        {
            var transaction = ctx.Database.CurrentTransaction!;
            return (transaction.TransactionId, transaction.GetDbTransaction().IsolationLevel);
        });
        var io = Db<Store>.Transaction(inspect, IsolationLevel.Serializable).Run(db);

        var first = await io.RunAsync();
        var second = await io.RunAsync();

        Assert.Equal(IsolationLevel.Serializable, first.IsolationLevel);
        Assert.Equal(IsolationLevel.Serializable, second.IsolationLevel);
        Assert.NotEqual(first.TransactionId, second.TransactionId);
        Assert.Null(db.Database.CurrentTransaction);
    }

    [Fact]
    public async Task TransactionDoesNotSavePendingChangesImplicitly()
    {
        var add = Db<Store>.Add(new Item { Batch = batch, Label = "pending" });
        var entry = await add.InTransaction().Run(db).RunAsync();

        Assert.Equal(EntityState.Added, entry.State);
        Assert.Empty(await SavedLabels());
    }

    [Fact]
    public async Task CallerOwnedTransactionRemainsUnderCallerControl()
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Insert("caller").Run(db).RunAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Insert("unexpected").InTransaction().Run(db).RunAsync());

        Assert.Same(transaction, db.Database.CurrentTransaction);
        await transaction.CommitAsync();
        Assert.Equal(new[] { "caller" }, await SavedLabels());
    }

    [Fact]
    public async Task NestedBoundaryFailsAndRollsBackTheOuterSave()
    {
        var workflow =
            from first in Insert("outer")
            from second in Insert("inner").InTransaction()
            select second;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await workflow.InTransaction().Run(db).RunAsync());

        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(await SavedLabels());
    }

    [Fact]
    public async Task RecoveryInsideTheBoundaryCommitsTheSuccessfulResult()
    {
        var recovered = Db<Store>.Fail<int>(Error.New("optional step")).As()
                        | Db<Store>.Pure(42).As();
        var workflow =
            from id in Insert("saved")
            from value in recovered
            select value;

        Assert.Equal(42, await workflow.InTransaction().Run(db).RunAsync());
        Assert.Equal(new[] { "saved" }, await SavedLabels());
    }

    private sealed class TransactionProbe : DbTransactionInterceptor
    {
        public CancellationToken? RollbackToken { get; private set; }
        public bool FailCommit { get; set; }
        public int FailedCommits { get; private set; }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            RollbackToken = cancellationToken;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (!FailCommit) return ValueTask.FromResult(result);
            FailedCommits++;
            throw new InvalidOperationException("Simulated commit failure");
        }
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var item = builder.Entity<Item>();
            item.Property(x => x.Label).HasMaxLength(80);
            item.HasIndex(x => new { x.Batch, x.Label }).IsUnique();
        }
    }

    private sealed class Item
    {
        public int Id { get; set; }
        public Guid Batch { get; init; }
        public required string Label { get; init; }
    }
}
