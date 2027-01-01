using Codehard.Functional.EntityFramework.Interceptors;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Microsoft.EntityFrameworkCore;

public static class CodehardDbContextOptionsBuilderExtensions
{
    /// <summary>Translate predicates, aggregates and entity membership over HasManySeq navigations using the EF provider.</summary>
    public static DbContextOptionsBuilder AddSeqTranslator(this DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        return optionsBuilder.AddInterceptors(SeqQueryInterceptor.Instance);
    }

    /// <summary>Call after UseSqlite, UseSqlServer or the equivalent provider configuration.</summary>
    public static DbContextOptionsBuilder AddOptionalTranslator(this DbContextOptionsBuilder optionsBuilder)
    {
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder)
            .AddOrUpdateExtension(new OptionQueryExtension());
        return optionsBuilder;
    }
}
