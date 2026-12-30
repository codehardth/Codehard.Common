using System.Linq.Expressions;
using Codehard.Functional.EntityFramework.Visitors;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Codehard.Functional.EntityFramework.Interceptors;

// EF has already parameterized captured Option<T> values at interception time.
// The preprocessor has access to RegisterRuntimeParameter, so we can unwrap
// those values per execution without embedding the first value in a cached query.
internal sealed class OptionQueryExtension : IDbContextOptionsExtension
{
    public DbContextOptionsExtensionInfo Info => new ExtensionInfo(this);
    public void Validate(IDbContextOptions options) { }

    public void ApplyServices(IServiceCollection services)
    {
#pragma warning disable EF1001 // See OptionQueryCompiler.
        Decorate<IQueryCompiler>(services, (_, inner) => new OptionQueryCompiler(inner));
#pragma warning restore EF1001
        Decorate<IQueryTranslationPreprocessorFactory>(services, (sp, inner) =>
            new Factory(inner, sp.GetRequiredService<QueryTranslationPreprocessorDependencies>()));
    }

    private static void Decorate<T>(IServiceCollection services, Func<IServiceProvider, T, T> wrap)
        where T : class
    {
        var original = services.LastOrDefault(s => s.ServiceType == typeof(T))
            ?? throw new InvalidOperationException("Configure the EF Core provider before AddOptionalTranslator().");
        services.AddScoped<T>(sp =>
        {
            var inner = original.ImplementationInstance ?? original.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
            return wrap(sp, (T)inner);
        });
    }

    private sealed class ExtensionInfo : DbContextOptionsExtensionInfo
    {
        public ExtensionInfo(OptionQueryExtension extension) : base(extension) { }
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => "OptionQueries ";
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
            => debugInfo["Codehard:OptionQueries"] = "1";
    }

    private sealed class Factory : IQueryTranslationPreprocessorFactory
    {
        private readonly IQueryTranslationPreprocessorFactory inner;
        private readonly QueryTranslationPreprocessorDependencies dependencies;

        public Factory(IQueryTranslationPreprocessorFactory inner, QueryTranslationPreprocessorDependencies dependencies)
            => (this.inner, this.dependencies) = (inner, dependencies);

        public QueryTranslationPreprocessor Create(QueryCompilationContext context)
            => new Preprocessor(dependencies, context, inner.Create(context));
    }

    private sealed class Preprocessor : QueryTranslationPreprocessor
    {
        private readonly QueryTranslationPreprocessor inner;

        public Preprocessor(QueryTranslationPreprocessorDependencies dependencies,
            QueryCompilationContext context, QueryTranslationPreprocessor inner)
            : base(dependencies, context) => this.inner = inner;

        public override Expression Process(Expression query)
        {
            var composed = new OptionProjectionVisitor(QueryCompilationContext.Model).Visit(query);
            return inner.Process(new OptionExpressionVisitor(QueryCompilationContext).Visit(composed));
        }
    }
}
