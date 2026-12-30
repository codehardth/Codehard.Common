using System.Reflection;
using Codehard.Functional.EntityFramework.Tests.MigrationDomain;
using LanguageExt;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Codehard.Functional.EntityFramework.Tests
{
    public sealed class SeqNavigationMigrationTests
    {
        [Fact]
        public void NavigationStoresSequenceIdentityAsStrings()
        {
            using var db = new SeqMigrationContext();
            var navigation = db.Model.FindEntityType(typeof(Order))!.FindNavigation("LinesNavigation")!;

            Assert.Equal(nameof(Order.Lines), Assert.IsType<string>(navigation["Codehard:SeqProperty"]));
            Assert.Equal(typeof(Order).FullName, Assert.IsType<string>(navigation["Codehard:SeqDeclaringType"]));
        }

        [Fact]
        public void ScaffoldedMigrationAndSnapshotCompileOutsideTheEntityNamespace()
        {
            using var db = new SeqMigrationContext();
            var services = new ServiceCollection();
            services.AddDbContextDesignTimeServices(db);

            // Discover the provider's design services the same way the EF tools do.
            var provider = Assembly.Load(db.Database.ProviderName!);
            var registration = provider.GetCustomAttribute<DesignTimeProviderServicesAttribute>()!;
            var providerServices = provider.GetType(registration.TypeName, throwOnError: true)!;
            ((IDesignTimeServices)Activator.CreateInstance(providerServices)!).ConfigureDesignTimeServices(services);
            services.AddEntityFrameworkDesignTimeServices();

            using var design = services.BuildServiceProvider();
            var migration = design.GetRequiredService<IMigrationsScaffolder>()
                .ScaffoldMigration("Initial", typeof(SeqMigrationContext).Namespace!, "Migrations", "C#");
            Assert.Contains("Codehard:SeqDeclaringType", migration.MetadataCode);
            Assert.Contains("Codehard:SeqDeclaringType", migration.SnapshotCode);

            // Compile the generated files verbatim. Importing the domain namespace here
            // would mask unresolved typeof(Order) expressions in the designer and snapshot.
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Append(typeof(SeqMigrationContext).Assembly.Location)
                .Distinct()
                .Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("GeneratedMigrations",
                [
                    CSharpSyntaxTree.ParseText(migration.MigrationCode, path: "Initial.cs"),
                    CSharpSyntaxTree.ParseText(migration.MetadataCode, path: "Initial.Designer.cs"),
                    CSharpSyntaxTree.ParseText(migration.SnapshotCode, path: "ModelSnapshot.cs")
                ],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using var output = new MemoryStream();
            var result = compilation.Emit(output);
            Assert.True(result.Success, string.Join(Environment.NewLine,
                result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        }
    }

    public sealed class SeqMigrationContext : Microsoft.EntityFrameworkCore.DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite("Data Source=:memory:");

        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Order>().HasManySeq(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
    }
}

namespace Codehard.Functional.EntityFramework.Tests.MigrationDomain
{
    public sealed class Order
    {
        private Seq<Line> lines = Seq<Line>.Empty;
        public int Id { get; set; }
        public Seq<Line> Lines => lines;
        private ICollection<Line> LinesNavigation => new SeqNavigation<Line>(() => lines, xs => lines = xs);
    }

    public sealed class Line
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
    }
}
