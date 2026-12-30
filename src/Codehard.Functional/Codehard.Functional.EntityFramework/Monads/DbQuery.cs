using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Monads;

/// <summary>An EF query built against the current context each time the workflow runs.</summary>
/// <remarks>Use ToListDb to materialize inside the workflow. EF's tracking and query filters apply.</remarks>
public sealed class DbQuery<TContext, T> where TContext : DbContext
{
    private readonly Func<TContext, IQueryable<T>> build;

    internal DbQuery(Func<TContext, IQueryable<T>> build) => this.build = build;

    /// <summary>Apply a predicate through the EF query provider.</summary>
    public DbQuery<TContext, T> Where(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new(ctx => build(ctx).Where(predicate));
    }

    /// <summary>Project the query before materialization.</summary>
    public DbQuery<TContext, TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new(ctx => build(ctx).Select(selector));
    }

    /// <summary>Return a workflow that executes the query asynchronously with the current IO token.</summary>
    public Db<TContext, List<T>> ToListDb() =>
        Db<TContext>.LiftAsync((ctx, token) => build(ctx).ToListAsync(token));
}
