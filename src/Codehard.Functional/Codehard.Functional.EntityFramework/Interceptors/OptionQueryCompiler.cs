using System.Linq.Expressions;
using System.Reflection;
using LanguageExt;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;

namespace Codehard.Functional.EntityFramework.Interceptors;

// IQueryExpressionInterceptor and the translation preprocessor both run after EF
// extracts parameters. Decorate the provider compiler at its entry points so it
// still owns extraction, cache keys, compilation and execution.
#pragma warning disable EF1001, EF9100 // EF Core 10 has no public hook before parameter extraction.
internal sealed class OptionQueryCompiler(IQueryCompiler inner) : IQueryCompiler
{
    private static Expression Prepare(Expression query) => new MixedFallbackVisitor().Visit(query);

    public TResult Execute<TResult>(Expression query) => inner.Execute<TResult>(Prepare(query));

    public TResult ExecuteAsync<TResult>(Expression query, CancellationToken cancellationToken)
        => inner.ExecuteAsync<TResult>(Prepare(query), cancellationToken);

    public Func<QueryContext, TResult> CreateCompiledQuery<TResult>(Expression query)
        => inner.CreateCompiledQuery<TResult>(Prepare(query));

    public Func<QueryContext, TResult> CreateCompiledAsyncQuery<TResult>(Expression query)
        => inner.CreateCompiledAsyncQuery<TResult>(Prepare(query));

    public Expression<Func<QueryContext, TResult>> PrecompileQuery<TResult>(Expression query, bool async)
        => inner.PrecompileQuery<TResult>(Prepare(query), async);
}
#pragma warning restore EF1001, EF9100

internal sealed class MixedFallbackVisitor : ExpressionVisitor
{
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var call = (MethodCallExpression)base.VisitMethodCall(node);
        if (call.Object is not { } option || !option.Type.IsGenericType ||
            option.Type.GetGenericTypeDefinition() != typeof(Option<>) ||
            call.Method.Name is not (nameof(Option<int>.IfNone) or nameof(Option<int>.Match)) ||
            call.Arguments.Count == 0 || call.Arguments[^1] is not LambdaExpression { Parameters.Count: 0 } fallback ||
            fallback.ReturnType != call.Type || !ParameterFinder.Contains(fallback.Body))
            return call;

        var body = new DeferCallbacks(option).Visit(fallback.Body)!;
        if (body == fallback.Body) return call;
        var arguments = call.Arguments.ToArray();
        arguments[^1] = Expression.Lambda(fallback.Type, body);
        return call.Update(option, arguments);
    }

    // In () => next() + x.Id, EF would extract next() as a scalar. Pass it as
    // a factory instead. The Option argument keeps the call row-dependent until
    // OptionExpressionVisitor removes it, without selecting the entity.
    private static T Deferred<T, TSource>(Func<T> factory, Option<TSource> source) => factory();

    private sealed class DeferCallbacks(Expression option) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
        {
            if (node is InvocationExpression or MethodCallExpression or MemberExpression { Member: PropertyInfo } &&
                node.Type != typeof(void) && !ParameterFinder.Contains(node))
                return Expression.Call(typeof(MixedFallbackVisitor), nameof(Deferred),
                    new[] { node.Type, option.Type.GetGenericArguments()[0] }, Expression.Lambda(node), option);
            return base.Visit(node);
        }
    }

    private sealed class ParameterFinder : ExpressionVisitor
    {
        private bool found;

        public static bool Contains(Expression expression)
        {
            var finder = new ParameterFinder();
            finder.Visit(expression);
            return finder.found;
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is ParameterExpression or QueryParameterExpression) found = true;
            return found ? node : base.Visit(node);
        }
    }
}
