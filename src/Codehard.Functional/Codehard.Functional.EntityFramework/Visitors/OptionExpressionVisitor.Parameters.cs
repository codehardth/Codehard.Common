using System.Linq.Expressions;
using LanguageExt;
using Microsoft.EntityFrameworkCore.Query;

namespace Codehard.Functional.EntityFramework.Visitors;

public partial class OptionExpressionVisitor
{
    private int fallbackIndex;

    private Expression Fallback(Expression argument, Type resultType)
    {
        if (argument.Type == resultType) return Visit(argument);
        if (argument is LambdaExpression { Parameters.Count: 0 } lambda) return Visit(lambda.Body);

        // EF extracts row-independent lambdas before preprocessing. Read the delegate from
        // this execution's parameters rather than freezing its result in the compiled query.
        if (compilation == null)
            throw new NotSupportedException("Use AddOptionalTranslator() for parameterized Option fallbacks.");

        var context = QueryCompilationContext.QueryContextParameter;
        var factory = argument switch
        {
            QueryParameterExpression parameter => (Expression)Expression.Call(typeof(OptionExpressionVisitor),
                nameof(ReadFactory), new[] { resultType }, context, Expression.Constant(parameter.Name)),
            ConstantExpression constant => constant,
            _ => throw new NotSupportedException("Use a scalar fallback or an inline Option fallback lambda.")
        };
        var read = Expression.Lambda(Expression.Invoke(factory), context);
        return compilation.RegisterRuntimeParameter("__codehard_fallback_" + fallbackIndex++, read);
    }

    private static Func<T> ReadFactory<T>(QueryContext context, string name)
        => (Func<T>)context.Parameters[name]!;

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
