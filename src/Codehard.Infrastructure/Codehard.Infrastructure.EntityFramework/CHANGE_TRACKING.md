# Applying record changes in EF Core

The experimental `UpdateIfChanged(before, after)` extension has been removed.
Choose the operation explicitly. All examples defer persistence to `SaveChangesAsync`.

| Intent | Operation |
| --- | --- |
| Insert an entirely new graph | `db.Add(root)` |
| Change scalars, complex properties and owned references | `db.ApplyScalarChanges(before, after)` |
| Replace one complete child collection | `db.Entry(parent).Collection(x => x.Lines).ReplaceChildren(lines)` |
| Delete an existing root | `db.Remove(root)` |

Use FK values or tracked references for existing related entities when inserting a graph.

## Detached record edit

```csharp
var before = await db.Orders.AsNoTracking().SingleAsync(x => x.Id == id);
var after = before with { Description = "Updated" };

var entry = db.ApplyScalarChanges(before, after);
await db.SaveChangesAsync();
```

Use a short-lived context with no other instance for that key. EF tracks the modified
root and its owned references and uses the original values as the baseline, including mapped concurrency tokens.
No second query is needed. The detached original stays unchanged. Supply complete snapshots, including foreign keys,
complex values and owned references. Do not pass a partially populated DTO.
Ordinary reference and collection navigations are not traversed.

If the original is already tracked, EF copies the new values onto that instance.
Use `entry.Entity` as the original for subsequent edits in the same unit of work.
EF can change tracked instances during relationship fix-up and key generation.
A C# record copy is shallow, so avoid mutating shared lists in domain code.

## Owned references and complex properties

Both operations apply EF complex values and nested `OwnsOne` references, including
`Money` mapped by `MapMoneyPropertiesToOwnedEntity()`. No mapping change is needed.

```csharp
var before = await db.Products.AsNoTracking().SingleAsync(p => p.Id == id);
var after = before with
{
    Price = new Money(150m, Currency.Thb),
    Details = before.Details with { Color = "blue" },
    Discount = null
};

db.ApplyScalarChanges(before, after);
await db.SaveChangesAsync();
```

Here `Price` and `Discount` are owned references and `Details` is a complex property.
**Null explicitly clears an optional owned reference or complex property.** Load
all owned values before editing, including any excluded by query options. Use a
tracked original for shadow concurrency tokens. EF keeps existing owned entries
and their original values for concurrency checks. Use immutable complex values
because assigning them can share references between records.

## Change a parent and replace its lines

```csharp
var order = await db.Orders.AsTracking()
    .Include(x => x.Lines)
    .SingleAsync(x => x.Id == id);

var next = order with { Description = "Revised" };
var lines = order.Lines
    .Where(x => x.Id != removedId)
    .Select(x => x.Id == editedId ? x with { Quantity = 2 } : x)
    .ToList();

db.ApplyScalarChanges(order, next);
db.Entry(order).Collection(x => x.Lines).ReplaceChildren(lines);
await db.SaveChangesAsync();
```

- Load the **complete** collection on a persisted, tracked parent. Avoid filtered
  includes and partial snapshots. EF may report a filtered collection as loaded.
  Do not modify the tracked collection before calling this method.
- Supply the entire desired membership, including unchanged children. An empty
  sequence unlinks every child. EF's configured relationship behavior determines
  orphan deletion for required relationships and FK clearing for optional ones.
- Matching uses the mapped primary key and EF key comparers. Duplicate assigned
  keys fail. Unset generated keys each represent an insert. An unmatched assigned
  key also requests an insert, so only pass trusted IDs for new rows.
- The selected parent supplies the relationship FK. An explicit conflicting FK
  fails. Supply identifying FKs that form part of a composite primary key.
- New children are copies including complex properties and owned references.
  Read generated IDs from the tracked graph after saving. Existing children retain
  their tracked concurrency baseline and parent FK.
- Use a mutable collection. Configure sets with `ReferenceEqualityComparer.Instance`.
  Call once per collection per save. Order is not persisted unless modeled as a scalar.
- The operation covers one ordinary one-to-many relationship. Reconcile other
  ordinary relationships separately. Owned collections (`OwnsMany`), skip
  navigations and shadow primary keys are outside its scope.
