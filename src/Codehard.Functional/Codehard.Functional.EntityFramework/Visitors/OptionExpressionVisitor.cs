using System.Linq.Expressions;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Codehard.Functional.EntityFramework.Visitors;

/// <summary>Rewrites configured Option members into operations on nullable EF properties.</summary>
public class OptionExpressionVisitor : ExpressionVisitor
{
    private readonly QueryCompilationContext? compilation;
    private IModel? model;

    /// <summary>Creates a visitor for queries without captured Option parameters.</summary>
    public OptionExpressionVisitor() { }

    internal OptionExpressionVisitor(QueryCompilationContext context)
        => (compilation, model) = (context, context.Model);

    /// <inheritdoc />
    protected override Expression VisitExtension(Expression node)
    {
        if (node is EntityQueryRootExpression root)
            model ??= root.EntityType.Model;
        return base.VisitExtension(node);
    }

    private static bool IsOption(Type type)
        => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>);

    // Keep intermediate Options in their nullable provider representation.
    // Reconstruct the wrapper only when returning a projected Option to the caller.
    private Expression? OptionValue(Expression? option)
    {
        if (option == null || !IsOption(option.Type)) return null;
        if (option is MethodCallExpression call) return Chain(call);
        if (option is not MemberExpression { Expression: { } owner } member) return null;

        var entity = model?.FindEntityType(owner.Type);
        var key = OptionPropertyBuilderExtensions.OptionFieldPrefix + member.Member.Name;
        if (entity?[key] is not string name || entity.FindProperty(name) is not { } field)
            return null;

        return Expression.Call(typeof(EF), nameof(EF.Property), new[] { field.ClrType },
            owner, Expression.Constant(name));
    }

    private static Expression UnwrapValue(Expression value)
        => value.Type.IsValueType ? Expression.Property(value, nameof(Nullable<int>.Value)) : value;

    private static Expression WhenPresent(Expression source, Expression result)
        => Expression.Condition(Expression.NotEqual(source, Expression.Constant(null, source.Type)),
            result, Expression.Constant(null, result.Type));

    private static Type ColumnType(Type option)
    {
        var type = option.GetGenericArguments()[0];
        if (IsOption(type) || Nullable.GetUnderlyingType(type) != null)
            throw new NotSupportedException("Nested optional results cannot be represented by one nullable column.");
        return type.IsValueType ? typeof(Nullable<>).MakeGenericType(type) : type;
    }

    private static Expression Lift(Expression value, Type type)
        => value.Type == type ? value : Expression.Convert(value, type);

    private Expression? Chain(MethodCallExpression call)
    {
        if (call.Object == null || call.Method.DeclaringType != call.Object.Type ||
            !IsOption(call.Object.Type) || call.Arguments.Count == 0 ||
            call.Arguments[0] is not LambdaExpression { Parameters.Count: 1 } lambda ||
            OptionValue(call.Object) is not { } source)
            return null;

        var outer = UnwrapValue(source);
        var body = ReplacingExpressionVisitor.Replace(lambda.Parameters[0], outer, lambda.Body);

        // Two "from" clauses compile to Bind followed by a two-argument projection.
        if (call.Method.Name == nameof(Option<int>.SelectMany) && call.Arguments.Count == 2 &&
            call.Arguments[1] is LambdaExpression { Parameters.Count: 2 } selector)
        {
            var inner = BoundValue(body, ColumnType(body.Type));
            var projected = new ReplacingExpressionVisitor(selector.Parameters,
                new[] { outer, UnwrapValue(inner) }).Visit(selector.Body);
            var value = Lift(Visit(projected), ColumnType(call.Type));
            return WhenPresent(source, WhenPresent(inner, value));
        }

        if (call.Arguments.Count != 1 || call.Method.Name is not
            (nameof(Option<int>.Map) or nameof(Option<int>.Select) or nameof(Option<int>.Bind)
                or nameof(Option<int>.Filter) or nameof(Option<int>.Where)))
            return null;

        var type = ColumnType(call.Type);
        Expression result = call.Method.Name switch
        {
            nameof(Option<int>.Bind) => BoundValue(body, type),
            nameof(Option<int>.Filter) or nameof(Option<int>.Where) =>
                Expression.Condition(Visit(body), source, Expression.Constant(null, type)),
            _ => Lift(Visit(body), type)
        };

        // This guard matters even for selectors that ignore their argument, e.g. Map(_ => 0).
        return WhenPresent(source, result);
    }

    private Expression BoundValue(Expression body, Type type)
    {
        if (OptionValue(body) is { } column) return column;

        if (body is ConditionalExpression choice)
            return Expression.Condition(Visit(choice.Test), BoundValue(choice.IfTrue, type),
                BoundValue(choice.IfFalse, type));

        if (body is MethodCallExpression { Object: null, Arguments.Count: 1 } factory &&
            ((factory.Method.DeclaringType == typeof(Prelude) &&
              factory.Method.Name is nameof(Prelude.Some) or nameof(Prelude.Optional)) ||
             (factory.Method.DeclaringType == body.Type && factory.Method.Name == nameof(Option<int>.Some))))
            return Lift(Visit(factory.Arguments[0]), type);

        if (body is DefaultExpression) return Expression.Constant(null, type);
        return Operand(body, type);
    }

    private static Expression Project(Expression option, Expression column)
        => Expression.Call(typeof(OptionExpressionVisitor), nameof(FromColumn),
            option.Type.GetGenericArguments(), Expression.Convert(column, typeof(object)));

    /// <inheritdoc />
    protected override Expression VisitMember(MemberExpression node)
    {
        if (OptionValue(node.Expression) is { } field)
        {
            var none = Expression.Constant(null, field.Type);
            if (node.Member.Name == nameof(Option<int>.IsSome)) return Expression.NotEqual(field, none);
            if (node.Member.Name == nameof(Option<int>.IsNone)) return Expression.Equal(field, none);
        }

        // Preserve the lambda's Option<T> return type in a top-level projection.
        if (OptionValue(node) is { } column) return Project(node, column);

        return base.VisitMember(node);
    }

    private static Option<T> FromColumn<T>(object? value)
        => value == null ? Option<T>.None : Option<T>.Some((T)value);

    /// <inheritdoc />
    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.Left.Type != node.Right.Type ||
            node.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual or
                ExpressionType.LessThan or ExpressionType.LessThanOrEqual or
                ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual))
            return base.VisitBinary(node);

        var left = OptionValue(node.Left);
        var right = OptionValue(node.Right);
        if (left == null && right == null) return base.VisitBinary(node);

        left ??= Operand(node.Left, right!.Type);
        right ??= Operand(node.Right, left.Type);
        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
            return Expression.MakeBinary(node.NodeType, left, right);

        // LanguageExt orders None before every Some, even Some(default).
        if (node.NodeType is ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual)
            (left, right) = (right, left);
        var none = Expression.Constant(null, left.Type);
        var inclusive = node.NodeType is ExpressionType.LessThanOrEqual or ExpressionType.GreaterThanOrEqual;
        var comparison = inclusive ? Expression.LessThanOrEqual(left, right) : Expression.LessThan(left, right);
        var leftIsNone = Expression.Equal(left, none);
        return inclusive
            ? Expression.OrElse(leftIsNone, comparison)
            : Expression.OrElse(Expression.AndAlso(leftIsNone, Expression.NotEqual(right, none)), comparison);
    }

    private Expression Operand(Expression option, Type columnType)
    {
        var args = option.Type.GetGenericArguments();
        if (option is ConstantExpression constant)
        {
            // An Option contains zero or one element. Box before taking the default
            // so None always becomes null, including for value types.
            var value = ((System.Collections.IEnumerable)constant.Value!).Cast<object>().SingleOrDefault();
            return Expression.Constant(value, columnType);
        }

        if (option is ParameterExpression { Name: { } name } && compilation != null)
        {
            var context = QueryCompilationContext.QueryContextParameter;
            var read = Expression.Call(typeof(OptionExpressionVisitor), nameof(ReadParameter),
                args, context, Expression.Constant(name));
            var extractor = Expression.Lambda(Expression.Convert(read, columnType), context);
            return compilation.RegisterRuntimeParameter("__codehard_option_" + name, extractor);
        }

        if (option is UnaryExpression { NodeType: ExpressionType.Convert } conversion &&
            conversion.Operand.Type == args[0])
            return Expression.Convert(Visit(conversion.Operand), columnType);

        throw new NotSupportedException($"Unsupported Option expression '{option}'. " +
            "Use AddOptionalTranslator() and pass a scalar value or an Option parameter.");
    }

    private static object? ReadParameter<T>(QueryContext context, string name)
        => Unwrap((Option<T>)context.ParameterValues[name]!);

    private static object? Unwrap<T>(Option<T> value)
        => value.MatchUnsafe<object?>(some => some, () => null);

    /// <inheritdoc />
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Method.DeclaringType == typeof(Queryable) && node.Arguments.Count == 2 &&
            node.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending) &&
            node.Arguments[1] is UnaryExpression { Operand: LambdaExpression selector } &&
            OptionValue(selector.Body) is { } key)
        {
            // Explicit null ranking also works on providers where NULL sorts last.
            var source = Visit(node.Arguments[0]);
            var hasValue = Expression.NotEqual(key, Expression.Constant(null, key.Type));
            var ranked = Order(source, node.Method.Name, hasValue);
            var next = node.Method.Name.EndsWith("Descending", StringComparison.Ordinal)
                ? nameof(Queryable.ThenByDescending) : nameof(Queryable.ThenBy);
            return Order(ranked, next, key);

            MethodCallExpression Order(Expression input, string method, Expression body)
                => Expression.Call(typeof(Queryable), method, new[] { selector.Parameters[0].Type, body.Type },
                    input, Expression.Quote(Expression.Lambda(body, selector.Parameters)));
        }

        if (OptionValue(node) is { } column) return Project(node, column);

        if (OptionValue(node.Object) is { } value)
        {
            if (node.Method.Name == nameof(Option<int>.IfNone) && node.Arguments.Count == 1 &&
                node.Arguments[0].Type == node.Type)
                return Expression.Coalesce(value, Visit(node.Arguments[0]));

            if (node.Method.Name is not (nameof(Option<int>.Match) or nameof(Option<int>.Exists) or nameof(Option<int>.ForAll)))
                return base.VisitMethodCall(node);

            if (node.Arguments.Count > 0 && node.Arguments[0] is LambdaExpression { Parameters.Count: 1 } some &&
                node.Type != typeof(void) && some.ReturnType == node.Type)
            {
                var hasValue = Expression.NotEqual(value, Expression.Constant(null, value.Type));
                var body = Visit(ReplacingExpressionVisitor.Replace(some.Parameters[0], UnwrapValue(value), some.Body));

                if (node.Method.Name == nameof(Option<int>.Exists))
                    return Expression.AndAlso(hasValue, body);
                if (node.Method.Name == nameof(Option<int>.ForAll))
                    return Expression.OrElse(Expression.Not(hasValue), body);
                if (node.Method.Name == nameof(Option<int>.Match) && node.Arguments.Count == 2)
                {
                    var fallback = node.Arguments[1];
                    if (fallback.Type == node.Type)
                        return Expression.Condition(hasValue, body, Visit(fallback));
                }
            }
        }

        if (node.Method.DeclaringType == typeof(StringOptionDbFunctionsExtensions) &&
            OptionValue(node.Arguments[1]) is { } text)
        {
            var args = node.Arguments.Skip(2).Select(a => Visit(a)).ToArray();
            var call = Expression.Call(text, node.Method.Name, Type.EmptyTypes, args);
            if (call.Type != typeof(bool)) return call;
            return Expression.AndAlso(Expression.NotEqual(text, Expression.Constant(null, typeof(string))), call);
        }

        return base.VisitMethodCall(node);
    }
}
