# Codehard.Functional
[![nuget](https://img.shields.io/nuget/v/Codehard.Functional.svg)](https://www.nuget.org/packages/Codehard.Functional/)

A library contains common code related to functional programming based on LanguageExt.

## LanguageExt options in EF Core

With `HasOptionProperty` and `AddOptionalTranslator()` configured, import
`LanguageExt` and `Microsoft.EntityFrameworkCore` to use nullable scalar
expressions for both `Option<string>` and `Option<int>`.

```csharp
var groups = await db.Customers.GroupBy(x => x.Name.ToNullable())
    .Select(g => new { Name = g.Key, Count = g.Count() }).ToListAsync();

await db.Customers.Where(x => x.Id == id).ExecuteUpdateAsync(u => u
    .SetProperty(x => x.Score.ToNullable(), 0)
    .SetProperty(x => x.Name.ToNullable(), (string?)null));
```

The update writes Some(0) and None in one command. See the
[Option query guide](Codehard.Functional.EntityFramework/OptionQueries.md)
for mapping, nullable joins, aggregates and bulk updates.
