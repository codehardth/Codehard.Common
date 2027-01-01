# Codehard.Infrastructure

[Repository overview](https://github.com/codehardth/Codehard.Common/blob/main/README.md) · [Common](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Common/README.md) · [Functional](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Functional/README.md)

Use these .NET 10 packages to persist domain models with EF Core 10. Choose a database provider separately. The examples below use SQLite.

| NuGet package | Use it for |
| --- | --- |
| [Codehard.Infrastructure.EntityFramework](https://www.nuget.org/packages/Codehard.Infrastructure.EntityFramework/) · [source](https://github.com/codehardth/Codehard.Common/tree/main/src/Codehard.Infrastructure/Codehard.Infrastructure.EntityFramework) | Domain type mappings, repositories, domain event interceptors, record updates and design-time context factories. |
| [Codehard.Infrastructure.EntityFramework.Parser](https://www.nuget.org/packages/Codehard.Infrastructure.EntityFramework.Parser/) · [source](https://github.com/codehardth/Codehard.Common/tree/main/src/Codehard.Infrastructure/Codehard.Infrastructure.EntityFramework.Parser) | A design-time factory that reads the connection string from `--connection` or `-c`. It brings in the EF package above. |

For deferred `Db<TContext, A>` operations, see [Compose EF Core operations](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Functional/README.md#compose-ef-core-operations). For LanguageExt `Option<T>` columns and `Seq<T>` collections, see [Map Option and Seq in EF Core](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Functional/README.md#map-option-and-seq-in-ef-core).

## Save a record edit

In a .NET 10 console project, install the EF integration and provider.

```sh
dotnet add package Codehard.Infrastructure.EntityFramework --version 4.0.0-preview.4
dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version 10.0.16
```

Run this as `Program.cs`. Keeping the connection open preserves the in-memory SQLite database between queries. Clearing the tracker after seeding simulates a separate read.

```csharp
using System;
using Codehard.Infrastructure.EntityFramework.Extensions;
using Microsoft.EntityFrameworkCore;

var options = new DbContextOptionsBuilder<ShopContext>()
    .UseSqlite("Data Source=:memory:")
    .Options;
await using var db = new ShopContext(options);
await db.Database.OpenConnectionAsync();
await db.Database.EnsureCreatedAsync();

db.Add(new Order(1, "Draft"));
await db.SaveChangesAsync();
db.ChangeTracker.Clear();

var before = await db.Orders.AsNoTracking().SingleAsync();
var after = before with { Description = "Confirmed" };
db.ApplyScalarChanges(before, after);
await db.SaveChangesAsync();

var saved = await db.Orders.AsNoTracking().SingleAsync();
Console.WriteLine($"{before.Description} -> {saved.Description}"); // Draft -> Confirmed

public sealed record Order(int Id, string Description);

public sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
}
```

`ApplyScalarChanges` takes two complete snapshots with the same primary key. It uses the original values as the concurrency baseline for detached records. If the original is tracked, EF updates that instance in place. Use the returned entry's `Entity` for the next edit. Primary keys cannot change. Alternate keys can change only on a tracked root that has not been saved yet.

## Choose the right operation

| Intent | Operation | Important detail |
| --- | --- | --- |
| Insert a graph | `db.Add(order)` | Use foreign keys or tracked references for existing related rows. |
| Edit a record | `db.ApplyScalarChanges(before, after)` | Saves scalars, complex properties and owned references. Include every value. A partial record overwrites stored values, and a null owned or complex value clears them. |
| Replace a one-to-many collection | `db.Entry(order).Collection(x => x.Lines).ReplaceChildren(lines)` | Load the full collection on a tracked parent and pass the entire desired membership. |
| Delete an order | `db.Remove(order)` | Call `SaveChangesAsync` to persist the change. |

**An empty replacement unlinks every child.** A filtered `Include` can appear loaded while omitting rows. Use an unfiltered collection and check the relationship's orphan behavior. The [change tracking guide](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Infrastructure/Codehard.Infrastructure.EntityFramework/CHANGE_TRACKING.md) explains key matching, concurrency and replacing children in the same save.

## Map a money value

For a model with a [Money](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Common/Codehard.Common.DomainModel/Types/Money.cs) property, import `Codehard.Infrastructure.EntityFramework.Extensions` and call `modelBuilder.Entity<Product>().MapMoneyPropertiesToOwnedEntity()` in `OnModelCreating`. The helper maps `Amount` and stores `Currency` as a string using `OwnsOne`. See the [mapping tests](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Infrastructure/Codehard.Infrastructure.EntityFramework.Tests/MoneyTypeTests.cs).

`ApplyScalarChanges` and `ReplaceChildren` save `Money` with the rest of the record, so one edit can change a price and keep the previous one.

```csharp
var after = before with { WasPrice = before.Price, Price = new Money(150m, Currency.Thb) };
db.ApplyScalarChanges(before, after);
await db.SaveChangesAsync();
```

Setting an optional `Money` to null clears its columns. Collections mapped with `OwnsMany` are not included.

## Configure a design-time factory

Add `Codehard.Infrastructure.EntityFramework.Parser`, `Microsoft.EntityFrameworkCore.Design` and the `dotnet-ef` tool for migrations. Use matching EF Core 10 versions for the provider, design package and tool. With the `ShopContext` above, put this factory in a separate file.

```csharp
using Codehard.Infrastructure.EntityFramework;
using Codehard.Infrastructure.EntityFramework.Parser;
using Microsoft.EntityFrameworkCore;

public sealed class ShopFactory : DesignTimeDbContextBaseWithParser<ShopContext>
{
    protected override void ConfigureOptions(
        DbContextOptionsBuilder<ShopContext> builder,
        MigrationOptions options) =>
        builder.UseSqlite(options.ConnectionString);
}
```

From the project directory, pass the factory arguments after `--`. The [base factory](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Infrastructure/Codehard.Infrastructure.EntityFramework/DesignTimeDbContextBase.cs) creates the context through its public `DbContextOptions<ShopContext>` constructor.

```sh
dotnet ef dbcontext info --context ShopContext -- --connection "Data Source=shop.db"
```

## Run the tests

From the repository root, target the test project directly. The [area solution](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Infrastructure/Codehard.Infrastructure.sln) omits it, while CI runs it through the core solution.

```sh
dotnet test src/Codehard.Infrastructure/Codehard.Infrastructure.EntityFramework.Tests
```
