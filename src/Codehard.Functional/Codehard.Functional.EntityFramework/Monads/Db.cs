using System.Transactions;
using LanguageExt;
using LanguageExt.Common;
using LanguageExt.Traits;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using IsolationLevel = System.Data.IsolationLevel;
using static LanguageExt.Prelude;

namespace Codehard.Functional.EntityFramework.Monads;

/// <summary>A deferred database computation requiring a specific EF Core context.</summary>
/// <remarks>
/// The caller owns the context. Use InTransaction to group explicit saves atomically.
/// Rolling back the database does not restore the change tracker. Discard a failed unit of work.
/// </remarks>
public sealed record Db<TContext, A>(ReaderT<TContext, IO, A> RunDb) : K<Db<TContext>, A>
    where TContext : DbContext
{
    /// <summary>Project the result of a successful computation.</summary>
    public Db<TContext, B> Select<B>(Func<A, B> map) =>
        Db<TContext>.Map(map, this).As();

    /// <summary>Sequence the next operation after a successful result.</summary>
    public Db<TContext, C> SelectMany<B, C>(
        Func<A, K<Db<TContext>, B>> bind, Func<A, B, C> project) =>
        this.Kind().SelectMany(bind, project).As();

    /// <summary>Sequence the next operation after a successful result.</summary>
    public Db<TContext, C> SelectMany<B, C>(Func<A, K<IO, B>> bind, Func<A, B, C> project) =>
        SelectMany(a => Db<TContext>.Lift(bind(a).As()), project);

    /// <summary>Use the right side to handle a failure of the left side.</summary>
    public static Db<TContext, A> operator |(Db<TContext, A> ma, Db<TContext, A> mb) =>
        ma.Catch(mb).As();

    /// <summary>Use the right side to handle a failure of the left side.</summary>
    public static Db<TContext, A> operator |(Db<TContext, A> ma, CatchM<Error, Db<TContext>, A> mb) =>
        ma.Catch(mb).As();

    /// <summary>Use the right side to handle a failure of the left side.</summary>
    public static Db<TContext, A> operator |(Db<TContext, A> ma, Pure<A> mb) =>
        ma.Catch(mb).As();

    /// <summary>Use the right side to handle a failure of the left side.</summary>
    public static Db<TContext, A> operator |(Db<TContext, A> ma, Error mb) =>
        ma.Catch(mb).As();
}

/// <summary>Sequential operations on a caller-supplied context.</summary>
public abstract class Db<TContext> :
    MonadUnliftIO<Db<TContext>>, Readable<Db<TContext>, TContext>, Fallible<Db<TContext>>
    where TContext : DbContext
{
    /// <summary>Transform a successful result.</summary>
    public static K<Db<TContext>, B> Map<A, B>(Func<A, B> map, K<Db<TContext>, A> db) =>
        new Db<TContext, B>(db.As().RunDb.Map(map));

    /// <summary>Return a value without touching the database.</summary>
    public static K<Db<TContext>, A> Pure<A>(A value) =>
        new Db<TContext, A>(ReaderT<TContext, IO, A>.Pure(value));

    /// <summary>Run the function computation first, then the argument on the same context.</summary>
    public static K<Db<TContext>, B> Apply<A, B>(
        K<Db<TContext>, Func<A, B>> function, K<Db<TContext>, A> db) =>
        Bind(function, f => Map(f, db));

    /// <summary>Force the deferred argument only after the function succeeds.</summary>
    public static K<Db<TContext>, B> Apply<A, B>(
        K<Db<TContext>, Func<A, B>> function, Memo<Db<TContext>, A> db) =>
        Bind(function, f => Map(f, db.Value));

    /// <summary>Run a stack-safe loop on the same context using the IO interpreter.</summary>
    public static K<Db<TContext>, B> Recur<A, B>(
        A initial, Func<A, K<Db<TContext>, Next<A, B>>> step) =>
        new Db<TContext, B>(new(ctx => Monad.recur<IO, A, B>(initial, a => step(a).Run(ctx))));

    /// <summary>Sequence computations using the same context, stopping at the first failure.</summary>
    public static K<Db<TContext>, B> Bind<A, B>(
        K<Db<TContext>, A> db, Func<A, K<Db<TContext>, B>> bind) =>
        new Db<TContext, B>(db.As().RunDb.Bind(a => bind(a).As().RunDb));

    /// <summary>Read from the context when the IO executes.</summary>
    public static K<Db<TContext>, A> Asks<A>(Func<TContext, A> f) =>
        new Db<TContext, A>(new(ctx => IO.lift(() => f(ctx))));

    /// <summary>Use a different context only for the supplied computation.</summary>
    public static K<Db<TContext>, A> Local<A>(Func<TContext, TContext> f, K<Db<TContext>, A> db) =>
        Bind(Asks(f), ctx => Lift(db.Run(ctx)));

    /// <summary>Embed an IO operation into the database workflow.</summary>
    public static K<Db<TContext>, A> LiftIO<A>(IO<A> io) => Lift(io);

    /// <summary>Capture the current context in a deferred IO operation.</summary>
    public static K<Db<TContext>, IO<A>> ToIO<A>(K<Db<TContext>, A> db) =>
        Asks(ctx => db.Run(ctx));

    /// <summary>Transform the IO operation while preserving its context.</summary>
    public static K<Db<TContext>, B> MapIO<A, B>(K<Db<TContext>, A> db, Func<IO<A>, IO<B>> map) =>
        Bind(ToIO(db), io => Lift(map(io)));

    /// <summary>Embed an IO operation into a concrete database computation.</summary>
    public static Db<TContext, A> Lift<A>(IO<A> io) =>
        new(ReaderT<TContext, IO, A>.LiftIO(io));

    /// <summary>Supply the context and lift the deferred workflow into a monad that supports IO.</summary>
    /// <remarks>The caller owns the context and must keep it alive through execution.</remarks>
    public static K<M, A> LiftDb<M, A>(K<Db<TContext>, A> workflow, TContext context)
        where M : MonadIO<M>
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(context);
        return M.LiftIO(workflow.Run(context));
    }

    /// <summary>Read the current context.</summary>
    public static Db<TContext, TContext> Ask() => Asks(ctx => ctx).As();

    /// <summary>Create a fresh Task on every execution using the current context and IO token.</summary>
    public static Db<TContext, A> LiftAsync<A>(Func<TContext, CancellationToken, Task<A>> operation) =>
        new(new(ctx => liftIO(io => operation(ctx, io.Token))));

    /// <summary>Create and consume a fresh ValueTask once per execution.</summary>
    public static Db<TContext, A> LiftValueTask<A>(Func<TContext, CancellationToken, ValueTask<A>> operation) =>
        new(new(ctx => IO.liftVAsync(io => operation(ctx, io.Token))));

    /// <summary>Track the supplied entity with AddAsync when the workflow runs.</summary>
    /// <remarks>Call Save explicitly to persist changes. Replaying this operation reuses the same entity instance.</remarks>
    public static Db<TContext, EntityEntry<TEntity>> Add<TEntity>(TEntity entity) where TEntity : class =>
        LiftValueTask((ctx, token) => ctx.AddAsync(entity, token));

    /// <summary>Find a tracked or persisted entity by primary key, returning None when it is missing.</summary>
    /// <remarks>Supply composite keys in EF model order. Invalid keys and database errors propagate.</remarks>
    public static Db<TContext, Option<TEntity>> Find<TEntity>(params object?[]? keyValues) where TEntity : class
    {
        // Keep the caller's key array from changing the lookup before execution.
        var keys = keyValues?.ToArray();
        return LiftValueTask((ctx, token) => ctx.FindAsync<TEntity>(keys, token))
            .Select(entity => Optional(entity));
    }

    /// <summary>Build a deferred EF query over the entity set of the context supplied at execution.</summary>
    public static DbQuery<TContext, TEntity> Query<TEntity>() where TEntity : class =>
        new(ctx => ctx.Set<TEntity>());

    /// <summary>Save all pending changes on this context, including any tracked before the workflow.</summary>
    public static Db<TContext, Unit> Save() =>
        LiftAsync((ctx, token) => ctx.SaveChangesAsync(token)).Select(_ => unit);

    /// <summary>Run a composed workflow in a new relational transaction, without an implicit Save.</summary>
    /// <remarks>
    /// Apply once around the outer workflow. An active transaction is rejected before running the body.
    /// A recovered failure is a success, so place recovery outside this boundary to roll back first.
    /// </remarks>
    public static Db<TContext, A> Transaction<A>(
        K<Db<TContext>, A> workflow, IsolationLevel? isolationLevel = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return new(new(ctx => IO.liftVAsync<A>(env => Execute(ctx, env))));

        async ValueTask<A> Execute(TContext ctx, EnvIO env)
        {
            var token = env.Token;
            token.ThrowIfCancellationRequested();
            var database = ctx.Database;
            if (!database.IsRelational())
                throw new NotSupportedException("Db transactions require a relational EF Core provider.");

            if (database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null ||
                database.GetEnlistedTransaction() is not null)
                throw new InvalidOperationException(
                    "A transaction is already active. Wrap the outer workflow once or use the caller's transaction.");

            await using var transaction = isolationLevel is { } level
                ? await database.BeginTransactionAsync(level, token)
                : await database.BeginTransactionAsync(token);

            A result;
            try
            {
                result = await workflow.Run(ctx).RunAsync(env);
                token.ThrowIfCancellationRequested();
            }
            catch (Exception failure)
            {
                // A cancelled request must not cancel cleanup.
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackFailure)
                {
                    throw new AggregateException("The workflow and its rollback both failed.", failure, rollbackFailure);
                }
                throw;
            }

            // A commit error can leave the outcome unknown. Never replay the workflow here.
            await transaction.CommitAsync(token);
            return result;
        }
    }

    /// <summary>Stop the workflow with an error.</summary>
    public static K<Db<TContext>, A> Fail<A>(Error error) => Lift(IO.fail<A>(error));

    /// <summary>Recover matching errors using the same context and its existing tracked state.</summary>
    public static K<Db<TContext>, A> Catch<A>(
        K<Db<TContext>, A> db, Func<Error, bool> predicate, Func<Error, K<Db<TContext>, A>> handler) =>
        // In beta-78 nested IO catches can select the inner handler for an unmatched error.
        // Check the predicate here and rethrow through IO so the enclosing handler sees it.
        new Db<TContext, A>(new(ctx => db.Run(ctx).Catch(
            _ => true,
            error => predicate(error) ? handler(error).Run(ctx) : IO.fail<A>(error))));
}

/// <summary>Conversions and execution for typed database workflows.</summary>
public static class DbExtensions
{
    /// <summary>Recover the concrete computation from its higher-kinded representation.</summary>
    public static Db<TContext, A> As<TContext, A>(this K<Db<TContext>, A> db)
        where TContext : DbContext => (Db<TContext, A>)db;

    /// <summary>Wrap this workflow in a transaction owned by the outermost operation.</summary>
    /// <remarks>Use explicit Save calls. An existing transaction is rejected. Rollback does not reset tracked entities.</remarks>
    public static Db<TContext, A> InTransaction<TContext, A>(
        this K<Db<TContext>, A> workflow, IsolationLevel? isolationLevel = null)
        where TContext : DbContext => Db<TContext>.Transaction(workflow, isolationLevel);

    /// <summary>Supply the context. The returned IO runs when Run or RunAsync is called.</summary>
    public static IO<A> Run<TContext, A>(this K<Db<TContext>, A> db, TContext context)
        where TContext : DbContext => db.As().RunDb.Run(context).As();

    /// <summary>Lift the workflow into a deferred Eff using the caller's context.</summary>
    /// <remarks>Apply InTransaction before ToEff to commit before the next effect runs.</remarks>
    public static Eff<A> ToEff<TContext, A>(this K<Db<TContext>, A> workflow, TContext context)
        where TContext : DbContext => Db<TContext>.LiftDb<Eff, A>(workflow, context).As();
}
