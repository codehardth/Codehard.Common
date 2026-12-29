using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Codehard.Infrastructure.EntityFramework.Extensions;

/// <summary>Applies record snapshots without inferring changes to an entire entity graph.</summary>
public static class ChangeTrackingExtensions
{
    /// <summary>
    /// Applies scalar values, complex properties and owned references for the same entity.
    /// A tracked original is updated in place. For two detached snapshots the modified
    /// root and its owned references are tracked against the original baseline.
    /// </summary>
    /// <remarks>
    /// Use Add for new graphs and Remove for deletes. For successive edits pass the
    /// returned entry's Entity as the original. Supply complete value snapshots. Null clears
    /// an optional owned reference or complex value. Collections require explicit replacement.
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
            ApplyValues(before, after);
            return before;
        }

        if (!before.IsKeySet || !after.IsKeySet)
            throw new InvalidOperationException("Use Add for a new entity with an unset key.");

        if (after.State is EntityState.Added or EntityState.Deleted)
            throw new InvalidOperationException("Cannot apply a detached baseline to an added or deleted entity.");

        if (after.State == EntityState.Detached)
        {
            if (HasShadowConcurrencyToken(before.Metadata))
                throw new NotSupportedException("Shadow concurrency tokens require a tracked original.");

            // EF needs the original presence of optional objects as well as their values.
            // Keep the supplied modified root as the tracked instance for repeated edits.
            EntityEntry? desired = null;
            if (OwnedReferences(before.Metadata).Any() || before.Metadata.GetComplexProperties().Any())
            {
                desired = context.Entry(after.CurrentValues.ToObject());
                CopyOwnedReferences(desired, after);
                CopyComplexProperties(after, before);
                CopyOwnedReferences(after, before);
            }

            TrackSnapshot(after, EntityState.Unchanged);
            after.OriginalValues.SetValues(original);
            if (desired != null)
                ApplyValues(after, desired);
        }

        return after;
    }

    /// <summary>
    /// Reconciles a fully loaded one-to-many collection with a complete desired snapshot.
    /// Matches use the mapped primary key. Missing children are unlinked according to EF's
    /// relationship rules. Both matched and inserted children include complex properties and
    /// owned references. Other navigations are not traversed.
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

        foreach (var (entry, values) in updates)
            ApplyValues(entry, context.Entry(values), fk);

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
            var source = context.Entry(child);
            var entry = context.Entry(source.CurrentValues.ToObject());
            for (var i = 0; i < fk.Properties.Count; i++)
                entry.Property(fk.Properties[i]).CurrentValue = parentKey[i];

            // Explicit Added also handles client-assigned Guid keys. EF fixes up the inverse.
            CopyOwnedReferences(entry, source);
            TrackSnapshot(entry, EntityState.Added);
        }
    }

    private static IEnumerable<INavigation> OwnedReferences(IEntityType type) =>
        type.GetNavigations().Where(n => n.ForeignKey.IsOwnership && !n.IsOnDependent && !n.IsCollection);

    private static bool HasShadowConcurrencyToken(IEntityType type) =>
        type.GetProperties().Any(p => p.IsShadowProperty() && p.IsConcurrencyToken)
        || OwnedReferences(type).Any(n => HasShadowConcurrencyToken(n.TargetEntityType));

    // Walk only owner-to-dependent references. Attaching the full graph would also
    // bring ordinary navigations shared by shallow record copies into the tracker.
    private static void TrackSnapshot(EntityEntry entry, EntityState state)
    {
        entry.State = state;
        foreach (var navigation in OwnedReferences(entry.Metadata))
            if (entry.Reference(navigation).TargetEntry is { } owned)
                TrackSnapshot(owned, state);
    }

    private static void CopyOwnedReferences(EntityEntry target, EntityEntry source)
    {
        foreach (var navigation in OwnedReferences(target.Metadata))
        {
            var desired = source.Reference(navigation).TargetEntry;
            var reference = target.Reference(navigation);
            reference.CurrentValue = desired?.CurrentValues.ToObject();
            if (desired != null)
                CopyOwnedReferences(reference.TargetEntry!, desired);
        }
    }

    private static void CopyComplexProperties(EntityEntry target, EntityEntry source)
    {
        // Assign whole complex values so nested members with identical names and
        // optional null transitions do not rely on a flattened scalar dictionary.
        foreach (var complex in target.Metadata.GetComplexProperties())
            target.ComplexProperty(complex.Name).CurrentValue = source.ComplexProperty(complex.Name).CurrentValue;
    }

    private static void ApplyValues(EntityEntry target, EntityEntry source, IForeignKey? owner = null)
    {
        if (ReferenceEquals(target.Entity, source.Entity))
            return;

        foreach (var property in target.Metadata.GetProperties())
        {
            if (property.IsShadowProperty() || property.IsKey() || owner?.Properties.Contains(property) == true)
                continue;

            target.Property(property).CurrentValue = source.Property(property).CurrentValue;
        }

        CopyComplexProperties(target, source);
        foreach (var navigation in OwnedReferences(target.Metadata))
        {
            var reference = target.Reference(navigation);
            var desired = source.Reference(navigation).TargetEntry;
            if (desired == null)
            {
                reference.CurrentValue = null;
            }
            else if (reference.TargetEntry is { } existing)
            {
                ApplyValues(existing, desired, navigation.ForeignKey);
            }
            else
            {
                reference.CurrentValue = desired.CurrentValues.ToObject();
                ApplyValues(reference.TargetEntry!, desired, navigation.ForeignKey);
            }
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
