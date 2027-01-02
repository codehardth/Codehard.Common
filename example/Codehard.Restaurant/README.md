# Codehard.Restaurant

An ordering example for .NET 10. The sample consumes the published Codehard 4.0.0-preview.4 packages and LanguageExt.Core 5.0.0-beta-78. It runs independently of the library solution. Only the persistence tests load EF Core.

Run from the repository root with the .NET 10 SDK and access to NuGet.org.

```sh
dotnet test example/Codehard.Restaurant/Codehard.Restaurant.slnx -c Release
```

## Follow one order

1. [Create a draft and confirm it](Ordering/Order.cs). A draft may be empty. Validation collects invalid input fields. Confirmation returns a new state and one event, or a failure for an empty order (1001) or a second confirmation (1002). The caller supplies IDs, timestamps and price snapshots.
2. [Revise and confirm](Ordering/ReviseAndConfirm.cs). If any replacement lines are invalid, `ReviseLines` returns error 1003 with all field errors and skips confirmation. Otherwise, `Confirm` receives the revised state. `DomainChange.Then` appends events in command order, even for equal timestamps. The staging callback runs only after both commands succeed. Clearing all lines is a valid edit, but trying to confirm that empty draft leaves the whole batch unstaged.
3. [Edit a persisted draft](Ordering.Persistence.Tests/DraftStore.cs). A fresh EF context loads the complete graph using `IncludeSeq`. It copies line values into an independent snapshot. `ReplaceChildren` reconciles the revision against tracked rows. In this fixture each menu item occurs at most once per draft. Database IDs remain in the adapter.
4. [Observe a completed effect](Ordering.Diagnostics.Tests/ConfirmDiagnostics.cs). Only the step, mapped guard, outcome and numeric code enter the trace. The logical path for known rejections is explicit. It is not a captured call stack. An unknown code gets no inferred origin.

| Scope | Executable evidence |
| --- | --- |
| R1.1 / DDD-A1 | [Confirmation and validation](Ordering.Tests/ConfirmOrderTests.cs) |
| R1.2 / DDD-A2 | [Event order, failed composition and coexistence with legacy entities](Ordering.Tests/ReviseAndConfirmTests.cs) |
| R2.1 / DDD-B1 | [SQL assertions, fresh read, unchanged draft, explicit clear and duplicate keys](Ordering.Persistence.Tests/DraftEditTests.cs) |
| R2.2 / DDD-B2 | [Aggregate concurrency, concurrent inserts, rollback, exact prices and HTTP result types](Ordering.Persistence.Tests/DraftEditTests.cs) |
| RX.1 / DIAG-A/B | [One effect execution with diagnostics disabled, no listener, a working listener and a throwing listener](Ordering.Diagnostics.Tests/ConfirmDiagnosticsTests.cs) |

## Inspect the SQL

```sh
dotnet test example/Codehard.Restaurant/Ordering.Persistence.Tests -c Release --logger "console;verbosity=detailed"
```

The draft persistence test starts with A, B and C. It keeps A, changes B's quantity to 7, removes C and inserts D. The test checks the SQL parameters by name and reloads the draft through a new context and checks the original version in the root UPDATE. SQLite keeps a shared open connection for the lifetime of each test.

## Concurrent draft edits (R2.2)

A caller supplies the version it read. [DraftEdit](Ordering.Persistence.Tests/DraftStore.cs) loads a fresh, complete tracked graph and exposes a detached order and its original version. A different caller version fails before reconciliation. A change to any line or the owned note increments the root token once. EF checks the old token and commits all writes in one SaveChanges transaction. A no-op rechecks the token without writing. Dispose the edit after a save attempt, reload on conflict and ask the caller to resolve it.

[DraftCommands](Ordering.Persistence.Tests/DraftCommands.cs) returns typed ASP.NET Core results. Tests call it directly without a web host.

| Line replacement | Result |
| --- | --- |
| Invalid line or the same menu item twice in one request | 400 before reconciliation |
| Caller supplies an old version or another writer commits first | 409, reload the draft before retrying |
| Two writers read version 1 and both add the same menu item | The winner gets 200 with version 2. The stale writer gets 409. |
| Same valid prices and lines replayed with the current version | 200 with the unchanged version and no writes |

### When two writers add the same item

A server batch can report a duplicate insert before EF observes that the root update matched zero rows. For the unique index `IX_Lines_DraftId_MenuItemId`, the adapter recognizes PostgreSQL error `23505` and SQL Server error `2601` identifying that index. After rollback it opens a fresh context to check the original version. A changed or deleted draft produces a concurrency conflict. If the version still matches, the original database error propagates. SQLite checks the root update before sending the insert.

All writers must follow the same version protocol. Direct SQL or bulk updates that bypass the root are outside this guarantee.

### Exact unit prices

[Order](Ordering/Order.cs) validates each price when creating or revising a draft. The sample accepts values from `0` through `99999999999999.9999` that fit `decimal(18,4)` exactly. For example, `10.12340` is valid and `10.12345` fails with `lines[i].unitPrice.invalid`. Validation rejects the entire replacement before saving so a database cannot silently round the price or advance the version on replay.

### PostgreSQL 16 and SQL Server 2022

The Restaurant workflow runs the same persistence tests on SQLite and in one job per server. Use only disposable databases. `EnsureCreated` initializes the schema and each test seeds a new order. The server runs leave those rows in place.

To reproduce, set RESTAURANT_PROVIDER to PostgreSQL or SqlServer and RESTAURANT_CONNECTION to a connection string for an empty, isolated test database. Run the following command from the repository root. Missing or unsupported configuration for a requested server fails the test.

```sh
dotnet test example/Codehard.Restaurant/Ordering.Persistence.Tests -c Release -p:RestaurantServers=true --logger "console;verbosity=detailed"
```

Unset both environment variables for the default SQLite run.

## Boundaries

The draft adapter does not store line positions. `Snapshot()` sorts lines by `MenuItemId`, so reordering alone raises `OrderLinesRevised` in memory but writes no rows and the new order is lost on reload.

The command tests use in-memory staging. The persistence experiment covers drafts only. Persisting confirmation events, end-to-end HTTP tests and a transactional outbox are follow-up work. The diagnostics probe is local to the example. No production package API is added.
