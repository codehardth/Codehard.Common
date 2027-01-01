using System.Data.Common;
using Codehard.Functional.EntityFramework.Monads;
using Codehard.Functional.EntityFramework.Tests.Entities;
using LanguageExt;
using LanguageExt.Common;
using LanguageExt.Traits;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Database = Codehard.Functional.EntityFramework.Monads.Db<Codehard.Functional.EntityFramework.Tests.TestDbContext>;
using static LanguageExt.Prelude;

namespace Codehard.Functional.EntityFramework.Tests;

public sealed class DbMonadRegressionTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly TokenProbe saveProbe = new();
    private TestDbContext db = null!;

    private TestDbContext OpenContext(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptors)
            .Options;
        return new TestDbContext(options, b => b.Entity<EntityA>().HasKey(x => x.Id));
    }

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        db = OpenContext(saveProbe);
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    [Theory]
    [InlineData(false, 5, 0)]
    [InlineData(true, 42, 1)]
    public async Task FallbackRunsOnlyOnFailure(bool fail, int expected, int calls)
    {
        var counter = 0;
        var left = fail ? Database.Fail<int>(Error.New("rejected")) : Database.Pure(5);
        var fallback = Database.Lift(liftIO(() => { counter++; return Task.FromResult(42); }));
        var result = await (left.As() | fallback).Run(db).RunAsync();
        Assert.Equal(expected, result);
        Assert.Equal(calls, counter);
    }

    [Fact]
    public async Task ApplySequencesQueriesOnTheSameContext()
    {
        await using var ctx = OpenContext(new DelayedReader());
        var count = from c in Database.Ask()
                    from n in liftIO(io => c.As.CountAsync(io.Token))
                    select n;
        var plus = Database.Map<int, Func<int, int>>(a => b => a + b, count);
        var result = await Database.Apply(plus, count).Run(ctx).RunAsync();
        Assert.Equal(0, result);
    }

    [Theory]
    [InlineData(false, 42, 1)]
    [InlineData(true, -1, 0)]
    public async Task MemoApplyOnlyForcesTheArgumentAfterSuccess(bool fail, int expected, int calls)
    {
        var evaluated = 0;
        var argument = memoK<Database, int>(() =>
        {
            evaluated++;
            return Database.Pure(41);
        });
        var function = fail
            ? Database.Fail<Func<int, int>>(Error.New("rejected"))
            : Database.Pure<Func<int, int>>(x => x + 1);

        var program = Database.Apply(function, argument).As() | Database.Pure(-1).As();
        Assert.Equal(0, evaluated);
        Assert.Equal(expected, await program.Run(db).RunAsync());
        Assert.Equal(calls, evaluated);
    }

    [Fact]
    public async Task RecurUsesTheSameContextForEveryStepWithoutGrowingTheStack()
    {
        var loop = Database.Recur<int, int>(0, n => Database.Asks(ctx =>
        {
            Assert.Same(db, ctx);
            return n < 10_000 ? Next.Loop<int, int>(n + 1) : Next.Done<int, int>(n);
        }));

        Assert.Equal(10_000, await loop.Run(db).RunAsync());
    }

    [Fact]
    public async Task LiftDbDefersEachRunAndUsesTheSuppliedContextAndRuntimeToken()
    {
        var tokens = new List<CancellationToken>();
        K<Db<TestDbContext>, int> operation = Database.LiftAsync((ctx, token) =>
        {
            Assert.Same(db, ctx);
            tokens.Add(token);
            return Task.FromResult(tokens.Count);
        });
        K<M, int> Lift<M>() where M : MonadIO<M> => Database.LiftDb<M, int>(operation, db);

        var io = Lift<IO>().As();
        var eff = Lift<Eff>().As();
        Assert.Empty(tokens);
        using var first = EnvIO.New();
        using var second = EnvIO.New();
        Assert.Equal(1, await io.RunAsync(first));
        Assert.Equal(2, await io.RunAsync(second));
        Assert.Equal(3, (await eff.RunAsync(second)).IfFail(-1));
        Assert.Equal(new[] { first.Token, second.Token, second.Token }, tokens);
    }

    [Fact]
    public async Task SaveForwardsTheRuntimeToken()
    {
        using var source = new CancellationTokenSource();
        using var io = EnvIO.New(token: source.Token);
        db.As.Add(new EntityA { Id = Guid.NewGuid() });
        await Database.Save().Run(db).RunAsync(io);
        Assert.True(io.Token.CanBeCanceled);
        Assert.Equal(io.Token, saveProbe.Observed);
    }

    [Fact]
    public async Task ReplayingAQueryObservesALaterInsert()
    {
        var count = Database.LiftAsync((ctx, ct) => ctx.As.CountAsync(ct)).Run(db);
        Assert.Equal(0, await count.RunAsync());
        db.As.Add(new EntityA { Id = Guid.NewGuid() });
        await db.SaveChangesAsync();
        Assert.Equal(1, await count.RunAsync());
    }

    [Fact]
    public async Task CancelDuringOperationStopsTheFollowingSave()
    {
        using var source = new CancellationTokenSource();
        using var env = EnvIO.New(token: source.Token);
        var operation = Database.LiftAsync<int>((ctx, token) =>
        {
            Assert.Equal(env.Token, token);
            source.Cancel();
            return Task.FromCanceled<int>(token);
        });
        var workflow = from value in operation
                       from saved in Database.Save()
                       select value;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await workflow.Run(db).RunAsync(env));
        Assert.False(saveProbe.Invoked);
    }

    [Fact]
    public async Task ValueTaskFactoryIsDeferredAndReceivesTheContextAndTokenOnEachRun()
    {
        using var source = new CancellationTokenSource();
        using var env = EnvIO.New(token: source.Token);
        var calls = 0;
        var io = Database.LiftValueTask((ctx, token) =>
        {
            Assert.Same(db, ctx);
            Assert.Equal(env.Token, token);
            return ValueTask.FromResult(++calls);
        }).Run(db);

        Assert.Equal(0, calls);
        Assert.Equal(1, await io.RunAsync(env));
        Assert.Equal(2, await io.RunAsync(env));
    }

    [Fact]
    public async Task MissingEntitySkipsSaveAndRecoversOnTheSameContext()
    {
        var workflow =
            from entity in Repository<TestDbContext, EntityA>.Get(Guid.NewGuid())
            from saved in Database.Save()
            select false;

        var recovered = Database.Catch(workflow, error => error.Code == (int)DbError.Code.NotFound,
            _ => Database.Asks(ctx => ReferenceEquals(ctx, db)));

        Assert.True(await recovered.Run(db).RunAsync());
        Assert.False(saveProbe.Invoked);
    }

    [Fact]
    public async Task UnmatchedErrorPropagatesToTheOuterHandler()
    {
        var rejected = Database.Fail<int>(Error.New("rejected"));
        var inner = Database.Catch(rejected, _ => false, _ => Database.Pure(1));
        var outer = Database.Catch(inner, e => e.Message == "rejected", _ => Database.Pure(2));
        Assert.Equal(2, await outer.Run(db).RunAsync());
    }

    [Fact]
    public async Task LocalOnlyChangesTheContextOfItsInnerComputation()
    {
        await using var other = OpenContext();
        var workflow =
            from inner in Database.Local(_ => other, Database.Ask())
            from outer in Database.Ask()
            select (inner, outer);

        var (innerContext, outerContext) = await workflow.Run(db).RunAsync();
        Assert.Same(other, innerContext);
        Assert.Same(db, outerContext);
    }

    [Fact]
    public async Task MapIOTransformsTheDeferredOperation()
    {
        var calls = 0;
        var operation = Database.LiftAsync((ctx, token) => Task.FromResult(++calls));
        var mapped = operation.MapIO(io => io.Map(n => n + 10)).Run(db);
        Assert.Equal(0, calls);
        Assert.Equal(11, await mapped.RunAsync());
        Assert.Equal(12, await mapped.RunAsync());
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(0)]
    [InlineData(5)]
    public async Task BindSatisfiesIdentityAndAssociativity(int value)
    {
        K<Db<TestDbContext>, int> F(int x) => Database.Asks(ctx => ReferenceEquals(ctx, db) ? x + 1 : 0);
        K<Db<TestDbContext>, int> G(int x) => Database.LiftAsync((_, _) => Task.FromResult(x * 2));
        var m = G(value);

        Assert.Equal(await F(value).Run(db).RunAsync(),
            await Database.Bind(Database.Pure(value), F).Run(db).RunAsync());
        Assert.Equal(await m.Run(db).RunAsync(),
            await Database.Bind(m, Database.Pure).Run(db).RunAsync());
        Assert.Equal(await Database.Bind(Database.Bind(m, F), G).Run(db).RunAsync(),
            await Database.Bind(m, x => Database.Bind(F(x), G)).Run(db).RunAsync());
    }

    private sealed class TokenProbe : SaveChangesInterceptor
    {
        public bool Invoked { get; private set; }
        public CancellationToken Observed { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Invoked = true;
            Observed = cancellationToken;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class DelayedReader : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            // Keep the first command in flight even with synchronous SQLite I/O.
            await Task.Delay(150, cancellationToken);
            return result;
        }
    }
}
