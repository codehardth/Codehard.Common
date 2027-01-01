# Codehard.Common

[Repository overview](https://github.com/codehardth/Codehard.Common/blob/main/README.md) · [Functional](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Functional/README.md) · [Infrastructure](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Infrastructure/README.md)

These packages cover everyday .NET helpers, ASP.NET Core responses and domain modeling. You can use the domain types and specifications without EF Core or LanguageExt.

| NuGet package | What it provides |
| --- | --- |
| [Codehard.Common](https://www.nuget.org/packages/Codehard.Common/) · [source](https://github.com/codehardth/Codehard.Common/tree/main/src/Codehard.Common/Codehard.Common) | String and sequence extensions, Thai formatting, HTTP content helpers and JSON converters for `DateOnly` and `TimeOnly`. |
| [Codehard.Common.AspNetCore](https://www.nuget.org/packages/Codehard.Common.AspNetCore/) · [source](https://github.com/codehardth/Codehard.Common/tree/main/src/Codehard.Common/Codehard.Common.AspNetCore) | Paginated MVC results, environment attributes, file helpers and request/response logging middleware. |
| [Codehard.Common.DomainModel](https://www.nuget.org/packages/Codehard.Common.DomainModel/) · [source](https://github.com/codehardth/Codehard.Common/tree/main/src/Codehard.Common/Codehard.Common.DomainModel) | Entities, aggregate roots, domain events, specifications, repository contracts and `Money`. |
| [Codehard.DomainModel.Generator](https://www.nuget.org/packages/Codehard.DomainModel.Generator/) · [source](https://github.com/codehardth/Codehard.Common/tree/main/src/Codehard.Common/Codehard.DomainModel.Generator) | A C# source generator for nested specification classes. |

## Format a display label

In a .NET 10 console project, add the base package.

```sh
dotnet add package Codehard.Common --version 4.0.0-preview.4
```

The fallback extensions live in `System`. Import `Codehard.Common.Extensions` for Thai formatting.

```csharp
using System;
using Codehard.Common.Extensions;

var label = "  ".IfNullOrWhitespace("Order 102");
Console.WriteLine(label.ToThaiNumber()); // Order ๑๐๒
```

`IfNullOrEmpty` preserves whitespace. `ToThaiNumber` replaces ASCII digits and leaves the surrounding text intact.

## Reuse a domain rule in memory and in a query

In a separate console project, add the domain package and derive from `ExpressionSpecification<T>` to define the rule once.

```sh
dotnet add package Codehard.Common.DomainModel --version 4.0.0-preview.4
```

```csharp
using System;
using System.Linq;
using Codehard.Common.DomainModel;
using Codehard.Common.DomainModel.Extensions;
using Codehard.Common.DomainModel.Types;

Money[] prices = [new(250m, Currency.Thb), new(20m, Currency.Usd)];
var rule = new BahtAtLeast(200m);

Console.WriteLine(rule.IsSatisfiedBy(prices[0])); // True
Console.WriteLine(prices.Apply(rule).Count());   // 1

IQueryable<Money> query = prices.AsQueryable().Apply(rule);
Console.WriteLine(query.Count());                // 1

public sealed class BahtAtLeast(decimal minimum)
    : ExpressionSpecification<Money>(
        price => price.Currency == Currency.Thb && price.Amount >= minimum);
```

On the array, `Apply` filters with `IsSatisfiedBy`. On `IQueryable<Money>`, it adds the rule's expression to the query. `Count()` executes it.

`AsQueryable()` here still uses the in-memory provider. With EF Core, start from a mapped query and check that the database provider can translate the expression. See [EF Core mappings](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Infrastructure/README.md) for storing `Money`.

### Generate specifications

Add `Codehard.DomainModel.Generator` alongside `Codehard.Common.DomainModel` in the project containing your partial aggregate. Import `Codehard.Common.DomainModel.Attributes` and mark a supported predicate field with `[Specification]`. A field named `Active` on `Customer` produces `Customer.ActiveSpecification`.

The [generator tests](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Common/Codehard.DomainModel.Generator.Tests/SpecificationGeneratorTests.cs) show the full aggregate declarations, supported delegate and expression shapes, and generated constructor arguments.

## Return a page from MVC

With `Codehard.Common.AspNetCore` installed, return a `PaginatedQueryResult<T>` from a controller action. Pass the current page as `data` and the count of all matching rows before pagination as `totalRecords`.

```csharp
using Codehard.Common.AspNetCore.ActionResults;
using Microsoft.AspNetCore.Mvc;

public sealed class OrdersController : ControllerBase
{
    [HttpGet("/orders")]
    public IActionResult Get() =>
        new PaginatedQueryResult<int>(data: [101, 102], totalRecords: 37);
}
```

The [result](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Common/Codehard.Common.AspNetCore/ActionResults/PaginatedQueryResult.cs) writes the supplied values as JSON. Apply ordering, paging and counting in your query.

## Run the tests

From the repository root, target the test projects directly. The [area solution](https://github.com/codehardth/Codehard.Common/blob/main/src/Codehard.Common/Codehard.Common.sln) contains only the three runtime libraries.

```sh
dotnet test src/Codehard.Common/Codehard.Common.Tests
dotnet test src/Codehard.Common/Codehard.Common.AspNetCore.Tests
dotnet test src/Codehard.Common/Codehard.DomainModel.Generator.Tests
```
