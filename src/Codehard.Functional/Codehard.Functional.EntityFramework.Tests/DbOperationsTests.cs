using System.Data.Common;
using Codehard.Functional.EntityFramework.Monads;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Codehard.Functional.EntityFramework.Tests;

public sealed class DbOperationsTests
{
    [Fact]
    public async Task AddIsDeferredAndRequiresAnExplicitSave()
    {
        await using var db = new Store();
        await db.Initialize();
        var order = new Order { Description = "Draft" };
        var add = Db<Store>.Add(order).Run(db);

        Assert.Empty(db.ChangeTracker.Entries());
        using var env = EnvIO.New();
        var entry = await add.RunAsync(env);

        Assert.Same(order, entry.Entity);
        Assert.Equal(EntityState.Added, entry.State);
        Assert.True(env.Token.CanBeCanceled);
        Assert.Equal(env.Token, db.AddToken);
        Assert.False(await db.Set<Order>().AnyAsync());

        await Db<Store>.Save().Run(db).RunAsync();
        Assert.Equal(EntityState.Unchanged, entry.State);
        Assert.Equal("Draft", (await db.Set<Order>().AsNoTracking().SingleAsync()).Description);
    }

    [Fact]
    public async Task AddSaveAndFindComposeWithAGeneratedKey()
    {
        await using var db = new Store();
        await db.Initialize();
        var order = new Order { Description = "Draft" };
        var workflow =
            from added in Db<Store>.Add(order)
            from _ in Db<Store>.Save()
            from found in Db<Store>.Find<Order>(added.Entity.Id)
            select found;

        var result = await workflow.Run(db).RunAsync();

        Assert.True(order.Id > 0);
        Assert.Same(order, result.IfNone(() => throw new Exception("Expected a tracked order")));
        Assert.DoesNotContain(db.Reads.Commands,
            command => command.Sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FindReplaysWithTheCurrentTokenAndReturnsNoneOnlyForAMissingRow()
    {
        await using var db = new Store();
        await db.Initialize();
        var lookup = Db<Store>.Find<Order>(41).Run(db);
        Assert.Empty(db.Reads.Commands);

        using var first = EnvIO.New();
        Assert.True((await lookup.RunAsync(first)).IsNone);
        Assert.Equal(first.Token, Assert.Single(db.Reads.Commands).Token);

        db.Add(new Order { Id = 41, Description = "Saved" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.Reads.Commands.Clear();

        using var second = EnvIO.New();
        Assert.NotEqual(first.Token, second.Token);
        var result = await lookup.RunAsync(second);
        Assert.Equal("Saved", result.IfNone(() => throw new Exception("Expected an order")).Description);
        Assert.Equal(second.Token, Assert.Single(db.Reads.Commands).Token);
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await Db<Store>.Find<Order>("wrong key type").Run(db).RunAsync());
    }

    [Fact]
    public async Task FindSnapshotsCompositeKeysInModelOrder()
    {
        await using var db = new Store();
        await db.Initialize();
        db.Add(new Line(7, 2));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        object?[] keys = [7, 2];
        var lookup = Db<Store>.Find<Line>(keys);
        keys[1] = 3;

        Assert.True((await lookup.Run(db).RunAsync()).IsSome);
        Assert.True((await Db<Store>.Find<Line>(2, 7).Run(db).RunAsync()).IsNone);
    }

    [Fact]
    public async Task QueryComposesInSqlAndExecutesAgainForEachRun()
    {
        await using var db = new Store();
        await db.Initialize();
        var query = Db<Store>.Query<Order>().Where(o => o.Description == "Draft");
        var ids = query.Select(o => o.Id).ToListDb().Run(db);
        Assert.Empty(db.Reads.Commands);
        Assert.Empty(await ids.RunAsync());

        db.AddRange(new Order { Id = 1, Description = "Draft" }, new Order { Id = 2, Description = "Paid" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.Reads.Commands.Clear();

        using var env = EnvIO.New();
        Assert.Equal(1, Assert.Single(await ids.RunAsync(env)));
        var command = Assert.Single(db.Reads.Commands);
        Assert.Equal(env.Token, command.Token);
        Assert.Contains("WHERE", command.Sql);
        Assert.Empty(db.ChangeTracker.Entries());
        var orders = await query.ToListDb().Run(db).RunAsync();
        Assert.Equal(1, Assert.Single(orders).Id);
    }

    [Fact]
    public async Task CancellationDuringQueryStopsTheFollowingSave()
    {
        await using var db = new Store();
        await db.Initialize();
        using var source = new CancellationTokenSource();
        using var env = EnvIO.New(token: source.Token);
        db.Reads.OnRead = source.Cancel;
        var order = new Order { Description = "Draft" };
        db.Add(order);
        var workflow =
            from rows in Db<Store>.Query<Order>().ToListDb()
            from _ in Db<Store>.Save()
            select rows;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await workflow.Run(db).RunAsync(env));

        Assert.True(Assert.Single(db.Reads.Commands).Token.IsCancellationRequested);
        Assert.Equal(EntityState.Added, db.Entry(order).State);
    }

    [Fact]
    public async Task QueryUsesTheContextSuppliedAtExecution()
    {
        var workflow = Db<Store>.Query<Order>().Where(o => o.Id > 0).ToListDb();
        await using (var first = new Store())
        {
            await first.Initialize();
            first.Add(new Order { Description = "First" });
            await first.SaveChangesAsync();
            Assert.Single(await workflow.Run(first).RunAsync());
        }

        await using var second = new Store();
        await second.Initialize();
        Assert.Empty(await workflow.Run(second).RunAsync());
    }

    private sealed class Order
    {
        public int Id { get; set; }
        public required string Description { get; init; }
    }

    private sealed record Line(int OrderId, int Number);

    private sealed class Store : Microsoft.EntityFrameworkCore.DbContext
    {
        public ReadProbe Reads { get; } = new();
        public CancellationToken? AddToken { get; private set; }

        public async Task Initialize()
        {
            await Database.OpenConnectionAsync();
            await Database.EnsureCreatedAsync();
            Reads.Commands.Clear();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite("Data Source=:memory:").AddInterceptors(Reads);

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Order>();
            model.Entity<Line>().HasKey(line => new { line.OrderId, line.Number });
        }

        public override ValueTask<EntityEntry<TEntity>> AddAsync<TEntity>(
            TEntity entity, CancellationToken cancellationToken = default)
        {
            AddToken = cancellationToken;
            return base.AddAsync(entity, cancellationToken);
        }
    }

    private sealed class ReadProbe : DbCommandInterceptor
    {
        public List<(string Sql, CancellationToken Token)> Commands { get; } = [];
        public Action? OnRead { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, cancellationToken));
            OnRead?.Invoke();
            return ValueTask.FromResult(result);
        }
    }
}
