using LanguageExt;
using LanguageExt.UnsafeValueAccess;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Nullable scalar access for reference-valued LanguageExt options.</summary>
public static class OptionReferenceExtensions
{
    /// <summary>Returns the contained reference or null for None, including in mapped EF queries.</summary>
    public static A? ToNullable<A>(this Option<A> option) where A : class
        => option.ValueUnsafe();
}
