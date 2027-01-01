using System.Linq.Expressions;
using System.Reflection;
using LanguageExt;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Query;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Maps and loads collection navigations backed by LanguageExt sequences.</summary>
public static class SeqNavigationExtensions
{
    private const string SequenceProperty = "Codehard:SeqProperty";
    private const string SequenceDeclaringType = "Codehard:SeqDeclaringType";

    /// <summary>
    /// Ignores the public sequence and maps its collection adapter as a one-to-many navigation.
    /// Continue with WithOne and HasForeignKey to configure the relationship.
    /// </summary>
    /// <param name="builder">The entity that owns the sequence.</param>
    /// <param name="selector">A direct property access such as <c>o => o.Lines</c>.</param>
    /// <param name="navigationName">
    /// The adapter property name. Defaults to the sequence name followed by Navigation.
    /// </param>
    public static CollectionNavigationBuilder<TEntity, TChild> HasManySeq<TEntity, TChild>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, Seq<TChild>>> selector,
        string? navigationName = null)
        where TEntity : class
        where TChild : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        var property = GetSequence(selector);
        var sequence = property.Name;
        var declaringType = DeclaringType(property);
        navigationName ??= sequence + "Navigation";
        ArgumentException.ThrowIfNullOrWhiteSpace(navigationName);

        var adapter = FindAdapter(typeof(TEntity), navigationName, declaringType);
        if (adapter?.GetMethod == null || adapter.GetIndexParameters().Length != 0
            || !typeof(ICollection<TChild>).IsAssignableFrom(adapter.PropertyType))
            throw new ArgumentException(
                $"Expected a readable ICollection<{typeof(TChild).Name}> property " +
                $"'{typeof(TEntity).Name}.{navigationName}' for '{sequence}'.", nameof(navigationName));

        foreach (var navigation in builder.Metadata.GetNavigations())
        {
            if (navigation[SequenceProperty] is not string mapped)
                continue;

            var sameProperty = mapped == sequence && navigation[SequenceDeclaringType] as string == declaringType.FullName;
            if (sameProperty && navigation.Name != navigationName)
                throw new InvalidOperationException($"'{sequence}' is already mapped to '{navigation.Name}'.");
            if (navigation.Name == navigationName && !sameProperty)
                throw new InvalidOperationException($"'{navigationName}' already backs '{mapped}'.");
        }

        builder.Ignore(sequence);
        var relationship = builder.HasMany<TChild>(navigationName);
        builder.Navigation(navigationName)
            .UsePropertyAccessMode(PropertyAccessMode.Property)
            .HasAnnotation(SequenceProperty, sequence)
            .HasAnnotation(SequenceDeclaringType, declaringType.FullName);
        return relationship;
    }

    /// <summary>
    /// Eagerly loads the collection mapped by HasManySeq. The result supports ThenInclude.
    /// </summary>
    public static IIncludableQueryable<TEntity, IEnumerable<TChild>> IncludeSeq<TEntity, TChild>(
        this IQueryable<TEntity> source,
        Expression<Func<TEntity, Seq<TChild>>> selector)
        where TEntity : class
        where TChild : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var property = GetSequence(selector);

        // Follow the query source through operators such as Where and AsNoTracking.
        // The same CLR type can have different adapters in different EF models.
        if (FindRoot(source.Expression) is not { } root)
            throw new InvalidOperationException("IncludeSeq requires an EF Core entity query.");

        // A shared CLR type is identified by the named query root. OfType may
        // instead select a derived entity from the same model.
        var entity = root.EntityType.ClrType == typeof(TEntity)
            ? root.EntityType
            : root.EntityType.Model.FindEntityType(typeof(TEntity));
        var adapter = FindMappedAdapter(entity, property)
            ?? throw new InvalidOperationException(
                $"Configure '{typeof(TEntity).Name}.{property.Name}' with HasManySeq before using IncludeSeq.");

        var access = Expression.Property(selector.Parameters[0], adapter);
        return source.Include(Expression.Lambda<Func<TEntity, IEnumerable<TChild>>>(access, selector.Parameters));
    }

    internal static EntityQueryRootExpression? FindRoot(Expression expression)
    {
        while (expression is MethodCallExpression { Arguments.Count: > 0 } call)
            expression = call.Arguments[0];

        return expression as EntityQueryRootExpression;
    }

    internal static PropertyInfo? FindMappedAdapter(IEntityType? entity, PropertyInfo property)
    {
        var declaringType = DeclaringType(property);
        var navigation = entity?.GetNavigations().SingleOrDefault(n =>
            n[SequenceProperty] as string == property.Name
            && n[SequenceDeclaringType] as string == declaringType.FullName);
        return navigation is { IsCollection: true }
               && navigation.TargetEntityType.ClrType == property.PropertyType.GenericTypeArguments[0]
            ? navigation.PropertyInfo
            : null;
    }

    private static PropertyInfo? FindAdapter(Type entityType, string name, Type declaringType)
    {
        const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance
                                   | BindingFlags.Public | BindingFlags.NonPublic;
        for (var type = entityType; type != null; type = type.BaseType)
        {
            if (type.GetProperty(name, flags) is { } adapter)
                return adapter;

            // A hidden sequence must not silently pick up the base sequence's adapter.
            if (type == declaringType)
                break;
        }

        return null;
    }

    // Overrides share the original getter slot. A property hidden with new has its own slot.
    private static Type DeclaringType(PropertyInfo property) =>
        property.GetMethod!.GetBaseDefinition().DeclaringType!;

    private static PropertyInfo GetSequence<TEntity, TChild>(
        Expression<Func<TEntity, Seq<TChild>>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Body is MemberExpression { Member: PropertyInfo property } member
            && member.Expression == selector.Parameters[0])
            return property;

        throw new ArgumentException("Select a sequence property directly, for example o => o.Lines.", nameof(selector));
    }
}
