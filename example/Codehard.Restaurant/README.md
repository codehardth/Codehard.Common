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
| RX.1 / DIAG-A/B | [One effect execution with diagnostics disabled, no listener, a working listener and a throwing listener](Ordering.Diagnostics.Tests/ConfirmDiagnosticsTests.cs) |

## Inspect the SQL

```sh
dotnet test example/Codehard.Restaurant/Ordering.Persistence.Tests -c Release --logger "console;verbosity=detailed"
```

The SQLite test starts with A, B and C. It keeps A, changes B's quantity to 7, removes C and inserts D. The test checks the SQL parameters by name and reloads the draft through a new context on the same open connection.

## Boundaries

The SQLite adapter does not store line positions. `Snapshot()` sorts lines by `MenuItemId`, so reordering alone raises `OrderLinesRevised` in memory but writes no rows and the new order is lost on reload.

The command tests use in-memory staging. The SQLite adapter is a separate draft-only experiment. It does not persist confirmation events or protect against concurrent writers. Aggregate version checks, additional providers, HTTP and a transactional outbox are follow-up work. The diagnostics probe is local to the example. No production package API is added.
