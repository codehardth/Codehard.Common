using System.Linq.Expressions;
using System.Reflection;
using Codehard.Functional.EntityFramework;
using LanguageExt;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

// ReSharper disable once CheckNamespace
namespace Microsoft.EntityFrameworkCore;

public static class OptionPropertyBuilderExtensions
{
    private const string OptionFieldPrefix = "Codehard:OptionField:";

    internal static IProperty? FindOptionField(this IModel model, MemberExpression member)
    {
        if (member.Expression == null) return null;

        // EF inherits mapped fields, but our annotation lives on the entity that
        // configured the Option. Stop before a same-named member hidden with new.
        var declaringType = member.Member is PropertyInfo { GetMethod: { } getter }
            ? getter.GetBaseDefinition().DeclaringType
            : member.Member.DeclaringType;
        var key = OptionFieldPrefix + member.Member.Name;
        for (var entity = model.FindEntityType(member.Expression.Type);
             entity != null && declaringType?.IsAssignableFrom(entity.ClrType) == true;
             entity = entity.BaseType)
        {
            if (entity[key] is string name) return entity.FindProperty(name);
        }

        return null;
    }

    /// <summary>
    /// Configure a property of <see cref="Option{TEntity}"/> using a backing field.
    /// </summary>
    /// <param name="builder"></param>
    /// <param name="propertyExpression"></param>
    /// <param name="backingField"></param>
    /// <typeparam name="TEntity"></typeparam>
    /// <typeparam name="TProperty"></typeparam>
    /// <returns></returns>
    /// <exception cref="Exception"></exception>
    public static PropertyBuilder HasOptionProperty<TEntity, TProperty>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, TProperty>> propertyExpression,
        string? backingField = default)
        where TEntity : class
    {
        var property =
            ((MemberExpression)propertyExpression.Body).Member;

        var propertyName = property.Name;
        var propertyType = propertyExpression.Body.Type;

        if (propertyType == null)
        {
            throw new Exception($"Unable to read type from {propertyName}");
        }

        if (!(propertyType.IsGenericType && propertyType.GetGenericTypeDefinition() == typeof(Option<>)))
        {
            throw new Exception("Property is not an option.");
        }

        backingField ??= property.GetBackingFieldName();

        var backingFieldInfo =
            property.DeclaringType?.GetField(backingField, BindingFlags.Instance | BindingFlags.NonPublic);

        if (backingFieldInfo == null)
        {
            throw new Exception($"Unable to find backing field '{backingField}' in {property.DeclaringType}.");
        }

        var valueType = propertyType.GetGenericArguments()[0];
        var columnType = valueType.IsValueType
            ? typeof(Nullable<>).MakeGenericType(valueType)
            : valueType;
        if (backingFieldInfo.FieldType != columnType)
        {
            throw new ArgumentException($"Field '{backingField}' must have type {columnType}.", nameof(backingField));
        }

        builder.HasAnnotation(OptionFieldPrefix + propertyName, backingField);

        builder.Ignore(propertyName);

        return
            builder.Property(backingFieldInfo.FieldType, backingField)
                .HasColumnName(propertyName)
                .IsRequired(false);
    }
}
