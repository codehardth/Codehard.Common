using System.Reflection;
using Codehard.Functional.EntityFramework.Monads;
using Codehard.Functional.EntityFramework.Tests.Entities;
using Codehard.Infrastructure.EntityFramework.Extensions;
using LanguageExt;
using LanguageExt.Common;
using LanguageExt.Traits;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using static LanguageExt.Prelude;
using EntityARepo =
    Codehard.Functional.EntityFramework.Tests.Repository<Codehard.Functional.EntityFramework.Tests.TestDbContext,
        Codehard.Functional.EntityFramework.Tests.Entities.EntityA>;

namespace Codehard.Functional.EntityFramework.Tests;

static class DbError
{
    public enum Code
    {
        NotFound = 1,
    }

    public static readonly Error NotFound =
        Error.New((int)Code.NotFound, "Not found");
}

static class Repository<TContext, TEntity>
    where TContext : DbContext
    where TEntity : class
{
    public static Db<TContext, List<TEntity>> List() =>
        Db<TContext>.LiftAsync((ctx, ct) => ctx.Set<TEntity>().ToListAsync(ct));

    public static Db<TContext, EntityEntry<TEntity>> Add(TEntity entity) =>
        Db<TContext>.LiftValueTask((ctx, ct) => ctx.AddAsync(entity, ct));

    public static K<Db<TContext>, TEntity> Get(object id) =>
        from entity in Db<TContext>.LiftValueTask((ctx, ct) => ctx.Set<TEntity>().FindAsync([id], ct))
        from _ in guard(notnull(entity), DbError.NotFound)
        select entity!;
}

public class DbMonadTests
{
    private static SqliteConnection CreateInMemoryDatabase()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        return connection;
    }

    [Fact]
    public async Task GetThenAddAndSavePersistsBothEntities()
    {
        // Arrange
        var assembly = Assembly.GetExecutingAssembly();
        await using var connection = CreateInMemoryDatabase();
        var options = new DbContextOptionsBuilder<TestDbContext>()
                      .UseSqlite(connection)
                      .Options;

        await using var context = new TestDbContext(
            options,
            builder => builder.ApplyConfigurationsFromAssemblyFor<TestDbContext>(assembly));
        await context.Database.EnsureCreatedAsync();

        var entityId = Guid.NewGuid();
        var entity = new EntityA
        {
            Id = entityId
        };

        context.Set<EntityA>().Add(entity);
        await context.SaveChangesAsync();

        var newId = Guid.NewGuid();
        var workflow =
            from original in EntityARepo.Get(entityId)
            from added in EntityARepo.Add(new EntityA { Id = newId })
            from saved in Db<TestDbContext>.Save()
            select (original.Id, added.Entity.Id);

        var io = workflow.Run(context);
        Assert.False(context.ChangeTracker.HasChanges());
        Assert.Equal((entityId, newId), await io.RunAsync());

        await using var fresh = new TestDbContext(
            options,
            builder => builder.ApplyConfigurationsFromAssemblyFor<TestDbContext>(assembly));
        var rows = await EntityARepo.List().Run(fresh).RunAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.Id == newId);
    }
}
