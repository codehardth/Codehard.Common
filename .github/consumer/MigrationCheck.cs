using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations.Design;

namespace Consumer;

internal static class MigrationCheck
{
    public static void Run(ShopContext db)
    {
        var services = new ServiceCollection();
        services.AddDbContextDesignTimeServices(db);
        var provider = Assembly.Load(db.Database.ProviderName!);
        var registration = provider.GetCustomAttribute<DesignTimeProviderServicesAttribute>()!;
        var type = provider.GetType(registration.TypeName, throwOnError: true)!;
        ((IDesignTimeServices)Activator.CreateInstance(type)!).ConfigureDesignTimeServices(services);
        services.AddEntityFrameworkDesignTimeServices();

        using var design = services.BuildServiceProvider();
        var migration = design.GetRequiredService<IMigrationsScaffolder>()
            .ScaffoldMigration("Initial", "Consumer", "Migrations", "C#");
        if (!migration.SnapshotCode.Contains("Codehard:SeqDeclaringType"))
            throw new InvalidOperationException("Snapshot has no Seq mapping");

        // The second build compiles the generated files in the temporary app.
        File.WriteAllText("Initial.cs", migration.MigrationCode);
        File.WriteAllText("Initial.Designer.cs", migration.MetadataCode);
        File.WriteAllText("ModelSnapshot.cs", migration.SnapshotCode);
    }
}
