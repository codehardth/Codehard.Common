# Codehard.Functional

[Repository overview](../../README.md) · [Common](../Codehard.Common/README.md) · [Infrastructure](../Codehard.Infrastructure/README.md)

Use `Option<T>` for a value that may be absent, `Fin<T>` for a completed operation that can fail and `Eff<T>` for work you want to run later. The 4.x preview targets .NET 10 and LanguageExt.Core 5.0.0-beta-78.

| NuGet package | Where to start |
| --- | --- |
| [Codehard.Functional](https://www.nuget.org/packages/Codehard.Functional/) · [source](Codehard.Functional/) | Read a sequence with `FirstOrNone` or `SingleOrNoneEff` and build filters with `WhereOptional`. |
| [Codehard.Functional.AspNetCore](https://www.nuget.org/packages/Codehard.Functional.AspNetCore/) · [source](Codehard.Functional.AspNetCore/) | Map a `Fin<T>` to MVC with `MatchToResult` or execute an effect with `RunToResultAsync`. |
| [Codehard.Functional.EntityFramework](https://www.nuget.org/packages/Codehard.Functional.EntityFramework/) · [source](Codehard.Functional.EntityFramework/) | Query `Option<T>` properties, wrap EF calls in effects or compose `Db<TContext, A>` workflows. |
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
dotnet add package Codehard.Functional --version 4.0.0-preview.2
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
        using var env = EnvIO.New(token: ct);
        Fin<Option<int>> result = await service.GetScore(id).RunAsync(env);
        return result.MatchToResult();
    }
}
```

Calling `MatchToResult()` on `Fin<Option<int>>` selects the overload that returns HTTP 404 for `None` and HTTP 200 for `Some`, including `Some(0)`. A failed lookup follows the error path. For a plain `Eff<T>`, use `await effect.RunToResultAsync(cancellationToken: ct)`. The generic runner does not apply the optional-result overload.

**Streaming responses.** `RunToResult` and `RunToResultAsync` dispose their `EnvIO` before MVC executes the result. A stream acquired through that environment can be closed by the time MVC reads it. Open the stream during result execution or let the response own its lifetime. See the [controller lifetime tests](Codehard.Functional.AspNetCore.Tests/ControllerEffectLifetimeTests.cs).

## Compose EF Core operations

Add `Codehard.Functional.EntityFramework` to the [SQLite example](../Codehard.Infrastructure/README.md#save-a-record-edit). Keep its `Order` and `ShopContext` types. In `OrderWorkflows.cs`, describe the insert and save as two steps on the same context.

```csharp
using Codehard.Functional.EntityFramework.Monads;
using Microsoft.EntityFrameworkCore.ChangeTracking;

public static class OrderWorkflows
{
    private static Db<ShopContext, EntityEntry<Order>> AddOrder(string description) =>
        Db<ShopContext>.LiftValueTask((ctx, ct) =>
            ctx.Orders.AddAsync(new Order(0, description), ct));

    public static Db<ShopContext, int> CreateOrder(string description) =>
        from added in AddOrder(description)
        from _ in Db<ShopContext>.Save()
        select added.Entity.Id;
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

`Run(db)` supplies the context and returns `IO<int>`. The first change to the tracker happens during `RunAsync(env)`. EF generates the key on save, so the final `select` reads it after `Save()` succeeds. Running the workflow again inserts another order.

Use a context scoped to the unit of work. `Save()` persists **all pending changes** on that context. The caller owns any transaction, and recovering from an error does not undo earlier saves. See the [workflow tests](Codehard.Functional.EntityFramework.Tests/DbMonadTests.cs) and [cancellation tests](Codehard.Functional.EntityFramework.Tests/DbMonadRegressionTests.cs).

For optional columns, map the public property with `HasOptionProperty` and a nullable backing field and call `AddOptionalTranslator()` after selecting the provider. The [Option query guide](Codehard.Functional.EntityFramework/OptionQueries.md) covers `Select`, `Map`, `Bind` and migration from `OptionConverter<int>`, which writes both `None` and `Some(0)` as zero.

## Run focused tests

From the repository root, these projects cover the examples above. The EF tests use SQLite. For the full suite and the PostgreSQL requirement for Marten, see [Build and test from source](../../README.md#build-and-test-from-source).

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.Tests
dotnet test src/Codehard.Functional/Codehard.Functional.AspNetCore.Tests
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests
```
