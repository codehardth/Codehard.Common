using System.Reflection;
using Codehard.Functional.EntityFramework.Tests.Entities;
using Codehard.Infrastructure.EntityFramework.Extensions;
using LanguageExt;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Tests;

public class FunctionalDbContextTests
{
    private static SqliteConnection CreateInMemoryDatabase()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        return connection;
    }

    [Fact]
    public async Task EffectsSaveAndFindAnEntityInAFreshContext()
    {
        await using var connection = CreateInMemoryDatabase();
        var assembly = Assembly.GetExecutingAssembly();
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(connection)
            .Options;

        TestDbContext OpenContext() => new(
            options,
            builder => builder.ApplyConfigurationsFromAssemblyFor<TestDbContext>(assembly));

        var entity = new EntityA { Id = Guid.NewGuid() };
        await using (var writer = OpenContext())
        {
            await writer.Database.EnsureCreatedAsync();
            var save = writer.AddEff(entity).Bind(_ => writer.SaveChangesAsyncEff());

            Assert.False(writer.ChangeTracker.HasChanges());
            Assert.Equal(1, (await save.RunAsync()).ThrowIfFail());
        }

        await using var reader = OpenContext();
        var found = (await reader.FindAsyncEff<EntityA>(entity.Id).RunAsync()).ThrowIfFail();
        var missing = (await reader.FindAsyncEff<EntityA>(Guid.NewGuid()).RunAsync()).ThrowIfFail();

        Assert.Equal(entity.Id, found.IfNone(() => throw new Exception("Entity not found")).Id);
        Assert.True(missing.IsNone);
    }
}
