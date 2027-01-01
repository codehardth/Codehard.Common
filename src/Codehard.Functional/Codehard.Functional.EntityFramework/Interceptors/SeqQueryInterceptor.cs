using System.Linq.Expressions;
using Codehard.Functional.EntityFramework.Visitors;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Codehard.Functional.EntityFramework.Interceptors;

internal sealed class SeqQueryInterceptor : IQueryExpressionInterceptor
{
    internal static readonly SeqQueryInterceptor Instance = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        eventData.Context is { } context
            ? new SeqQueryVisitor(context.Model).Visit(queryExpression)
            : queryExpression;
}
