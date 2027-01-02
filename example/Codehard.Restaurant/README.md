# Codehard.Restaurant

An ordering example for .NET 10. The sample consumes the published Codehard 4.0.0-preview.4 packages and LanguageExt.Core 5.0.0-beta-78. It runs independently of the library solution. Only the persistence tests load EF Core.

Run from the repository root with the .NET 10 SDK and access to NuGet.org.

```sh
dotnet test example/Codehard.Restaurant/Codehard.Restaurant.slnx -c Release
```

## Follow one order

1. [Create a draft and confirm it](Ordering/Order.cs). A draft may be empty. Validation collects invalid input fields. Confirmation returns a new state and one event, or a failure for an empty order (1001) or a second confirmation (1002). The caller supplies IDs, timestamps and price snapshots.
2. [Revise and confirm](Ordering/ReviseAndConfirm.cs). If any replacement lines are invalid, `ReviseLines` returns error 1003 with all field errors and skips confirmation. Otherwise, `Confirm` receives the revised state. `DomainChange.Then` appends events in command order, even for equal timestamps. The staging callback runs only after both commands succeed. Clearing all lines is a valid edit, but trying to confirm that empty draft leaves the whole batch unstaged.
3. [Edit a persisted draft](Ordering.Persistence.Tests/DraftStore.cs). A fresh EF context loads the complete graph using `IncludeSeq`. It copies line values into an independent snapshot. `ReplaceChildren` reconciles the revision against tracked rows. Each line has its own `OrderLineId`. Two diners can order the same menu item with different instructions. Generated integer database keys stay in the adapter.
4. [Add an item to a shared draft](Ordering.Persistence.Tests/DraftCommands.cs). Each new request appends one line. Retrying the same request returns the original result.
5. [Observe a completed effect](Ordering.Diagnostics.Tests/ConfirmDiagnostics.cs). Only the step, mapped guard, outcome and numeric code enter the trace. The logical path for known rejections is explicit. It is not a captured call stack. An unknown code gets no inferred origin.

| Scope | Executable evidence |
| --- | --- |
| R1.1 / DDD-A1 | [Confirmation and validation](Ordering.Tests/ConfirmOrderTests.cs) |
| R1.2 / DDD-A2 | [Event order, failed composition and coexistence with legacy entities](Ordering.Tests/ReviseAndConfirmTests.cs) |
| R2.1 / DDD-B1 | [SQL assertions, fresh read, unchanged draft, explicit clear and duplicate keys](Ordering.Persistence.Tests/DraftEditTests.cs) |
| R2.2 / DDD-B2 | [Aggregate concurrency, concurrent inserts, rollback, exact prices and HTTP result types](Ordering.Persistence.Tests/DraftEditTests.cs) |
| R2.2 / Shared draft | [Concurrent diners, request replay, rollback and line identity](Ordering.Persistence.Tests/AddItemTests.cs) |
| RX.1 / DIAG-A/B | [One effect execution with diagnostics disabled, no listener, a working listener and a throwing listener](Ordering.Diagnostics.Tests/ConfirmDiagnosticsTests.cs) |

## Inspect the SQL

```sh
dotnet test example/Codehard.Restaurant/Ordering.Persistence.Tests -c Release --logger "console;verbosity=detailed"
```

The draft persistence test starts with A, B and C. It keeps A, changes B's quantity to 7, removes C and inserts D. The test checks the SQL parameters by name and reloads the draft through a new context and checks the original version in the root UPDATE. Each SQLite test uses a temporary database file so concurrent writers open independent connections.

## Concurrent draft edits (R2.2)

### AddItem for diners at the same table

Give each intentional addition a new `RequestId`. Keep the ID and payload across retries, including a lost response. The example takes a trusted price snapshot. A web endpoint should resolve the price from a trusted source and authorize access to the draft.

```csharp
var rice = new AddItemRequest(Guid.NewGuid(), riceId, 1, 80m, "ไม่ใส่ไข่");
var first = DraftCommands.AddItem(options, draftId, rice, now);
var replay = DraftCommands.AddItem(options, draftId, rice, now.AddSeconds(1));
var another = DraftCommands.AddItem(options, draftId,
    rice with { RequestId = Guid.NewGuid(), Instructions = "ไม่ใส่ผัก" }, now);
```

Starting at version 1, the first two calls return the same `ItemAdded(OrderLineId, Version)` at version 2. The third call returns a different line at version 3. Both lines have the same `MenuItemId`. Even identical meals stay separate so a later edit can target one diner's line.

| AddItem request | Result |
| --- | --- |
| New request on an existing draft | 200 with the new line ID and committed version |
| Same draft, request ID and payload | 200 with the original line ID and original version, even after edits or removal |
| Same draft and request ID with different menu, quantity, price or instructions | 409 with `RequestIdPayloadMismatch`. Check the original request before retrying. |
| Empty request ID or invalid new item | 400 with no receipt |
| Five write attempts lost to concurrent updates and no matching receipt | 409 with `ConcurrencyRetryExhausted`. Retry the same request ID and payload. |

An AddItem conflict carries a JSON error code, for example `{"code":"RequestIdPayloadMismatch"}` with the web defaults. After the final failed write, a committed receipt still takes precedence over retry exhaustion. A matching request gets the original result and a different payload gets `RequestIdPayloadMismatch`.

The command generates one line ID per call. After a version conflict it discards the context, checks for a receipt on a fresh draft and reapplies only `Order.AddItem`. Each successful save commits the root version, line and receipt together. The primary key of `ItemReceipts` is `(DraftId, RequestId)`. The receipt stores the original payload and result for the life of the draft, independently of the line. Only successful commands reserve a key. A replay acknowledges the original operation. Reload before a subsequent full replacement.

The parallel tests hold each writer just before its first save, after all have read the same version and found no receipt. They release the writers together and check the database through a fresh context.

### ReplaceLines for a full edit

A caller supplies the version it read. [DraftEdit](Ordering.Persistence.Tests/DraftStore.cs) loads a fresh, complete tracked graph and exposes a detached order and its original version. A different caller version fails before reconciliation. A change to any line or the owned note increments the root token once. EF checks the old token and commits all writes in one SaveChanges transaction. A no-op rechecks the token without writing. Dispose the edit after a save attempt, reload on conflict and ask the caller to resolve it.

[DraftCommands](Ordering.Persistence.Tests/DraftCommands.cs) returns typed ASP.NET Core results. Tests call it directly without a web host.

| Line replacement | Result |
| --- | --- |
| Invalid line, empty or duplicate `OrderLineId` | 400 before reconciliation |
| Caller supplies an old version or another writer commits first | 409, reload the draft before retrying |
| Two editors replace the same version 1 draft | The winner gets 200 with version 2. The stale writer gets 409. |
| Same valid prices and lines replayed with the current version | 200 with the unchanged version and no writes |

### Database conflicts

A batch may report a duplicate insert before EF observes a stale root update. The adapter checks the named line index `IX_Lines_DraftId_OrderLineId` or receipt key `PK_ItemReceipts` on PostgreSQL and SQL Server. It also recognizes a duplicate receipt key on SQLite. After rollback it checks the original draft version in a fresh context. If the version still matches, the original database error propagates. Only `AddItem` retries concurrency conflicts. Replaying a stale full replacement could erase another diner's changes.

All writers must follow the same version protocol. Direct SQL or bulk updates that bypass the root are outside this guarantee.

### Exact unit prices

[Order](Ordering/Order.cs) validates each price when creating or revising a draft. The sample accepts values from `0` through `99999999999999.9999` that fit `decimal(18,4)` exactly. For example, `10.12340` is valid and `10.12345` fails with `lines[i].unitPrice.invalid`. Validation rejects the entire replacement before saving so a database cannot silently round the price or advance the version on replay.

### PostgreSQL 16 and SQL Server 2022

The Restaurant workflow runs the same persistence tests on SQLite and in one job per server. Use a fresh disposable database for this schema. `EnsureCreated` cannot upgrade the previous unique menu index or add the receipts table to an existing database. Each test seeds a new order. The server runs leave those rows in place.

To reproduce, set RESTAURANT_PROVIDER to PostgreSQL or SqlServer and RESTAURANT_CONNECTION to a connection string for an empty, isolated test database. Run the following command from the repository root. Missing or unsupported configuration for a requested server fails the test.

```sh
dotnet test example/Codehard.Restaurant/Ordering.Persistence.Tests -c Release -p:RestaurantServers=true --logger "console;verbosity=detailed"
```

Unset both environment variables for the default SQLite run.

## Boundaries

The draft adapter does not store line positions. `Snapshot()` sorts lines by `MenuItemId` and then `OrderLineId`, so reordering alone raises `OrderLinesRevised` in memory but writes no rows and the new order is lost on reload.

The command tests use in-memory staging. The persistence experiment covers drafts only. Persisting confirmation events, end-to-end HTTP tests and a transactional outbox are follow-up work. The diagnostics probe is local to the example. No production package API is added.
