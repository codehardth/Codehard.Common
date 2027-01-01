# LanguageExt Seq collections in EF Core

`SeqNavigation<T>` lets EF Core populate a private one-to-many navigation while
the domain exposes a single `Seq<T>`. The record containing the adapter needs
a reference to `Codehard.Functional.EntityFramework`.

```csharp
using Codehard.Functional.EntityFramework;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

public sealed record OrderLine(string Sku, int Quantity = 1)
{
    public int Id { get; init; }
    public int OrderId { get; init; }
}

public sealed record Order
{
    public const string LinesName = nameof(LinesNavigation);
    private Seq<OrderLine> lines = Seq<OrderLine>.Empty;

    public int Id { get; init; }
    public Seq<OrderLine> Lines => lines;

    private ICollection<OrderLine> LinesNavigation =>
        new SeqNavigation<OrderLine>(() => lines, value => lines = value);

    public Order AddLine(OrderLine line) => this with { lines = lines.Add(line) };
}
```

Create the adapter in the getter. A cached adapter would be copied by a
record `with` expression and its callbacks could still target the original
order. Each view reads the latest field value and writes a new sequence on
mutation. Membership uses reference identity so distinct new records with
equal values can be tracked separately.

## Configure and query

In `OnModelCreating`, select the public sequence. `HasManySeq` ignores that
property and maps the adapter named after it with the suffix `Navigation`.
It returns EF Core's collection builder so the relationship can be configured
with the usual fluent API.

```csharp
modelBuilder.Entity<Order>()
    .HasManySeq(o => o.Lines)
    .WithOne()
    .HasForeignKey(l => l.OrderId);
```

Use `IncludeSeq` to load the collection in a tracking or no-tracking query.
It uses the mapping in the current EF model and returns an EF include query
that also supports `ThenInclude` for related entities on the child.

```csharp
var orders = await db.Set<Order>()
    .AsNoTracking()
    .Where(o => o.Id == id)
    .IncludeSeq(o => o.Lines)
    .ToListAsync();
```

Both helpers require a direct property selector. Each sequence needs its own
readable `ICollection<T>` adapter. Use `IncludeSeq` on an EF Core entity query
before projecting to a DTO. The public sequence stays ignored by EF.
Continue using `IncludeSeq` for eager loading. You can always use
`EF.Property` with the mapped name for predicates.

```csharp
var matching = await db.Set<Order>()
    .Where(o => EF.Property<ICollection<OrderLine>>(o, Order.LinesName)
        .Any(l => l.Sku == sku))
    .IncludeSeq(o => o.Lines)
    .AsNoTracking()
    .ToListAsync();
```

### Existing adapters with a custom name

For a private property called `LineItems`, keep the existing
`public const string LinesNavigation = nameof(LineItems);` on the record.
Replace the manual `Ignore` and `HasMany` calls with this mapping. The
`IncludeSeq(o => o.Lines)` call stays the same.

```csharp
modelBuilder.Entity<Order>()
    .HasManySeq(o => o.Lines, Order.LinesNavigation)
    .WithOne()
    .HasForeignKey(l => l.OrderId);
```

Existing manual mappings continue to work with string-based `Include`.
Switch to `HasManySeq` to register the association used by `IncludeSeq`.
Mapping and eager loading alone need no additional options.

> **Warning:** Register `AddSeqTranslator()` before using a mapped sequence in
> a LINQ predicate or projection. Without it, EF can evaluate
> `Select(o => o.Lines.Count)` in memory on an unloaded collection and
> silently return **0 for every order**, even when rows exist. A predicate
> such as `Where(o => o.Lines.Exists(l => l.Quantity > 0))` can instead
> throw a translation error. `HasManySeq` and `IncludeSeq` do not register
> the translator.

## Query a sequence in SQL

Register the translator once on the context options. The same registration
works with SQLite, PostgreSQL and SQL Server. If a predicate uses an Option
property, also register `AddOptionalTranslator()`.

```csharp
protected override void OnConfiguring(DbContextOptionsBuilder options) =>
    options.UseSqlite("Data Source=orders.db").AddSeqTranslator();
```

```csharp
var minimum = 10;
var matching = await db.Set<Order>()
    .Where(o => o.Lines.Exists(l => l.Quantity > minimum))
    .IncludeSeq(o => o.Lines)
    .ToListAsync();

var summary = await db.Set<Order>()
    .OrderByDescending(o => o.Lines.Count)
    .Select(o => new
    {
        o.Id,
        LargeLines = o.Lines.Filter(l => l.Quantity > minimum).Count,
        AllPositive = o.Lines.ForAll(l => l.Quantity > 0)
    })
    .ToListAsync();
```

The first query selects orders with at least one qualifying line and loads
**all** lines of those orders. The predicate alone does not mark the
collection loaded. The summary runs without loading any entities.

| Expression on a mapped Seq | Relational operation | Empty collection |
| --- | --- | --- |
| `Exists(p)`, `Any(p)`, `Any()` | `EXISTS` | false |
| `ForAll(p)`, `All(p)` | `NOT EXISTS` for rows failing the predicate | true |
| `IsEmpty` | `NOT EXISTS` | true |
| `Count`, `Length`, LINQ `Count(p)` | Correlated count | 0 |
| `Sum(selector)` | Sum with a zero fallback | 0 |
| `Average(selector)`, `Min(selector)`, `Max(selector)` | Scalar aggregate | null for nullable selectors |
| `Enumerable.Contains(o.Lines, line)` | Entity membership by key | false |

Use `Filter(p)` or `Where(p)` before a supported operation. Supply inline
lambdas with provider-translatable bodies. Scalar parameters may be captured.
A captured delegate has no translatable expression body. The translator
rejects unsupported uses of a mapped sequence, including returning the raw
sequence in a projection. For operations such as `Take` or `Map`, load the
collection with `IncludeSeq`, call `ToListAsync()`, then run the operation
in memory. SQL ordering and null comparisons follow the EF provider.

### Aggregates and entity membership

Use a selector directly on the mapped sequence. The example below returns
one row per order, including orders without lines. It does not load the lines.

```csharp
var totals = await db.Set<Order>()
    .OrderBy(o => o.Id)
    .Select(o => new
    {
        o.Id,
        Units = o.Lines.Sum(l => l.Quantity),
        LargeUnits = o.Lines.Filter(l => l.Quantity > 10).Sum(l => l.Quantity),
        Mean = Enumerable.Average(o.Lines, l => (int?)l.Quantity),
        Smallest = o.Lines.Min(l => (int?)l.Quantity),
        Largest = o.Lines.Max(l => (int?)l.Quantity)
    })
    .ToListAsync();
```

Use a nullable selector for `Average`, `Min` or `Max` when the sequence can
be empty, including after a filter. SQL ignores null inputs and returns null
if there are no values. Materializing that result into a non-nullable value
type throws. LINQ `Sum` returns zero even for an all-null input. Numeric
precision and rounding follow the database provider.

With both `LanguageExt` and `System.Linq` in scope, C# can report CS0121 for
`.Average(...)` on non-nullable numeric selectors and for `.Contains(...)`.
Use the explicit `Enumerable` form to select LINQ in these cases.

```csharp
var line = await db.Set<OrderLine>().AsNoTracking().FirstAsync();
var owner = await db.Set<Order>()
    .Where(o => Enumerable.Contains(o.Lines, line))
    .SingleAsync();
```

Use a persisted entity with a key for `Contains`. EF compares entity keys,
so the argument can be detached. For a scalar such as an SKU, use
`o.Lines.Exists(l => l.Sku == sku)`. Custom equality comparers and captured
selector delegates are unsupported. Keep the selector inside the aggregate.
A separate `Map` or `Select` on the sequence is outside this translation.

### Inheritance and shared types

With the translator enabled, a LINQ projection or predicate can access the
mapped property via a base class or an interface constraint, for example
`orders.Select(o => o.Lines.Count)` where `TOrder : class, IHasLines`
and `orders` is an `IQueryable<TOrder>` of a concrete mapped type.
The interface getter determines which implementation is queried.

Inherited properties and virtual overrides use the same sequence mapping.
The adapter can be private on the base class that declares the sequence.
A property hidden with `new` has its own identity. Give it a distinct adapter
and register it with `HasManySeq` on the derived entity. Without that mapping,
`IncludeSeq` throws before executing the query. This prevents a caller from
mistaking the hidden, empty sequence for the loaded base collection.

For a shared CLR type, start the query with the mapped entity name, for
example `db.Set<Order>("Named").IncludeSeq(o => o.Lines)`.

### Compiled queries

`EF.CompileQuery` and `EF.CompileAsyncQuery` cannot translate an `IncludeSeq`
call inside the compiled expression. Use EF Core's native `Include` with
the mapped adapter name in those expressions. The following example uses an
`OrderContext` and the `Order` mapping above.

```csharp
var getOrder = EF.CompileAsyncQuery((OrderContext db, int id) =>
    db.Set<Order>().AsNoTracking()
        .Include(Order.LinesName)
        .Single(o => o.Id == id));
```

## Persist a complete replacement

`ReplaceChildren` is an extension from
`Codehard.Infrastructure.EntityFramework.Extensions`. Load the full, unfiltered
collection on a tracked order before calling it. Missing children are removed
according to the relationship configuration. An empty replacement clears
the collection. For a root-only edit, call `ApplyScalarChanges` and omit
`ReplaceChildren`.

```csharp
var before = await db.Set<Order>().AsNoTracking()
    .IncludeSeq(o => o.Lines).SingleAsync(o => o.Id == id);
var desired = before.AddLine(new OrderLine("SKU-42"));

var tracked = await db.Set<Order>()
    .IncludeSeq(o => o.Lines).SingleAsync(o => o.Id == id);
db.Entry(tracked).Collection<OrderLine>(Order.LinesName)
    .ReplaceChildren(desired.Lines);
await db.SaveChangesAsync();
```

EF can mutate tracked records and their children. The separate no-tracking
read keeps the domain snapshot isolated. A `with` copy alone shares child
objects. When multiple writers can edit the same order, check the version
from the original read before replacing its children.

Membership checks scan the sequence. For large collections, measure load
and replacement costs. To persist ordering, store a position on each line
and explicitly order by it when reading.
