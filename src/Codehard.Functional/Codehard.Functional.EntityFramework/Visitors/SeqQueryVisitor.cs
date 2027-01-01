using System.Linq.Expressions;
using System.Reflection;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Codehard.Functional.EntityFramework.Visitors;

// Rewrite only operations rooted in a mapped Seq. EF translates the resulting
// ordinary collection navigation, including correlation and captured parameters.
internal sealed class SeqQueryVisitor(IModel model) : ExpressionVisitor
{
    private readonly Dictionary<ParameterExpression, IEntityType> namedRoots = new();

    private static bool IsSeq(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Seq<>);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        // A shared CLR type can have multiple mappings. Bind the lambda parameter
        // to its own named root, including inside nested queries.
        if (node.Method.DeclaringType == typeof(Queryable) && node.Arguments.Count == 2
            && node.Arguments[1] is UnaryExpression { Operand: LambdaExpression { Parameters.Count: 1 } lambda }
            && model.IsShared(lambda.Parameters[0].Type)
            && SeqNavigationExtensions.FindRoot(node.Arguments[0])?.EntityType is { HasSharedClrType: true } root
            && lambda.Parameters[0].Type == root.ClrType)
        {
            var parameter = lambda.Parameters[0];
            var source = Visit(node.Arguments[0]);
            namedRoots.Add(parameter, root);
            var argument = Visit(node.Arguments[1]);
            namedRoots.Remove(parameter);
            return node.Update(null, [source, argument]);
        }

        if (node.Object is { } sequence && IsSeq(sequence.Type))
        {
            var operation = node.Method.Name switch
            {
                nameof(Seq<int>.Exists) or nameof(Seq<int>.Any) => nameof(Enumerable.Any),
                nameof(Seq<int>.ForAll) => nameof(Enumerable.All),
                _ => null
            };
            if (operation != null && Source(sequence) is { } source)
                return Call(operation, sequence.Type, source, node.Arguments.SingleOrDefault());
        }

        if (node.Method.DeclaringType == typeof(Enumerable)
            && (node.Method.Name is nameof(Enumerable.Any) or nameof(Enumerable.All) or nameof(Enumerable.Count)
                || node.Arguments.Count == 2 && node.Method.Name is nameof(Enumerable.Sum)
                    or nameof(Enumerable.Average) or nameof(Enumerable.Min) or nameof(Enumerable.Max)
                    or nameof(Enumerable.Contains)))
        {
            var items = node.Arguments[0];
            if (items is UnaryExpression { NodeType: ExpressionType.Convert } cast)
                items = cast.Operand;
            if (IsSeq(items.Type) && Source(items) is { } source)
            {
                // Keep the compiler-selected overload, including numeric width and nullability.
                // Contains takes an entity value, not a selector. EF handles key comparison.
                if (node.Arguments.Count == 1)
                    return Expression.Call(node.Method, source);

                var argument = node.Arguments[1];
                if (node.Method.Name != nameof(Enumerable.Contains) && argument is not LambdaExpression)
                    throw new NotSupportedException("Use an inline lambda for a Seq navigation predicate or selector.");

                return Expression.Call(node.Method, source, Visit(argument));
            }
        }

        return base.VisitMethodCall(node);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        if (node.Expression is { } items && IsSeq(items.Type)
            && node.Member.Name is nameof(Seq<int>.Count) or nameof(Seq<int>.Length) or nameof(Seq<int>.IsEmpty)
            && Source(items) is { } source)
        {
            return node.Member.Name == nameof(Seq<int>.IsEmpty)
                ? Expression.Not(Call(nameof(Enumerable.Any), items.Type, source))
                : Call(nameof(Enumerable.Count), items.Type, source);
        }

        // In the final projection EF may evaluate an unsupported operation on
        // the client, where an unloaded navigation would look like an empty Seq.
        if (IsSeq(node.Type) && Source(node) != null)
            throw new NotSupportedException(
                $"Unsupported query on '{node.Member.Name}'. Use IncludeSeq, then call ToListAsync() " +
                "before applying the unsupported operation in memory.");

        return base.VisitMember(node);
    }

    private Expression? Source(Expression items)
    {
        if (items is MethodCallExpression { Object: { } input } filter && IsSeq(input.Type)
            && filter.Method.Name is nameof(Seq<int>.Filter) or nameof(Seq<int>.Where)
            && Source(input) is { } filtered)
            return Call(nameof(Enumerable.Where), input.Type, filtered, filter.Arguments[0]);

        if (items is not MemberExpression { Expression: { } owner, Member: PropertyInfo property })
            return null;

        // A generic constraint or explicit upcast can hide the actual EF entity.
        // Keep downcasts and user-defined conversions, which can change the value.
        while (owner is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast
               && cast.Type.IsAssignableFrom(cast.Operand.Type))
            owner = cast.Operand;

        var entity = owner is ParameterExpression parameter && namedRoots.TryGetValue(parameter, out var named)
            ? named
            : model.FindEntityType(owner.Type);
        if (entity == null)
            return null;

        // Resolve the getter slot, not just the name. A derived class can hide
        // the property that implements the interface with another mapped Seq.
        if (property.DeclaringType is { IsInterface: true } contract && !entity.ClrType.IsInterface)
        {
            var map = entity.ClrType.GetInterfaceMap(contract);
            var index = Array.IndexOf(map.InterfaceMethods, property.GetMethod);
            if (index < 0)
                return null;

            var getter = map.TargetMethods[index];
            var implementation = getter.DeclaringType!.GetProperties(BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .SingleOrDefault(p => p.GetMethod?.HasSameMetadataDefinitionAs(getter) == true);
            if (implementation == null)
                return null;

            property = implementation;
        }

        var adapter = SeqNavigationExtensions.FindMappedAdapter(entity, property);
        return adapter == null ? null : Expression.Property(Visit(owner), adapter);
    }

    private Expression Call(string method, Type sequenceType, Expression source, Expression? predicate = null)
    {
        if (predicate != null && predicate is not LambdaExpression)
            throw new NotSupportedException("Use an inline lambda for a Seq navigation predicate.");

        return Expression.Call(typeof(Enumerable), method, sequenceType.GenericTypeArguments,
            predicate == null ? [source] : [source, Visit(predicate)]);
    }
}
