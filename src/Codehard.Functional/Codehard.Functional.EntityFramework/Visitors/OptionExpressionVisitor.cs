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

    private Expression? Field(Expression? option)
    {
        if (option is not MemberExpression { Expression: { } owner } member ||
            !member.Type.IsGenericType || member.Type.GetGenericTypeDefinition() != typeof(Option<>))
            return null;

        var entity = model?.FindEntityType(owner.Type);
        var key = OptionPropertyBuilderExtensions.OptionFieldPrefix + member.Member.Name;
        if (entity?[key] is not string name || entity.FindProperty(name) is not { } field)
            return null;

        return Expression.Call(typeof(EF), nameof(EF.Property), new[] { field.ClrType },
            owner, Expression.Constant(name));
    }

    /// <inheritdoc />
    protected override Expression VisitMember(MemberExpression node)
    {
        if (Field(node.Expression) is { } field)
        {
            var none = Expression.Constant(null, field.Type);
            if (node.Member.Name == nameof(Option<int>.IsSome)) return Expression.NotEqual(field, none);
            if (node.Member.Name == nameof(Option<int>.IsNone)) return Expression.Equal(field, none);
        }

        // Preserve the lambda's Option<T> return type in a top-level projection.
        if (Field(node) is { } column)
            return Expression.Call(typeof(OptionExpressionVisitor), nameof(FromColumn),
                node.Type.GetGenericArguments(), Expression.Convert(column, typeof(object)));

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

        var left = Field(node.Left);
        var right = Field(node.Right);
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

        throw new NotSupportedException($"Unsupported Option comparison operand '{option}'. " +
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
            Field(selector.Body) is { } key)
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

        if (Field(node.Object) is { } value)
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
                Expression unwrapped = value.Type.IsValueType
                    ? Expression.Property(value, nameof(Nullable<int>.Value)) : value;
                var body = Visit(ReplacingExpressionVisitor.Replace(some.Parameters[0], unwrapped, some.Body));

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
            Field(node.Arguments[1]) is { } text)
        {
            var args = node.Arguments.Skip(2).Select(a => Visit(a)).ToArray();
            var call = Expression.Call(text, node.Method.Name, Type.EmptyTypes, args);
            if (call.Type != typeof(bool)) return call;
            return Expression.AndAlso(Expression.NotEqual(text, Expression.Constant(null, typeof(string))), call);
        }

        return base.VisitMethodCall(node);
    }
}
