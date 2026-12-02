# TxnFuse

**One transaction. Multiple participants. One authoritative outcome.**

TxnFuse coordinates one local ADO.NET transaction across independently developed components.
Participants receive an explicit `ITransactionContext`; there is no ambient transaction lookup,
implicit connection fallback, distributed commit, or independent database schema.

## Package selection

| Package | Contents |
| --- | --- |
| `TxnFuse` | Dependency-only convenience package for Abstractions, Core, and DI |
| `TxnFuse.Abstractions` | Public contracts and typed outcomes |
| `TxnFuse.Core` | Provider-neutral ADO.NET coordinator |
| `TxnFuse.DependencyInjection` | Microsoft DI registration |
| `TxnFuse.Npgsql` | Npgsql connection factory, PostgreSQL classification, and DI registration |
| `TxnFuse.EntityFrameworkCore` | Optional EF Core relational enlistment helper |

All packages target `net10.0`. Npgsql, EF Core, and Dapper are not dependencies of the convenience
package. Dapper works through its standard `connection` and `transaction` arguments.

```powershell
dotnet add package TxnFuse --version 1.0.0-rc.1
dotnet add package TxnFuse.Npgsql --version 1.0.0-rc.1
dotnet add package TxnFuse.DependencyInjection --version 1.0.0-rc.1
dotnet add package TxnFuse.EntityFrameworkCore --version 1.0.0-rc.1
```

Install only the optional provider packages in use. The `TxnFuse` convenience package already
depends on Abstractions, Core, and DependencyInjection.

## PostgreSQL and dependency injection

The application creates and owns its long-lived `NpgsqlDataSource`; TxnFuse opens and disposes
individual connections created from it.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TxnFuse.DependencyInjection;
using TxnFuse.Npgsql.Extensions;

var services = new ServiceCollection();
services.AddSingleton(NpgsqlDataSource.Create(connectionString));
services.AddTxnFuse(options =>
{
    options.DefaultIsolationLevel = System.Data.IsolationLevel.ReadCommitted;
    options.DefaultTimeout = TimeSpan.FromSeconds(30);
});
services.AddTxnFuseNpgsql();
```

Resolve `ITransactionExecutor` for factory-owned work or `ITransactionCoordinator` when manually
establishing or joining a transaction. Register a provider-specific `ITransactionConnectionFactory`
before the provider registration if the application is not using `NpgsqlDataSource`.

## Execute multiple participants atomically

```csharp
TransactionResult<Guid> result = await executor.ExecuteAsync(
    async (transaction, cancellationToken) =>
    {
        Guid orderId = await orders.CreateAsync(request, transaction, cancellationToken);
        await inventory.ReserveAsync(orderId, transaction, cancellationToken);
        await outbox.EnqueueAsync(new OrderCreated(orderId), transaction, cancellationToken);
        return TransactionDecision<Guid>.Success(orderId);
    },
    cancellationToken: cancellationToken);

if (!result.IsCommitted)
{
    // Inspect OperationStatus, DatabaseOutcome, FailureStage and Exception.
}
```

For exception-based application failure, use the `ExecuteAsync` overload returning `T` and let the
exception propagate into a failed `TransactionResult<T>`. For non-exception failures, return
`TransactionDecision<T>.Failed(exception)`. A `null`, `false`, or default value is not a failure
signal. The result reports application status separately from the authoritative database outcome;
in particular, a successful delegate is not proof of commit.

## ADO.NET and Dapper

Every participant must assign both shared resources to its command. TxnFuse does not intercept
commands run outside its context.

```csharp
await using DbCommand command = transaction.Connection.CreateCommand();
command.Transaction = transaction.Transaction;
command.CommandText = "UPDATE inventory SET quantity = quantity - @quantity WHERE sku = @sku";
// Add provider parameters; execute with the supplied cancellation token.
await command.ExecuteNonQueryAsync(cancellationToken);

await transaction.Connection.ExecuteAsync(
    "INSERT INTO audit_log (event_id) VALUES (@eventId)",
    new { eventId },
    transaction.Transaction);
```

Repositories and independently maintained libraries only need to accept `ITransactionContext` or
the standard ADO.NET resources; they need not reference one another or TxnFuse implementation types.

## EF Core participation

Configure EF Core with the **same `DbConnection` instance**, then enlist. A provider-created
connection would not join this transaction.

```csharp
var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
    .UseNpgsql(transaction.Connection)
    .Options;
await using var db = new AppDbContext(dbOptions);
await using var enlistment = await db.EnlistTxnFuseAsync(transaction, cancellationToken);
db.Orders.Add(order);
await db.SaveChangesAsync(cancellationToken);
```

The helper rejects a different connection and a pre-existing, different EF transaction. The
returned EF wrapper does not own the underlying ADO.NET transaction. Do not configure an EF Core
execution strategy that independently retries a user transaction around TxnFuse replay; choose one
retry boundary.

## Caller-owned transactions and manual lifecycle

`BeginAsync(DbConnection)` requires an already-open caller connection. TxnFuse owns the new
transaction but not that connection. `JoinAsync(connection, transaction)` borrows both resources.
Ownership is exposed independently on the context. Borrowed resources are never committed,
rolled back, or disposed by TxnFuse.

For an external owner, use `ExecuteParticipantAsync` or pass the context directly to participating
components. A failure marks rollback-only but does not roll back the owner’s transaction. Before an
external commit, the owner must call `PrepareForExternalCommitAsync`; after performing its actual
commit or rollback, it must call `NotifyExternalCompletionAsync`. Those reported outcomes are
cooperative and are not independently verified by TxnFuse.

The owner may explicitly call `CommitAsync` or `RollbackAsync` only for a transaction started by
TxnFuse. Disposal rolls back an unfinished coordinator-owned transaction and releases the
transaction before its owned connection.

Raw `DbConnection` and `DbTransaction` access is an intentional trusted interoperability boundary.
Code holding those objects can commit, dispose, or misuse them outside TxnFuse’s control. A shared
connection is not made thread-safe by this library.

## Nested work and savepoints

`ExecuteJoinedAsync` joins the current transaction. A thrown failure marks it rollback-only, even
when the caller catches that exception. Overlapping nested operations on one context are rejected.

`ExecuteSavepointAsync` is opt-in. It uses provider savepoint APIs and generated internal names.
After a nested error, successful rollback-to-savepoint removes callbacks registered by that nested
work and allows the outer transaction to continue. Unsupported or failed savepoint recovery marks
the whole transaction rollback-only. PostgreSQL statement errors abort the transaction until
recovery to an existing savepoint succeeds.

## Cancellation, deadlines, and retries

`DefaultTimeout` (30 seconds) bounds the overall delegate and commit request. It requests
cancellation; it is not a hard provider timeout. `CleanupTimeout` bounds best-effort rollback and
cleanup independently of an already-cancelled application token. Commands created by consumers
must receive the context delegate's cancellation token themselves.

Retries are disabled for normal `ExecuteAsync`. `ExecuteWithRetryAsync` requires both explicit
`AllowReplay` and `IsOperationReplaySafe`, uses a fresh transaction per attempt, and preserves the
logical transaction ID while creating a new physical attempt ID. The default policy retries only
provider-classified transient failures with a known uncommitted outcome. Commit errors, uncertain
outcomes, caller-owned transactions, cancellation, and committed work are never replayed. A
replayable delegate must not perform non-repeatable external effects such as HTTP calls, emails, or
file writes.

## Notifications and diagnostics

Register `ITransactionObserver` implementations for before/after commit, before/after rollback,
and completion. Transaction-local callbacks are registered on `ITransactionContext`. Ordering is
registration order within each observer or callback group. Before-commit errors prevent commit;
after-commit errors are reported in `NotificationErrors` without changing the committed outcome or
triggering replay. Notifications are in-memory and are not durable or exactly-once across crashes.

Use the standard `ActivitySource` and `Meter` exposed by `TxnFuse.Core.TxnFuseDiagnostics`.
Consumers can subscribe with OpenTelemetry without adding an exporter dependency. Metrics avoid
transaction and correlation identifiers.

Durable messages that must commit atomically with application rows should be persisted through
TransactionalMessaging’s outbox API using this context’s same `DbConnection` and `DbTransaction`.
An after-commit callback is not an outbox substitute.

## Existing reusable-library interoperability

- **DbRouter 1.0.0:** adapt its scoped `IDbConnectionFactory<TKey>.Create()` result through a
  consumer-owned `ITransactionConnectionFactory`; it returns a closed connection and does not
  provide transaction coordination. Keep the selected connection fixed for the transaction.
- **OperationGuard 1.0.0-rc.1:** its `IOperationStore.CreateSession(connection, transaction)`
  accepts the shared ADO.NET resources. This enables consumer composition; OperationGuard continues
  to own its own idempotency lifecycle and retry semantics.
- **TransactionalMessaging 1.0.0-rc.1:** its outbox store accepts `DbConnection` and
  `DbTransaction`. Persist through the same transaction for atomicity; its dispatch/retry system
  remains independent.
- **MoneyExact 0.2.0:** unrelated to transaction coordination; no dependency is introduced.

No separate adapters or cross-repository project references are required. The above API
interoperability was inspected; reusable-library package-level integration tests are not included
in this release.

## Supported capabilities and limitations

- One local ADO.NET transaction, with explicit propagation.
- Provider-neutral ownership, lifecycle, savepoints, cancellation, outcomes, notifications, and
  retry extension points.
- Npgsql provider capabilities and PostgreSQL savepoint/failure classification.
- EF Core relational enlistment and Dapper interoperability.
- No distributed/cross-database transaction, ambient transaction, durable recovery workflow,
  built-in idempotency, outbox, broker, connection routing, or command interception.
- Commit acknowledgement loss is reported as `Uncertain`; application-level reconciliation and
  idempotency remain the consumer’s responsibility.

## Build and verification

```powershell
dotnet restore .\TxnFuse.slnx
dotnet build .\TxnFuse.slnx --configuration Release --no-restore
$env:TXNFUSE_TEST_CONNECTION_STRING = "Host=...;Database=...;Username=...;Password=..."
dotnet test .\TxnFuse.slnx --configuration Release --no-build --no-restore
```

The integration test connection must point only to an isolated test database.
