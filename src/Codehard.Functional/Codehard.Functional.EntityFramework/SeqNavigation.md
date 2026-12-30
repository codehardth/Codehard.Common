# LanguageExt Seq collections in EF Core

`SeqNavigation<T>` lets EF Core populate a private one-to-many navigation while
the domain exposes a single `Seq<T>`. The record containing the adapter needs
a reference to `Codehard.Functional.EntityFramework`.

```csharp
using Codehard.Functional.EntityFramework;
using LanguageExt;

public sealed record OrderLine(string Sku)
{
    public int Id { get; init; }
    public int OrderId { get; init; }
}

public sealed record Order
{
    public const string LinesNavigation = nameof(LineItems);
    private Seq<OrderLine> lines = Seq<OrderLine>.Empty;

    public int Id { get; init; }
    public Seq<OrderLine> Lines => lines;

    private ICollection<OrderLine> LineItems =>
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

In `OnModelCreating`, ignore the public sequence and map the private property.

```csharp
var orders = modelBuilder.Entity<Order>();
orders.Ignore(o => o.Lines);
orders.HasMany<OrderLine>(Order.LinesNavigation)
    .WithOne()
    .HasForeignKey(l => l.OrderId);
```

Use the mapped name for `Include` and SQL predicates. Direct
`Include(o => o.Lines)` and translation of LanguageExt sequence methods
are outside the scope of this adapter.

```csharp
var matching = await db.Set<Order>()
    .Where(o => EF.Property<ICollection<OrderLine>>(o, Order.LinesNavigation)
        .Any(l => l.Sku == sku))
    .Include(Order.LinesNavigation)
    .AsNoTracking()
    .ToListAsync();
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
    .Include(Order.LinesNavigation).SingleAsync(o => o.Id == id);
var desired = before.AddLine(new OrderLine("SKU-42"));

var tracked = await db.Set<Order>()
    .Include(Order.LinesNavigation).SingleAsync(o => o.Id == id);
db.Entry(tracked).Collection<OrderLine>(Order.LinesNavigation)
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
