using System.Linq.Expressions;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Codehard.Functional.EntityFramework.Visitors;

/// <summary>
/// Keep the original entity in scope until all consumers of a projected Option
/// have been translated. Only commute Select with operations that preserve the
/// projection or can inline it. In particular, never commute Where with Take.
/// </summary>
internal sealed class OptionProjectionVisitor(IModel model) : ExpressionVisitor
{
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Method.DeclaringType != typeof(Queryable) || node.Arguments.Count != 2)
            return base.VisitMethodCall(node);

        var source = Visit(node.Arguments[0]);
        var argument = Visit(node.Arguments[1]);
        if (source is not MethodCallExpression { Arguments.Count: 2 } select ||
            select.Method.DeclaringType != typeof(Queryable) || select.Method.Name != nameof(Queryable.Select) ||
            select.Arguments[1] is not UnaryExpression { Operand: LambdaExpression { Parameters.Count: 1 } projection } ||
            !IsOptionProjection(projection.Body))
            return node.Update(null, new[] { source, argument });

        var input = select.Arguments[0];
        var entity = projection.Parameters[0];
        var method = node.Method.Name;
        Expression Reproject(Expression sequence)
            => select.Update(null, new[] { sequence, select.Arguments[1] });

        if (method == nameof(Queryable.Contains) && IsOption(projection.ReturnType))
        {
            var predicate = Expression.Lambda(Expression.Equal(projection.Body, argument), entity);
            return Expression.Call(typeof(Queryable), nameof(Queryable.Any), new[] { entity.Type }, input, predicate);
        }

        if (method is nameof(Queryable.Skip) or nameof(Queryable.Take))
            return Reproject(Expression.Call(typeof(Queryable), method, new[] { entity.Type }, input, argument));

        if (argument is not UnaryExpression { Operand: LambdaExpression { Parameters.Count: 1 } consumer })
            return node.Update(null, new[] { source, argument });

        var body = ReplacingExpressionVisitor.Replace(consumer.Parameters[0], projection.Body, consumer.Body);
        var lambda = Expression.Lambda(body, entity);
        var types = node.Method.GetGenericArguments();
        types[0] = entity.Type;

        var operation = node.Method.GetGenericMethodDefinition().MakeGenericMethod(types);

        switch (method)
        {
            case nameof(Queryable.Select):
            case nameof(Queryable.Min):
            case nameof(Queryable.Max):
            case nameof(Queryable.Sum):
            case nameof(Queryable.Average):
            case nameof(Queryable.Count):
            case nameof(Queryable.LongCount):
            case nameof(Queryable.Any):
            case nameof(Queryable.All):
                return Expression.Call(operation, input, lambda);
            case nameof(Queryable.Where):
            case nameof(Queryable.OrderBy):
            case nameof(Queryable.OrderByDescending):
            case nameof(Queryable.ThenBy):
            case nameof(Queryable.ThenByDescending):
                return Reproject(Expression.Call(operation, input, lambda));
            case nameof(Queryable.First):
            case nameof(Queryable.FirstOrDefault):
            case nameof(Queryable.Single):
            case nameof(Queryable.SingleOrDefault):
            case nameof(Queryable.Last):
            case nameof(Queryable.LastOrDefault):
                var filtered = Expression.Call(typeof(Queryable), nameof(Queryable.Where), types, input, lambda);
                return Expression.Call(typeof(Queryable), method, new[] { projection.ReturnType }, Reproject(filtered));
            default:
                return node.Update(null, new[] { source, argument });
        }
    }

    private static bool IsOption(Type type)
        => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>);

    private bool IsOptionProjection(Expression body)
        => body switch
        {
            NewExpression { Members: not null } row => row.Arguments.Any(IsOptionProjection),
            MemberInitExpression init => init.Bindings.OfType<MemberAssignment>().Any(a => IsOptionProjection(a.Expression)),
            MemberExpression { Expression: { } owner } member when IsOption(body.Type) =>
                model.FindEntityType(owner.Type)?[OptionPropertyBuilderExtensions.OptionFieldPrefix + member.Member.Name] != null,
            MethodCallExpression { Object: { } value } when IsOption(body.Type) => IsOptionProjection(value),
            BinaryExpression { NodeType: ExpressionType.Or } alternative when IsOption(body.Type) =>
                IsOptionProjection(alternative.Left) || IsOptionProjection(alternative.Right),
            _ => false
        };
}
