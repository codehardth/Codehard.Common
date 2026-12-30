using System.Collections;
using LanguageExt;

namespace Codehard.Functional.EntityFramework;

/// <summary>
/// Exposes an owner's <see cref="Seq{T}"/> as an EF Core collection navigation.
/// Each mutation writes a new sequence back to the owner.
/// </summary>
/// <remarks>
/// Map a private property returning this adapter and ignore the public sequence.
/// Create the adapter in the getter so a record copy binds to its own field.
/// Membership uses reference identity, even for records with value equality.
/// </remarks>
public sealed class SeqNavigation<T> : ICollection<T> where T : class
{
    private readonly Func<Seq<T>> read;
    private readonly Action<Seq<T>> write;

    /// <summary>Creates a view over one entity's current sequence.</summary>
    /// <param name="read">Reads the current sequence from this entity.</param>
    /// <param name="write">Replaces the sequence on the same entity.</param>
    public SeqNavigation(Func<Seq<T>> read, Action<Seq<T>> write)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(write);
        this.read = read;
        this.write = write;
    }

    /// <inheritdoc />
    public int Count => read().Count;

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <summary>Adds the entity unless the same instance is already present.</summary>
    public void Add(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var items = read();
        if (!items.Exists(x => ReferenceEquals(x, item)))
            write(items.Add(item));
    }

    /// <inheritdoc />
    public bool Contains(T item) => read().Exists(x => ReferenceEquals(x, item));

    /// <inheritdoc />
    public bool Remove(T item)
    {
        var items = read();
        var index = 0;
        foreach (var current in items)
        {
            if (ReferenceEquals(current, item))
            {
                write(items.Take(index).Concat(items.Skip(index + 1)).Strict());
                return true;
            }

            index++;
        }

        return false;
    }

    /// <inheritdoc />
    public void Clear() => write(Seq<T>.Empty);

    /// <inheritdoc />
    public void CopyTo(T[] array, int arrayIndex) => read().ToArray().CopyTo(array, arrayIndex);

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)read()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
