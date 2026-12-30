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
using static LanguageExt.Prelude;

static Eff<Option<int>> LoadScore(string path) =>
    from lines in liftEff(() => File.ReadAllLines(path))
    from line in lines.SingleOrNoneEff()
    select line.Map(text => int.Parse(text));

var report = LoadScore("score.txt").Map(score =>
    score.Match(Some: n => $"Score: {n}", None: () => "No score"));

Fin<string> result = report.Run();
Console.WriteLine(result);
```

`LoadScore` returns an `Eff<Option<int>>`. The caller can add formatting with `Map` before opening the file. Only `report.Run()` starts the read, checks the line count and parses the score.

| Input | Result |
| --- | --- |
| Empty file | `Succ(No score)` |
| One line containing `0` | `Succ(Score: 0)` |
| Two or more lines | Failure from `SingleOrNoneEff` |
| Invalid integer or unreadable file | Failure from parsing or file I/O |

For an in-memory sequence where only the first item matters, [FirstOrNone](Codehard.Functional.Tests/FirstOrNoneTests.cs) returns an `Option<T>` directly.

## Return an MVC result

In an ASP.NET Core controller with `Codehard.Functional.AspNetCore`, pass the request token to the asynchronous runner. This example uses a small in-memory lookup to show how to return 404 for a missing value.

```csharp
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Codehard.Functional.AspNetCore;
using LanguageExt;
using Microsoft.AspNetCore.Mvc;

public sealed class ScoresController : ControllerBase
{
    [HttpGet("/scores/{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        var lookup = new[] { 0, 7 }.Where(score => score == id).SingleOrNoneEff();
        using var env = EnvIO.New(token: ct);
        var result = await lookup.RunAsync(env);
        return result.MatchToResult();
    }
}
```

The `Fin<Option<T>>` overload of `MatchToResult` maps `None` to HTTP 404. For a plain `Eff<T>`, return `await effect.RunToResultAsync(cancellationToken: ct)` directly. Use the explicit match above when you need the optional-result overload.

**Streaming responses.** `RunToResult` and `RunToResultAsync` dispose their `EnvIO` before MVC executes the result. A stream acquired through that environment can be closed by the time MVC reads it. Open the stream during result execution or let the response own its lifetime. See the [controller lifetime tests](Codehard.Functional.AspNetCore.Tests/ControllerEffectLifetimeTests.cs).

## Compose EF Core operations

Use `Codehard.Functional.EntityFramework` when several steps need the same context. This example uses the [ShopContext with an Orders set](../Codehard.Infrastructure/README.md#save-a-record-edit).

```csharp
using System.Threading.Tasks;
using Codehard.Functional.EntityFramework.Monads;
using Microsoft.EntityFrameworkCore;

public static class OrderQueries
{
    public static async Task<int> CountOrders(ShopContext db)
    {
        var count = Db<ShopContext>.LiftAsync((ctx, ct) => ctx.Orders.CountAsync(ct));
        return await count.Run(db).RunAsync();
    }
}
```

`Run(db)` supplies the context and returns `IO<int>`. `RunAsync()` executes it. For writes, compose `Db<ShopContext>.Save()` as a separate step. The caller owns the context and transaction. Recovering from a failure leaves tracked changes and earlier saves in place. See the [read, insert and save example](Codehard.Functional.EntityFramework.Tests/DbMonadTests.cs).

For optional columns, map the public property with `HasOptionProperty` and a nullable backing field and call `AddOptionalTranslator()` after selecting the provider. The [Option query guide](Codehard.Functional.EntityFramework/OptionQueries.md) covers `Select`, `Map`, `Bind` and migration from `OptionConverter<int>`, which writes both `None` and `Some(0)` as zero.

## Run focused tests

From the repository root, these projects cover the examples above. The EF tests use SQLite. For the full suite and the PostgreSQL requirement for Marten, see [Build and test from source](../../README.md#build-and-test-from-source).

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.Tests
dotnet test src/Codehard.Functional/Codehard.Functional.AspNetCore.Tests
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests
```
