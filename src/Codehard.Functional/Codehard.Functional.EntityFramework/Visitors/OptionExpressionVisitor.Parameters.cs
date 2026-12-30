using System.Linq.Expressions;
using LanguageExt;
using Microsoft.EntityFrameworkCore.Query;

namespace Codehard.Functional.EntityFramework.Visitors;

public partial class OptionExpressionVisitor
{
    private int fallbackIndex;

    private Expression Fallback(MethodCallExpression call)
    {
        var argument = call.Arguments[^1];
        var parameter = call.Method.GetParameters()[^1].ParameterType;
        if (parameter == call.Type) return Lift(Visit(argument), call.Type);
        return Lift(InvokeFactory(argument), call.Type);
    }

    private Expression InvokeFactory(Expression argument)
    {
        if (argument is LambdaExpression { Parameters.Count: 0 } lambda) return Visit(lambda.Body);

        // EF can turn a row-independent lambda into an opaque delegate. Parameterize
        // the factory itself so the client shaper only invokes it for a missing row.
        // An invocation that would have to run in SQL must fail translation.
        if (argument is ConstantExpression && compilation != null)
            argument = compilation.RegisterRuntimeParameter("__codehard_factory_" + fallbackIndex++,
                Expression.Lambda(argument, QueryCompilationContext.QueryContextParameter));

        return Expression.Invoke(argument);
    }

    private Expression? CollectionContains(MethodCallExpression call)
    {
        Expression source, item;
        if (call.Method.DeclaringType == typeof(Enumerable) && call.Arguments.Count == 2)
        {
            source = call.Arguments[0];
            item = call.Arguments[1];
        }
        else if (call.Object is { } list && call.Arguments.Count == 1 && list.Type.IsGenericType &&
                 (list.Type.GetGenericTypeDefinition() == typeof(List<>) ||
                  list.Type.GetGenericTypeDefinition() == typeof(ICollection<>)))
        {
            source = list;
            item = call.Arguments[0];
        }
        else return null;

        if (OptionValue(item) is not { } column) return null;

        Expression values;
        if (source is QueryParameterExpression parameter && compilation != null)
        {
            var context = QueryCompilationContext.QueryContextParameter;
            var read = Expression.Call(typeof(OptionExpressionVisitor), nameof(ReadValues),
                new[] { item.Type.GetGenericArguments()[0], column.Type }, context, Expression.Constant(parameter.Name));
            values = compilation.RegisterRuntimeParameter("__codehard_options_" + parameter.Name,
                Expression.Lambda(read, context));
        }
        else if (source is ConstantExpression { Value: System.Collections.IEnumerable constants })
        {
            values = Expression.NewArrayInit(column.Type, constants.Cast<object>().Select(value =>
                Operand(Expression.Constant(value, item.Type), column.Type)));
        }
        else if (source is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array)
        {
            values = Expression.NewArrayInit(column.Type, array.Expressions.Select(value => BoundValue(value, column.Type)));
        }
        else return null;

        return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), new[] { column.Type }, values, column);
    }

    private static TColumn[] ReadValues<T, TColumn>(QueryContext context, string name)
        => ((IEnumerable<Option<T>>)context.Parameters[name]!).Select(value => (TColumn)Unwrap(value)!).ToArray();
}
