# Querying LanguageExt Option properties

This example targets LanguageExt.Core 4.4.7 and EF Core 7.0.14.
Map a nullable scalar field, expose an Option in the domain and register
the translator after configuring the database provider.

```csharp
using LanguageExt;
using Microsoft.EntityFrameworkCore;

public sealed class Customer
{
    private int? score;
    public int Id { get; set; }

    public Option<int> Score
    {
        get => Prelude.Optional(score);
        set => score = value.MatchUnsafe<int?>(n => n, () => null);
    }
}

public sealed class CustomerContext : DbContext
{
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseSqlite("Data Source=customers.db").AddOptionalTranslator();

    protected override void OnModelCreating(ModelBuilder model)
        => model.Entity<Customer>().HasOptionProperty(x => x.Score);
}
```

The default field name is camelCase. Supply the name explicitly for a field
such as `_score` with `HasOptionProperty(x => x.Score, "_score")`.
Use a nullable reference field for a string. EF maps the field to the column
named after the public property. The public property is ignored by EF.
Avoid configuring a second mapping via HasConversion on that property.

```csharp
Option<int> wanted = 0;
var query = db.Customers.Where(x => x.Score == wanted).Select(x => x.Id);
var zeros = await query.ToListAsync();
wanted = Option<int>.None;
var missing = await query.ToListAsync();
```

## Query shapes

- Use IsSome and IsNone for presence tests. Equality compares the underlying
  scalar using the provider's normal EF null semantics and column collation.
- For numeric comparisons, None sorts before Some. OrderBy and ThenBy on a
  configured property add an explicit null rank.
- Use `x.Score.IfNone(-1)`, `x.Score.Match(n => n + 1, -1)`,
  `x.Score.Exists(n => n > 0)` and `x.Score.ForAll(n => n > 0)`.
  The predicate or selector must be an inline lambda the provider can translate.
  Use a scalar fallback. Lazy delegates such as `() => -1` are unsupported.
- Use the existing EF.Functions string helpers for Option<string>.
- Filter and sort before projecting the Option itself. A final
  `Select(x => x.Score)` reads the scalar and constructs Option on the client.
  Filtering and sorting remain in SQL.

## Composing queries

Use inline lambdas that the database provider can translate. Map (or Select)
transforms a present value. Filter (or Where) keeps it only when the predicate
holds. Bind flattens a selector returning another Option. Missing input stays
missing, even when a selector ignores its input or returns zero.

```csharp
var positiveScores = db.Customers
    .Where(x => x.Score.Filter(n => n > 0).Map(n => n + 1).Exists(n => n >= 10))
    .Select(x => x.Score.Map(n => n * 0.1m).IfNone(0m));

var nextScores = db.Customers.Select(x =>
    x.Score.Bind(n => n > 0 ? Prelude.Some(n + 1) : Option<int>.None));
```

Bind supports another configured Option, a supported chain, a captured Option,
a conditional expression, or an inline Some or Optional factory. With two
configured fields, a two-source query expression uses SelectMany. Both inputs
must be present for the result to be present.

```csharp
// Assume player.Score is Option<int> and player.Name is Option<string>.
var totals = players.Select(player =>
    (from score in player.Score
     from name in player.Name
     select score + name.Length).IfNone(-1));
```

The intermediate results use a single nullable scalar. Keep selectors pure
and return non-null values from Map and Some. Use Bind to return None.
Nested wrappers such as Option<Option<int>>, nullable value types inside
Option, arbitrary compiled delegates, grouping by the wrapper and custom
comparers are outside this implementation. Long chains can repeat CASE
expressions. Check ToQueryString() on the target provider for hot queries.

## Compatibility and migration

The translator decorates the provider's query preprocessor. Register it via
AddOptionalTranslator() after UseSqlite or the corresponding provider call.
The legacy standalone interceptor cannot extract captured Option parameters.
Test providers and other extensions replacing the preprocessor together before deployment.

The default OptionConverter<T> retains its existing storage behavior. For int it
writes both None and Some(0) as 0. Review the schema migration for nullable
columns and preserve existing column names, constraints and indexes. Historical
zeros cannot be classified without another source of information. Never convert
all existing zeros to NULL automatically.

Run the SQLite integration tests from the repository root with a recent SDK
and the .NET 6 runtime installed.

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests
```
