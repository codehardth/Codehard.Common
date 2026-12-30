using System.Linq.Expressions;
using System.Reflection;
using LanguageExt;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Query;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Maps and loads collection navigations backed by LanguageExt sequences.</summary>
public static class SeqNavigationExtensions
{
    private const string SequenceProperty = "Codehard:SeqProperty";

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
        var sequence = GetSequenceName(selector);
        navigationName ??= sequence + "Navigation";
        ArgumentException.ThrowIfNullOrWhiteSpace(navigationName);

        var adapter = typeof(TEntity).GetProperty(navigationName,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (adapter?.GetMethod == null || adapter.GetIndexParameters().Length != 0
            || !typeof(ICollection<TChild>).IsAssignableFrom(adapter.PropertyType))
            throw new ArgumentException(
                $"Expected a readable ICollection<{typeof(TChild).Name}> property " +
                $"'{typeof(TEntity).Name}.{navigationName}' for '{sequence}'.", nameof(navigationName));

        foreach (var navigation in builder.Metadata.GetNavigations())
        {
            if (navigation[SequenceProperty] is not string mapped)
                continue;

            if (mapped == sequence && navigation.Name != navigationName)
                throw new InvalidOperationException($"'{sequence}' is already mapped to '{navigation.Name}'.");
            if (navigation.Name == navigationName && mapped != sequence)
                throw new InvalidOperationException($"'{navigationName}' already backs '{mapped}'.");
        }

        builder.Ignore(sequence);
        var relationship = builder.HasMany<TChild>(navigationName);
        builder.Navigation(navigationName)
            .UsePropertyAccessMode(PropertyAccessMode.Property)
            .HasAnnotation(SequenceProperty, sequence);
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
        var sequence = GetSequenceName(selector);

        // Follow the query source through operators such as Where and AsNoTracking.
        // The same CLR type can have different adapters in different EF models.
        var expression = source.Expression;
        while (expression is MethodCallExpression { Arguments.Count: > 0 } call)
            expression = call.Arguments[0];

        if (expression is not EntityQueryRootExpression root)
            throw new InvalidOperationException("IncludeSeq requires an EF Core entity query.");

        var entity = root.EntityType.Model.FindEntityType(typeof(TEntity));
        var navigation = entity?.GetNavigations().SingleOrDefault(n =>
            n[SequenceProperty] is string mapped && mapped == sequence);
        if (navigation?.PropertyInfo is not { } adapter || !navigation.IsCollection
            || navigation.TargetEntityType.ClrType != typeof(TChild))
            throw new InvalidOperationException(
                $"Configure '{typeof(TEntity).Name}.{sequence}' with HasManySeq before using IncludeSeq.");

        var access = Expression.Property(selector.Parameters[0], adapter);
        return source.Include(Expression.Lambda<Func<TEntity, IEnumerable<TChild>>>(access, selector.Parameters));
    }

    private static string GetSequenceName<TEntity, TChild>(Expression<Func<TEntity, Seq<TChild>>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Body is MemberExpression { Member: PropertyInfo property } member
            && member.Expression == selector.Parameters[0])
            return property.Name;

        throw new ArgumentException("Select a sequence property directly, for example o => o.Lines.", nameof(selector));
    }
}
