# Applying record changes in EF Core

The experimental `UpdateIfChanged(before, after)` extension has been removed.
Choose the operation explicitly. All examples defer persistence to `SaveChangesAsync`.

| Intent | Operation |
| --- | --- |
| Insert an entirely new graph | `db.Add(root)` |
| Change mapped scalar values | `db.ApplyScalarChanges(before, after)` |
| Replace one complete child collection | `db.Entry(parent).Collection(x => x.Lines).ReplaceChildren(lines)` |
| Delete an existing root | `db.Remove(root)` |

Use FK values or tracked references for existing related entities when inserting a graph.

## Detached scalar edit

```csharp
var before = await db.Orders.AsNoTracking().SingleAsync(x => x.Id == id);
var after = before with { Description = "Updated" };

var entry = db.ApplyScalarChanges(before, after);
await db.SaveChangesAsync();
```

Use a short-lived context with no other instance for that key. EF tracks the modified
root and uses the original values as the baseline, including mapped concurrency tokens.
No second query is needed. The detached original stays unchanged. This is a complete
scalar snapshot, including foreign keys. Do not pass a partially populated DTO.
Omitted navigations do not request deletions.

If the original is already tracked, EF copies the new values onto that instance.
Use `entry.Entity` as the original for subsequent edits in the same unit of work.
EF can change tracked instances during relationship fix-up and key generation.
A C# record copy is shallow, so avoid mutating shared lists in domain code.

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
- New children are scalar copies. Read generated IDs from the tracked graph
  after saving. Existing children retain their tracked concurrency baseline.
- Use a mutable collection. Configure sets with `ReferenceEqualityComparer.Instance`.
  Call once per collection per save. Order is not persisted unless modeled as a scalar.
- The operation covers one ordinary one-to-many relationship. Nested graphs,
  owned collections, skip navigations and shadow primary keys are outside its scope.
  Use a tracked original for shadow concurrency tokens.
