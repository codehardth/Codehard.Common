using Codehard.Functional.EntityFramework.Interceptors;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Microsoft.EntityFrameworkCore;

public static class CodehardDbContextOptionsBuilderExtensions
{
    /// <summary>Call after UseSqlite, UseSqlServer or the equivalent provider configuration.</summary>
    public static DbContextOptionsBuilder AddOptionalTranslator(this DbContextOptionsBuilder optionsBuilder)
    {
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder)
            .AddOrUpdateExtension(new OptionQueryExtension());
        return optionsBuilder;
    }
}
