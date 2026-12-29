using System.Linq.Expressions;
using System.Reflection;
using Codehard.Functional.EntityFramework;
using LanguageExt;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

// ReSharper disable once CheckNamespace
namespace Microsoft.EntityFrameworkCore;

public static class OptionPropertyBuilderExtensions
{
    internal const string OptionFieldPrefix = "Codehard:OptionField:";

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
