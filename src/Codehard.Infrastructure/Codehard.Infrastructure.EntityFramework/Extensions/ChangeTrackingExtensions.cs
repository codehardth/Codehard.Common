using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Codehard.Infrastructure.EntityFramework.Extensions;

/// <summary>Applies record snapshots without inferring changes to an entire entity graph.</summary>
public static class ChangeTrackingExtensions
{
    /// <summary>
    /// Applies complete scalar values (including foreign keys) for the same entity.
    /// A tracked original is updated in place. For two detached snapshots only the
    /// modified root is tracked, with the original as its concurrency baseline.
    /// </summary>
    /// <remarks>
    /// Use Add for new graphs and Remove for deletes. For successive edits pass the
    /// returned entry's Entity as the original. Collections require explicit replacement.
    /// </remarks>
    public static EntityEntry<TEntity> ApplyScalarChanges<TEntity>(
        this DbContext context, TEntity original, TEntity modified)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(modified);

        var before = context.Entry(original);
        var after = context.Entry(modified);
        if (before.Metadata != after.Metadata || before.State == EntityState.Deleted)
            throw new InvalidOperationException("Expected the same live entity type.");

        var key = new PrimaryKey(before.Metadata);
        if (!key.Equals(original, modified))
            throw new ArgumentException("The primary key cannot change.", nameof(modified));

        if (before.State != EntityState.Detached)
        {
            before.CurrentValues.SetValues(modified);
            return before;
        }

        if (!before.IsKeySet || !after.IsKeySet)
            throw new InvalidOperationException("Use Add for a new entity with an unset key.");

        if (after.State is EntityState.Added or EntityState.Deleted)
            throw new InvalidOperationException("Cannot apply a detached baseline to an added or deleted entity.");

        if (after.State == EntityState.Detached)
        {
            if (before.Metadata.GetProperties().Any(p => p.IsShadowProperty() && p.IsConcurrencyToken))
                throw new NotSupportedException("Shadow concurrency tokens require a tracked original.");

            // Setting State on one entry avoids traversing a shallow record copy's navigations.
            after.State = EntityState.Unchanged;
            after.OriginalValues.SetValues(original);
        }

        return after;
    }

    /// <summary>
    /// Reconciles a fully loaded one-to-many collection with a complete desired snapshot.
    /// Matches use the mapped primary key. Missing children are unlinked according to EF's
    /// relationship rules. New children are inserted as scalar copies, without nested graphs.
    /// </summary>
    /// <remarks>
    /// Use an unfiltered Include or explicit Load on a tracked parent. The selected parent
    /// supplies the relationship FK. Use a mutable collection with reference equality.
    /// </remarks>
    public static void ReplaceChildren<TParent, TChild>(
        this CollectionEntry<TParent, TChild> collection, IEnumerable<TChild> desired)
        where TParent : class
        where TChild : class
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(desired);

        var parent = collection.EntityEntry;
        if (parent.State is not (EntityState.Unchanged or EntityState.Modified) || !collection.IsLoaded)
            throw new InvalidOperationException("Load the complete collection on a tracked, persisted parent first.");

        if (collection.Metadata is not INavigation navigation || navigation.ForeignKey.IsOwnership)
            throw new NotSupportedException("Only ordinary one-to-many collections are supported.");

        var context = parent.Context;
        var type = navigation.TargetEntityType;
        var fk = navigation.ForeignKey;
        var parentKey = fk.PrincipalKey.Properties.Select(p => parent.Property(p).CurrentValue).ToArray();
        var key = new PrimaryKey(type);
        var remaining = new Dictionary<TChild, EntityEntry<TChild>>(key);
        foreach (var child in collection.CurrentValue ?? Enumerable.Empty<TChild>())
        {
            var entry = context.Entry(child);
            if (entry.State is EntityState.Added or EntityState.Deleted or EntityState.Detached)
                throw new InvalidOperationException("Start from a persisted collection without pending membership changes.");

            remaining.Add(child, entry);
        }

        // Materialize and validate before any writes. Unset generated keys are independent
        // inserts, even when several record instances have identical values.
        var seen = new HashSet<TChild>(key);
        var additions = new List<TChild>();
        var updates = new List<(EntityEntry<TChild> Entry, TChild Values)>();
        foreach (var child in desired)
        {
            ArgumentNullException.ThrowIfNull(child);
            var entry = context.Entry(child);
            if (entry.Metadata != type)
                throw new NotSupportedException("Child snapshots must match the mapped collection type.");

            ValidateParent(fk, parentKey, child);
            if (entry.IsKeySet)
            {
                if (!seen.Add(child))
                    throw new ArgumentException("Duplicate child primary key.", nameof(desired));

                if (remaining.Remove(child, out var existing))
                {
                    updates.Add((existing, child));
                    continue;
                }
            }

            if (entry.State != EntityState.Detached)
                throw new InvalidOperationException("New children must be detached snapshots.");

            additions.Add(child);
        }

        var properties = type.GetProperties()
            .Where(p => !p.IsShadowProperty() && !p.IsKey() && !fk.Properties.Contains(p))
            .ToArray();

        foreach (var (entry, values) in updates)
        {
            if (!ReferenceEquals(entry.Entity, values))
                entry.CurrentValues.SetValues(properties.ToDictionary(
                    p => p.Name, p => p.GetGetter().GetClrValue(values)));
        }

        // Let the relationship configuration determine unlink vs. orphan deletion.
        if (remaining.Count > 0)
        {
            var accessor = navigation.GetCollectionAccessor()!;
            if (accessor.GetOrCreate(parent.Entity, false) is List<TChild> list)
                list.RemoveAll(remaining.ContainsKey);
            else
                foreach (var child in remaining.Keys)
                    accessor.Remove(parent.Entity, child);

            parent.DetectChanges();
        }

        foreach (var child in additions)
        {
            var copy = context.Entry(child).CurrentValues.ToObject();
            var entry = context.Entry(copy);
            for (var i = 0; i < fk.Properties.Count; i++)
                entry.Property(fk.Properties[i]).CurrentValue = parentKey[i];

            // Explicit Added also handles client-assigned Guid keys. EF fixes up the inverse.
            entry.State = EntityState.Added;
        }
    }

    private static void ValidateParent(IForeignKey fk, object?[] parentKey, object child)
    {
        for (var i = 0; i < fk.Properties.Count; i++)
        {
            var property = fk.Properties[i];
            if (property.IsShadowProperty())
                continue;

            var getter = property.GetGetter();
            // A missing non-key FK is supplied by the selected parent. Identifying
            // FKs must be present because they also participate in the lookup.
            if (!property.IsPrimaryKey() && getter.HasSentinelValue(child))
                continue;

            if (!property.GetKeyValueComparer().Equals(getter.GetClrValue(child), parentKey[i]))
                throw new ArgumentException("The child foreign key does not match the parent.", nameof(child));
        }
    }

    // EF key comparers handle converted keys, structural values and composite keys.
    private sealed class PrimaryKey : IEqualityComparer<object>
    {
        private readonly IReadOnlyList<IProperty> properties;

        public PrimaryKey(IEntityType type)
        {
            properties = type.FindPrimaryKey()?.Properties
                ?? throw new NotSupportedException("A primary key is required.");
            if (properties.Any(p => p.IsShadowProperty()))
                throw new NotSupportedException("A snapshot cannot supply shadow primary keys.");
        }

        public new bool Equals(object? x, object? y)
        {
            if (x == null || y == null)
                return x == y;

            foreach (var property in properties)
            {
                var getter = property.GetGetter();
                if (!property.GetKeyValueComparer().Equals(getter.GetClrValue(x), getter.GetClrValue(y)))
                    return false;
            }

            return true;
        }

        public int GetHashCode(object obj)
        {
            var hash = new HashCode();
            foreach (var property in properties)
            {
                var value = property.GetGetter().GetClrValue(obj);
                hash.Add(value == null ? 0 : property.GetKeyValueComparer().GetHashCode(value));
            }

            return hash.ToHashCode();
        }
    }
}
