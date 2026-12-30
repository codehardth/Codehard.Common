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
    private string? name;
    public int Id { get; set; }

    public Option<string> Name
    {
        get => Prelude.Optional(name);
        set => name = value.ToNullable();
    }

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
    {
        model.Entity<Customer>().HasOptionProperty(x => x.Score);
        model.Entity<Customer>().HasOptionProperty(x => x.Name);
    }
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

## Inherited properties

Configure an inherited Option once on the entity that owns its backing field.
For example, if `Player` derives from `Ranked` and both are mapped by EF,
configure `model.Entity<Ranked>().HasOptionProperty(x => x.Rank, "_rank")`.
Both of these queries use the inherited nullable column.

```csharp
var unranked = db.Set<Player>().Where(x => x.Rank.IsNone);
var ranks = db.Set<Ranked>().OfType<Player>()
    .Select(x => x.Rank).Where(rank => rank.IsSome);
```

A derived property declared with `new` is a different member. It cannot use
the base mapping just because the names match. Without its own mapping, a
predicate on that member fails translation.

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

For one call per missing row, pass a `Func<T>` directly to `IfNone` or the
missing branch of `Match` in the last `Select`. The factory runs on the client
only for missing values that are read. Inspecting SQL with `ToQueryString()`,
reading an empty result or reading only present values makes zero calls.

```csharp
int counter = 100;
Func<int> next = () => ++counter;
var ids = await db.Customers.OrderBy(x => x.Id)
    .Select(x => x.Score.IfNone(next)).ToListAsync();
// Scores [None, Some(0), Some(42), None] produce [101, 0, 42, 102].
```

When the fallback also references the row, EF performs normal parameter
extraction before the Option translation step. A request property or a
calculation independent of the row can be evaluated once per execution and
reused across rows. This lets predicates and sort keys run in SQL.

```csharp
var ranked = db.Customers
    .Where(x => x.Score.IfNone(() => request.Default + x.Id) > 7)
    .OrderByDescending(x => x.Score.Match(n => n, () => request.Default - x.Id));
```

Avoid side effects in these mixed expressions. In an ordinary query,
`IfNone(() => next() + x.Id)` can call `next()` once before any rows are read,
even for `ToQueryString()`, an empty result or a result containing only
present values. The same applies to `Match`. If the callback needs to run
per missing row **and** use row data, evaluate that part after materialization.

```csharp
var rows = await db.Customers.OrderBy(x => x.Id)
    .Select(x => new { x.Id, x.Score }).ToListAsync();
var adjustedIds = rows.Select(x => x.Score.IfNone(() => next() + x.Id)).ToArray();
```

EF may turn a row-independent lambda, even `() => -1`, into an opaque delegate.
In a predicate, sort key or other server-only position, EF rejects an invocation
it cannot translate with `InvalidOperationException`. For a fixed value, replace
`IfNone(() => -1)` with `IfNone(-1)` or `Match(n => n, () => -1)` with
`Match(n => n, -1)`. If a fallback requires application code, keep it in
the last `Select` after filtering, ordering and paging.

In the last `Select`, `IfNone(Action)` returns LanguageExt `Unit` and calls
the action on the client once per missing row. `Match<object>(n => n, "missing")`
and `Match<IComparable>(n => n, "missing")` accept a scalar fallback assignable
to the declared result type. Heterogeneous results may require client projection.

### Nullable keys and aggregates

Import `LanguageExt` and `Microsoft.EntityFrameworkCore`. LanguageExt supplies
`ToNullable()` for structs and Codehard supplies it for reference types.
Outside a query the reference overload returns the original reference for
Some and null for None. In a query it reads the configured nullable scalar.
The provider must support the underlying column type and operation.

```csharp
var min = await db.Customers.MinAsync(x => x.Score.ToNullable());
var lastName = await db.Customers.MaxAsync(x => x.Name.ToNullable());
var counts = await db.Customers.GroupBy(x => x.Name.ToNullable())
    .Select(g => new { Name = g.Key, Count = g.Count() }).ToListAsync();
var pairs = from a in db.Customers
            join b in db.Customers on a.Name.ToNullable() equals b.Name.ToNullable()
            select new { Left = a.Id, Right = b.Id };
```

These expressions opt into the provider's nullable semantics. Grouping
`[None, Some(""), Some("ABC"), None]` gives separate groups for null (2),
the empty string (1) and ABC (1). Min and Max skip nulls and return null
if the input is empty or all values are missing. String ordering follows
the column collation. A simple nullable join excludes null keys. EF may
match two null components in a composite join, depending on null compensation.
Use an explicit presence predicate if missing keys must always be excluded.

### Bulk updates

Use the same nullable selector with EF Core 10's `SetProperty`. The public
Option property is ignored by EF, so passing it directly as the target fails.
The translator resolves the mapped field, including custom field names.

```csharp
var customer = db.Customers.Where(x => x.Id == id);
await customer.ExecuteUpdateAsync(u => u
    .SetProperty(x => x.Score.ToNullable(), 0)
    .SetProperty(x => x.Name.ToNullable(), ""));

await customer.ExecuteUpdateAsync(u => u
    .SetProperty(x => x.Score.ToNullable(), x => x.Score.ToNullable() + 1)
    .SetProperty(x => x.Name.ToNullable(), (string?)null));

customer.ExecuteUpdate(u => u.SetProperty(x => x.Score.ToNullable(), (int?)null));
```

The first call stores Some(0) and Some(""). The second increments the stored
score and clears the name. The final call clears the score. Each call executes
immediately as one UPDATE and bypasses change tracking. Reload tracked entities
or query with `AsNoTracking()` to read the new values. Use an explicit transaction
if multiple calls must commit or roll back together.

#### Provider coverage

| Operation | SQLite | PostgreSQL 16 | SQL Server 2022 |
|---|---|---|---|
| String grouping, simple and composite joins, Min and Max | SQL | SQL | SQL |
| Nullable setters, computed values and rollback | SQL | SQL | SQL |
| Converted enum and inherited field updates | SQL | SQL | SQL |

The `OptionQueryTests` suite checks these operations against the mapped scalar
columns. The CI jobs verify that the required cases passed in the TRX reports.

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
guards the divisor of `/` and `%` in selectors, the Some branch of `Match`,
and the predicates of `Exists` and `ForAll` with a nullable `CASE`. A rejected row supplies SQL NULL even if the database evaluates a
later predicate first. The same rule applies to a computed divisor. For
`84 / (42 - n)`, filter out `n == 42`. A zero divisor on a row that passes
the filter still follows the provider's arithmetic behavior.

The guard also applies when EF selects the result of the arithmetic separately
for a client callback. For example, the row with Id 2 must never divide by zero,
even if the database evaluates the division before a presence check.

```csharp
Func<decimal> missing = () => -1m;
var ratiosById = db.Customers.Select(x => x.Score
    .Filter(_ => x.Id != 2)
    .Match(_ => 100m / (x.Id - 2), missing));
```

Provider-specific arithmetic still applies. PostgreSQL rounds a numeric cast
to integer. Use `(int)Math.Truncate(price)` on PostgreSQL when matching C#
decimal truncation. SQLite may evaluate decimal truncation on the client.

### Unsupported forms

- Use an array or list in place of `HashSet<Option<T>>.Contains`.
- Filter before constructing a positional record such as `new Dto(x.Id, x.Score)`,
  or use an anonymous intermediate projection.
- Collection navigation projections such as `x.Kids.Select(k => k.Score).Any(s => s.IsSome)`
  are outside the supported projection rewrite.
- Group before projecting. `Select(x => new { x.Id, x.Name }).GroupBy(r => r.Name.ToNullable())`
  fails translation. Use `GroupBy(x => x.Name.ToNullable())` on the entity query, or
  project the nullable value first with `Select(x => new { x.Id, Name = x.Name.ToNullable() })`.
- Nested wrappers such as `Option<Option<int>>`, nullable value types inside Option,
  arbitrary compiled selectors and direct Option keys for grouping, joins and
  Min/Max remain unsupported.

## Compatibility and migration

Register `AddOptionalTranslator()` after `UseSqlite`, `UseNpgsql` or `UseSqlServer`.
The translator decorates the provider's query preprocessor after EF has
extracted parameters. EF retains control of query compilation and caching.
The legacy standalone interceptor cannot extract captured Option parameters.
Test other extensions replacing the preprocessor together before deployment.

The default OptionConverter<T> retains its existing storage behavior. For int it
writes both None and Some(0) as 0. Review the schema migration for nullable
columns and preserve existing column names, constraints and indexes. Historical
zeros cannot be classified without another source of information. Never convert
all existing zeros to NULL automatically.

Run the SQLite integration tests from the repository root with the .NET 10 SDK.

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests
```

The CI matrix runs the same `OptionQueryTests` against PostgreSQL 16 and
SQL Server 2022 Developer on separate runners. To run locally, set
`OPTION_TEST_PROVIDER` to `PostgreSQL` or `SqlServer` and set
`OPTION_TEST_CONNECTION` to a connection string for a dedicated, empty
test database. The fixture uses `EnsureCreated()` to create the schema and
rolls back each test transaction. Leave both variables unset for SQLite.

```sh
dotnet test src/Codehard.Functional/Codehard.Functional.EntityFramework.Tests --filter FullyQualifiedName~OptionQueryTests
```
