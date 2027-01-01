# Codehard.Functional

[Repository overview](../../README.md) · [Common](../Codehard.Common/README.md) · [Infrastructure](../Codehard.Infrastructure/README.md)

Use `Option<T>` for a value that may be absent, `Fin<T>` for a completed operation that can fail and `Eff<T>` for work you want to run later. The 4.x preview targets .NET 10 and LanguageExt.Core 5.0.0-beta-78.

| NuGet package | Where to start |
| --- | --- |
| [Codehard.Functional](https://www.nuget.org/packages/Codehard.Functional/) · [source](Codehard.Functional/) | Read a sequence with `FirstOrNone` or `SingleOrNoneEff` and build filters with `WhereOptional`. |
| [Codehard.Functional.AspNetCore](https://www.nuget.org/packages/Codehard.Functional.AspNetCore/) · [source](Codehard.Functional.AspNetCore/) | Execute an effect with `RunToResultAsync`, stream a response with `RunToStreamingResultAsync` or map a `Fin<T>` with `MatchToResult`. |
| [Codehard.Functional.EntityFramework](https://www.nuget.org/packages/Codehard.Functional.EntityFramework/) · [source](Codehard.Functional.EntityFramework/) | Query `Option<T>` properties, map `Seq<T>` collections, wrap EF calls in effects or compose `Db<TContext, A>` workflows. |
| [Codehard.Functional.Logger](https://www.nuget.org/packages/Codehard.Functional.Logger/) · [source](Codehard.Functional.Logger/) | Wrap an effect with `WithLog` or log an existing failure with `LogIfFail`. |
| [Codehard.Functional.MediatR](https://www.nuget.org/packages/Codehard.Functional.MediatR/) · [source](Codehard.Functional.MediatR/) | Return `Fin<T>` from handlers and call them via `SendCommandEff` or `SendQueryEff`. |
| [Codehard.Functional.MassTransit](https://www.nuget.org/packages/Codehard.Functional.MassTransit/) · [source](Codehard.Functional.MassTransit/) | Publish with `PublishAsEff` or convert a success/fault response task with `ToEff`. |
| [Codehard.Functional.Marten](https://www.nuget.org/packages/Codehard.Functional.Marten/) · [source](Codehard.Functional.Marten/) | Query documents with `SingleOrNoneEff` and persist session changes with `SaveChangesEff`. |
| [Codehard.Functional.FSharp](https://www.nuget.org/packages/Codehard.Functional.FSharp/) · [source](Codehard.Functional.FSharp/) | Convert an F# result with `ToFin` or `ToEff` by supplying an error mapper. |

## Design principles

- Keep domain decisions pure. Use `Option<T>` for expected absence and `Fin<T>` when a calculation can fail.
- Return `Eff<T>` or `Db<TContext, T>` from operations that the caller needs to compose. Use `Map` for a pure transformation and LINQ `from` clauses to sequence dependent steps.
- Run the composed workflow where the application owns the resources, such as `Program.cs` or a controller action. That caller supplies the context and cancellation token and decides how to present the result.

## Compose a lookup before running it

A score file can be empty or contain one integer. Zero is a valid score. Extra lines indicate a data error.

In a .NET 10 console project, install the package and create a sample file.

```sh
dotnet add package Codehard.Functional --version 4.0.0-preview.3
echo 0 > score.txt
```

Put this in `Program.cs` and run `dotnet run` from the project directory.

```csharp
using System;
using System.IO;
using System.Linq;
using LanguageExt;
using LanguageExt.Common;
using static LanguageExt.Prelude;

static Fin<int> ParseScore(string text) =>
    int.TryParse(text, out var score)
        ? Fin.Succ(score)
        : Fin.Fail<int>(Error.New("Expected an integer score."));

static Eff<Option<int>> LoadScore(string path) =>
    from lines in liftEff(() => File.ReadAllLines(path))
    from line in lines.SingleOrNoneEff()
    from score in line.Traverse(ParseScore).As().ToEff()
    select score;

var report = LoadScore("score.txt").Map(score =>
    score.Match(Some: n => $"Score: {n}", None: () => "No score"));

Fin<string> result = report.Run();
Console.WriteLine(result);
```

`ParseScore` is a pure function. `Traverse` skips it for an empty file and propagates a parse failure for an invalid line. `ToEff()` lets the lookup compose that result with the file read.

`LoadScore` returns an `Eff<Option<int>>`. Building `report` adds the display logic. Only `report.Run()` opens the file.

| Input | Result |
| --- | --- |
| Empty file | `Succ(No score)` |
| One line containing `0` | `Succ(Score: 0)` |
| Two or more lines | Failure from `SingleOrNoneEff` |
| A single line containing `abc` | `Fail(Expected an integer score.)` |
| Missing or unreadable file | File I/O failure |

For an in-memory sequence where only the first item matters, [FirstOrNone](Codehard.Functional.Tests/FirstOrNoneTests.cs) returns an `Option<T>` directly.

## Return an MVC result

In an ASP.NET Core app with `Codehard.Functional.AspNetCore`, register your implementation of `IScoreService` with dependency injection. The service builds the lookup. The action runs it with the request token and maps the result to HTTP.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Codehard.Functional.AspNetCore;
using LanguageExt;
using Microsoft.AspNetCore.Mvc;

public interface IScoreService
{
    Eff<Option<int>> GetScore(int id);
}

public sealed class ScoresController(IScoreService service) : ControllerBase
{
    [HttpGet("/scores/{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        return await service.GetScore(id).RunToResultAsync(cancellationToken: ct);
    }
}
```

`None` returns HTTP 404. `Some(0)` returns HTTP 200 with the JSON number `0`, without an Option wrapper. A plain `Eff<T>` uses the same call. If you already have a `Fin<T>`, use `MatchToResult()`, which applies the same rules.

### Choose the HTTP status of a failure

A failure returns HTTP 500 unless it carries an explicit status. The numeric code of `Error.New(409, "...")` is a domain code and does not set the status.

- Use `effect.MapFailToConflict("...")` or another `MapFailTo` helper when every failure at that point has the same meaning.
- Use a guard such as `GuardWithNotFound(...)` or an `HttpResultError` when one step knows its status.
- Implement `IHttpErrorMapper` to translate domain codes in one place.

```csharp
using Codehard.Functional.AspNetCore;
using LanguageExt.Common;
using Microsoft.AspNetCore.Mvc;

public sealed class ScoreErrorMapper : IHttpErrorMapper
{
    public IActionResult? Map(Error error) => error.Code switch
    {
        10001 => new ConflictResult(),
        _ => null // HTTP 500
    };
}
```

Pass the mapper to the runner, for example `effect.RunToResultAsync(errorMapper, cancellationToken: ct)`. An explicit `HttpResultError` bypasses the mapper.

### Stream a response

`RunToResult` and `RunToResultAsync` dispose their `EnvIO` before MVC writes the response, so a resource acquired with `use()` is already closed. Use `RunToStreamingResultAsync` when the action result still needs it.

```csharp
using System.Threading.Tasks;
using Codehard.Functional.AspNetCore;
using LanguageExt;
using Microsoft.AspNetCore.Mvc;

public interface IExportService
{
    Eff<IActionResult> ExportScores();
}

public sealed class ExportsController(IExportService service) : ControllerBase
{
    [HttpGet("/scores/export")]
    public Task<IActionResult> Export() =>
        service.ExportScores().RunToStreamingResultAsync(HttpContext);
}
```

Resources stay open until the response finishes, and a client disconnect cancels the effect. MVC already disposes the stream of a `FileStreamResult`, so do not register that same stream with `use()`. Keep unrelated transactions and connections out of this longer scope. See the [streaming tests](Codehard.Functional.AspNetCore.Tests/StreamingResultTests.cs).

### Upgrade an MVC app to preview.3

These changes compile without a warning. Check for them before upgrading.

1. `Error.New(404, "...")` and `errors.Flatten(400)` now return HTTP 500. Use `MapFailToNotFound()`, `errors.Flatten(HttpStatusCode.BadRequest)` or an `IHttpErrorMapper`.
2. An `Eff<Option<T>>` now returns the inner value, or HTTP 404 for `None`. Update clients that read `isSome` or `case` from the previous JSON.

## Compose EF Core operations

Add `Codehard.Functional.EntityFramework` to the [SQLite example](../Codehard.Infrastructure/README.md#save-a-record-edit). Keep its `Order` and `ShopContext` types. In `OrderWorkflows.cs`, define the write and read workflows.

```csharp
using System.Collections.Generic;
using Codehard.Functional.EntityFramework.Monads;
using LanguageExt;
using ShopDb = Codehard.Functional.EntityFramework.Monads.Db<ShopContext>;

public static class OrderWorkflows
{
    public static Db<ShopContext, int> CreateOrder(string description) =>
        from added in ShopDb.Add(new Order(0, description))
        from _ in ShopDb.Save()
        select added.Entity.Id;

    public static Db<ShopContext, Option<Order>> GetOrder(int id) =>
        ShopDb.Find<Order>(id);

    public static Db<ShopContext, List<Order>> Drafts() =>
        ShopDb.Query<Order>()
            .Where(order => order.Description == "Draft")
            .ToListDb();
}
```

In `Program.cs`, keep the database setup through `EnsureCreatedAsync()`. Replace the seeding and editing statements with the following code. Import `Codehard.Functional.EntityFramework.Monads` and `LanguageExt` at the top of the file.

```csharp
var workflow = OrderWorkflows.CreateOrder("Draft");
var io = workflow.Run(db);

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
using var env = EnvIO.New(token: cts.Token);
var orderId = await io.RunAsync(env);
Console.WriteLine(orderId); // 1 in a fresh database
```

`Run(db)` supplies the context and returns `IO<int>`. The first change to the tracker happens during `RunAsync(env)`. EF generates the key on save, so the final `select` reads it after `Save()` succeeds. `Add` captures the supplied entity. Call `CreateOrder` again for a fresh entity on each insert.

### Use EF operators in a workflow

Use `With` for EF operators that take and return an `IQueryable`. For example, this workflow reads a page of orders without tracking them. Import `Microsoft.EntityFrameworkCore` and `System.Linq` and add this method to `OrderWorkflows`.

```csharp
public static Db<ShopContext, List<Order>> DraftPage(int offset) =>
    ShopDb.Query<Order>()
        .Where(order => order.Description == "Draft")
        .With(q => q.AsNoTracking().OrderBy(order => order.Id).Skip(offset).Take(20))
        .ToListDb();
```

Each run calls the delegate on the supplied context. Compose the supplied query and leave materialization to `ToListDb()`, which calls EF's `ToListAsync` with the current IO cancellation token. The delegate can also change the element type with `Select`, or load a [mapped Seq navigation](Codehard.Functional.EntityFramework/SeqNavigation.md) with `.With(q => q.IncludeSeq(o => o.Lines))`. For scalar operations such as `CountAsync`, use `ShopDb.LiftAsync((ctx, ct) => ctx.Orders.CountAsync(ct))`.

### Tracking and lookup behavior

- `Query` follows the context's tracking settings. EF tracks entities by default, so edits to a loaded entity are included in the next `Save()` on that context. Use `.With(q => q.AsNoTracking())` for read-only results.
- `Find` checks tracked entities first. After `Remove(order)` marks an existing tracked order as deleted, `Find` still returns `Some(order)` until the deletion is saved. A missing row returns `None`. Invalid keys and database failures propagate.
- `Find` copies the key array when you build the workflow. For composite keys, pass values in model order, e.g. `ShopDb.Find<Line>(orderId, lineNumber)`. The predicate `.Where(o => o.Id == id)` reads the captured variable `id` at execution time. Reassigning it before a later run changes that query.

Use a context scoped to the unit of work. `Save()` persists **all pending changes** on that context. Without a transaction around the workflow, recovering from an error does not undo earlier saves. See the [workflow tests](Codehard.Functional.EntityFramework.Tests/DbMonadTests.cs), [operation tests](Codehard.Functional.EntityFramework.Tests/DbOperationsTests.cs) and [cancellation tests](Codehard.Functional.EntityFramework.Tests/DbMonadRegressionTests.cs).

### Commit multiple saves together

For a relational provider, wrap the complete workflow once with `InTransaction()`. Each call to `CreateOrder` above saves an order to get its generated ID. Both saves below commit together. If the second fails, the transaction rolls back the first as well.

```csharp
var pair =
    from firstId in OrderWorkflows.CreateOrder("First")
    from secondId in OrderWorkflows.CreateOrder("Second")
    select (firstId, secondId);

var ids = await pair.InTransaction().Run(db).RunAsync(env);
```

`ShopDb.Transaction(pair)` is the static form. Both forms use the provider's default isolation unless you specify a level, for example `pair.InTransaction(System.Data.IsolationLevel.Serializable)`. The context and transaction must support that isolation level.

- **Execution.** Each IO run begins a fresh transaction and uses the same context, IO environment and cancellation token for the body. Keep `Save()` explicit. An unsaved change stays in the tracker. Only writes on the participating connection and transaction are covered.
- **Failure.** An unhandled `Db.Fail`, an exception or cancellation before commit triggers rollback with an uncancelled token. Apply `Catch` or `|` outside `InTransaction()` to recover after rollback. Recovery inside the workflow turns the result into a success and permits commit. Returning `None` or a failure encoded as an ordinary value also counts as success.
- **Ownership.** The wrapper disposes its transaction and leaves the context to you. It rejects an active EF, enlisted or ambient transaction. If your caller manages a transaction, run the unwrapped workflow on that context. Compose inner operations without additional transaction wrappers.
- **After rollback.** EF can retain tracked objects, generated keys and pending changes. Discard the failed context and build fresh entities for another attempt. A failure during commit can leave the outcome unknown. The helper never retries. With a [retrying execution strategy](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency#execution-strategies-and-transactions), manage the entire unit of work at the application boundary.
- **External effects.** The Infrastructure `DomainEventInterceptor` runs its processors in the active EF transaction when one exists. An HTTP request or event already published by a save callback cannot be rolled back. Use an outbox for reliable publication.

The [transaction tests](Codehard.Functional.EntityFramework.Tests/DbTransactionTests.cs) run on SQLite by default. To run the same suite on a server, set `DB_TRANSACTION_TEST_PROVIDER` to `PostgreSQL` or `SqlServer` and `DB_TRANSACTION_TEST_CONNECTION` to a dedicated disposable test database connection string. The tests call `EnsureCreatedAsync` and write rows with a distinct batch ID per test.

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests --filter FullyQualifiedName~DbTransactionTests
```

### Compose a database workflow with Eff

Use `ToEff(db)` when the next step returns an `Eff`. For example, given a notification function that accepts a saved order ID, put the transaction around the database work only.

```csharp
static Eff<int> PlaceOrder(ShopContext db, string description, Func<int, Eff<Unit>> sendNotification) =>
    from id in OrderWorkflows.CreateOrder(description).InTransaction().ToEff(db)
    from _ in sendNotification(id)
    select id;

// Stand-in for the application's notification service.
static Eff<Unit> Notify(int id) => Eff<Unit>.LiftIO(IO.lift(() =>
{
    Console.WriteLine($"Order {id} committed");
    return Prelude.unit;
}));

Fin<int> result = await PlaceOrder(db, "Lunch", Notify).RunAsync(env);
```

The notification runs after commit. A database failure skips it. A notification failure returns a failed `Fin<int>` and leaves the order committed. Retrying the whole operation could create a second order. For reliable delivery, save an outbox entry in the same transaction as the order.

### Lift into a generic MonadIO target

Import `LanguageExt.Traits` for `K` and `MonadIO`. Use `Db<TContext>.LiftDb<M, A>` when the caller chooses the target monad. It accepts both a concrete workflow and its `K<Db<TContext>, A>` representation.

```csharp
static K<M, int> SaveOrder<M>(ShopContext db, string description)
    where M : MonadIO<M> =>
    Db<ShopContext>.LiftDb<M, int>(OrderWorkflows.CreateOrder(description).InTransaction(), db);

K<Eff, int> save = SaveOrder<Eff>(db, "Dinner");
Fin<int> dinner = await save.As().RunAsync(env);
```

`ToEff(db)` is shorthand for `Db<TContext>.LiftDb<Eff, A>(workflow, db).As()`. Both forms supply the context and lift the deferred IO into the target monad. They use the execution environment's cancellation token. Keep the caller-owned context alive through execution. Neither helper starts a transaction or calls `Save()` on its own.

### Migrate from generated DbContext wrappers

If you explicitly enabled `EffDbContextGenerator`, remove the analyzer registration and keep a normal reference to `Codehard.Functional.EntityFramework`. The generator has been removed. Projects using only the standard NuGet reference already use the runtime API.

Use `Db<TContext, A>` as shown above to supply the context at execution time. If you already have a context, import `Microsoft.EntityFrameworkCore` and call `db.SaveChangesAsyncEff()` or `db.FindAsyncEff<Order>(id)` directly. For inserts, `db.AddEff(order)` wraps synchronous `Add`. If your value generator needs asynchronous I/O, use `ShopDb.Add(order)` from the example above, which calls `AddAsync`. See the [SQLite effect test](Codehard.Functional.EntityFramework.Tests/FunctionalDbContextTests.cs).

## Map Option and Seq in EF Core

For optional columns, map the public property with `HasOptionProperty` and a nullable backing field and call `AddOptionalTranslator()` after selecting the provider. Presence tests, comparisons, `Map`, `Bind`, `IfNone`, `Match`, sorting and membership then run in SQL.

```csharp
Option<int>[] wanted = [Option<int>.None, 0];
var names = await db.Players
    .Where(x => wanted.Contains(x.Score) || x.Score.Exists(n => n > 100))
    .OrderBy(x => x.Score)
    .Select(x => x.Name.IfNone("Unknown"))
    .ToListAsync();
```

Use `ToNullable()` for `GroupBy`, `Join`, `Min`, `Max` and as the target of `ExecuteUpdateAsync`. Those operations do not accept an Option directly. The method works for both `Option<int>` and `Option<string>` when you import `LanguageExt` and `Microsoft.EntityFrameworkCore`.

```csharp
var groups = await db.Players.GroupBy(x => x.Name.ToNullable())
    .Select(g => new { Name = g.Key, Count = g.Count() }).ToListAsync();

await db.Players.Where(x => x.Id == id).ExecuteUpdateAsync(u => u
    .SetProperty(x => x.Score.ToNullable(), 0)
    .SetProperty(x => x.Name.ToNullable(), (string?)null));
```

The update writes `Some(0)` and `None` in one command. The [Option query guide](Codehard.Functional.EntityFramework/OptionQueries.md) lists the supported and unsupported forms, how fallbacks are evaluated, and migration from `OptionConverter<int>`, which writes both `None` and `Some(0)` as zero.

For a child collection exposed as `Seq<T>`, map it once with `HasManySeq(o => o.Lines)` and load it with `IncludeSeq(o => o.Lines)`. The entity needs a private `SeqNavigation<T>` adapter. The [Seq navigation guide](Codehard.Functional.EntityFramework/SeqNavigation.md) shows the complete record, mapping and replacement.

## Run focused tests

From the repository root, these projects cover the examples above. The EF tests use SQLite by default. For the full suite and the PostgreSQL requirement for Marten, see [Build and test from source](../../README.md#build-and-test-from-source).

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.Tests
dotnet test src/Codehard.Functional/Codehard.Functional.AspNetCore.Tests
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests
```
