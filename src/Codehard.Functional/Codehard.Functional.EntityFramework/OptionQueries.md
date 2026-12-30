# Querying LanguageExt Option properties

This example targets LanguageExt.Core 5.0.0-beta-78 and EF Core 10.0.16.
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
        set => score = value.ToNullable();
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

- Use IsSome and IsNone for presence tests. Both `==` and typed `Equals(Option<T>)` compare the underlying
  scalar using the provider's normal EF null semantics and column collation.
- For numeric comparisons, None sorts before Some. OrderBy and ThenBy on a
  configured property add an explicit null rank.
- Use `x.Score.IfNone(-1)`, `x.Score.Match(n => n + 1, -1)`,
  `x.Score.Exists(n => n > 0)` and `x.Score.ForAll(n => n > 0)`.
  The predicate or selector must be an inline lambda the provider can translate.
  Use scalar fallbacks in predicates or a translatable expression referencing
  the row, such as `x.Score.IfNone(() => -x.Id)`.
- Use `x.Score | backup` to select the first present Option. If both are
  missing the result is None. Some(0) and Some("") are present.
- Use the existing EF.Functions string helpers for Option<string>.
- A final `Select(x => x.Score)` reads the scalar and constructs Option on the client.

### Fallback evaluation

In the final projection, a captured factory passed to `IfNone` or the missing
branch of `Match` runs on the client once for each missing value that is read.
It never runs for Some(0), other present values or an empty result. This
preserves the lazy behavior of `IfNone` in 4.0.0-preview.2. The translator
keeps the delegate itself instead of computing a single value for all rows.

```csharp
// nextId is a Func<int>. Each missing score gets its own call.
var ids = await db.Customers.OrderBy(x => x.Id)
    .Select(x => x.Score.IfNone(nextId)).ToListAsync();

// Scalar fallbacks and translatable expressions that depend on a row run in SQL.
var missing = db.Customers.Where(x => x.Score.IfNone(-1) < 0);
var adjusted = db.Customers.Where(x => x.Score.Match(n => n + 1, () => -x.Id) < 0);
```

EF may turn a row-independent lambda, even `() => -1`, into an opaque delegate.
In a predicate, sort key or other server-only position, EF rejects an invocation
it cannot translate with `InvalidOperationException`. For a fixed value, replace
`IfNone(() => -1)` with `IfNone(-1)` or `Match(n => n, () => -1)` with
`Match(n => n, -1)`. If a fallback requires application code, keep it in
the last `Select` after filtering, ordering and paging.

### Nullable keys and aggregates

Use `ToNullable()` on an Option of a non-nullable value type when you need
the database's nullable scalar semantics. The following queries keep None
separate from Some(0). The minimum skips missing scores and returns null
when there are no present scores. The simple nullable join excludes null keys.

```csharp
var min = await db.Customers.MinAsync(x => x.Score.ToNullable());
var counts = await db.Customers.GroupBy(x => x.Score.ToNullable())
    .Select(g => new { Score = g.Key, Count = g.Count() }).ToListAsync();
var pairs = from a in db.Customers
            join b in db.Customers on a.Score.ToNullable() equals b.Score.ToNullable()
            select new { Left = a.Id, Right = b.Id };
```

### Membership and intermediate projections

```csharp
Option<int>[] keys = [Option<int>.None, 0];
var selected = db.Customers.Where(x => keys.Contains(x.Score));
var present = selected.Select(x => new { x.Id, Points = x.Score })
    .Where(x => x.Points.IsSome)
    .OrderBy(x => x.Points)
    .Select(x => x.Points);

var matches = db.Customers.Where(x => selected.Select(y => y.Score).Contains(x.Score));
```

With EF's default null semantics, membership matches None only if the source
includes None. Arrays and lists are converted to nullable values on execution.
A projected Option subquery uses `Any` with equality. The provider translates
the resulting predicate. Custom comparers are unsupported.

The translator inlines direct Option projections and anonymous members for
ordinary non-indexed filters, ordering, further selectors and predicates
such as `Any` and `Count`. Paging stays in the original order. For set operations,
project a nullable scalar before combining sequences.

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
a conditional expression, or an inline Some or Optional factory. A query expression
can refer to earlier sources in later `from`, `where` and `let` clauses.
All sources must be present even when the final selector returns a constant.

```csharp
// Assume Score, Name and Price are Option<int>, Option<string> and Option<decimal>.
var totals = players.Select(player =>
    (from score in player.Score
     from name in player.Name
     let adjusted = score + name.Length
     where adjusted > 0
     from price in player.Price
     select adjusted + price).IfNone(-1m));
```

Keep selectors pure and return non-null values from Map and Some. Use Bind
to return None. The translator combines presence checks before emitting
the final nullable scalar. Conditional branches and repeated uses can still
repeat SQL expressions. Inspect `ToQueryString()` for hot queries.

### Division and remainder after a filter

```csharp
var ratios = db.Customers.Select(x => x.Score
    .Filter(n => n != 0)
    .Map(n => 100 / n)
    .Filter(ratio => ratio > 1)
    .IfNone(-1));
```

Filter out zero **before** dividing or taking a remainder. The translator
guards the divisor of `/` and `%` in the following selector with a nullable
`CASE`. A rejected row supplies SQL NULL even if the database evaluates a
later predicate first. The same rule applies to a computed divisor. For
`84 / (42 - n)`, filter out `n == 42`. A zero divisor on a row that passes
the filter still follows the provider's arithmetic behavior.

### Unsupported forms

- Use an array or list in place of `HashSet<Option<T>>.Contains`.
- Filter before constructing a positional record such as `new Dto(x.Id, x.Score)`,
  or use an anonymous intermediate projection.
- Collection navigation projections such as `x.Kids.Select(k => k.Score).Any(s => s.IsSome)`
  are outside the supported projection rewrite.
- Nested wrappers such as `Option<Option<int>>`, nullable value types inside Option,
  arbitrary compiled selectors and direct Option keys for grouping, joins and
  Min/Max remain unsupported.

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

Run the SQLite integration tests from the repository root with the .NET 10 SDK.

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests
```
