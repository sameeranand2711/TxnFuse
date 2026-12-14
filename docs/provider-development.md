# Developing a TxnFuse Database Provider Adapter

This guide describes the public extension surface implemented in TxnFuse `1.0.0-rc.3`.
It does not introduce or certify a provider adapter for a database beyond TxnFuse.Npgsql.

## Public package dependencies

A third-party adapter should normally reference:

- `TxnFuse.Abstractions` for `ITransactionProvider`,
  `ITransactionConnectionFactory`, contexts, options, and outcomes.
- `TxnFuse.Core` for `TransactionCoordinator` and `TxnFuseDiagnostics`.
- `TxnFuse.DependencyInjection` only if it adds `IServiceCollection` registration helpers.
- The selected ADO.NET provider package.

The adapter must not use internal Core types, reflection, or `InternalsVisibleTo`.

## Connection factory

Implement `ITransactionConnectionFactory`:

```csharp
public interface ITransactionConnectionFactory
{
    ValueTask<DbConnection> CreateConnectionAsync(
        CancellationToken cancellationToken = default);
}
```

Create a **new** connection for each call. The factory may create and open it, or return a closed
connection for TxnFuse to open. A factory connection is coordinator-owned and TxnFuse disposes it.
Do not cache or return a connection already used by another transaction.

## Provider implementation

Implement `ITransactionProvider`:

```csharp
public interface ITransactionProvider
{
    string Name { get; }

    bool SupportsSavepoints(DbTransaction transaction);

    bool CanUse(DbConnection connection, DbTransaction? transaction) => true;

    TransactionFailureKind ClassifyFailure(
        Exception exception,
        TransactionFailureStage stage);
}
```

`Name` appears in transaction identity and diagnostics. `CanUse` must verify provider-specific
connection and transaction types and, for supplied transactions, require
`ReferenceEquals(transaction.Connection, connection)`. It must not infer compatibility from
connection-string text.

`SupportsSavepoints` receives the actual transaction and may inspect provider capabilities or
transaction state. Core enables savepoints only if the `TransactionOptions.EnableSavepoints` option
is true and the provider returns true.

`ClassifyFailure` must not use exceptions at commit stage as an implicit rollback. Preserve the
failure-stage distinction:

- `Unknown`: outcome cannot be established.
- `Transient`: an eligible retry may be safe only after the core outcome and replay options
  confirm that the operation did not commit.
- `Permanent`: do not retry.
- `DefinitiveNonCommit`: report only if provider semantics guarantee no commit occurred.

PostgreSQL `NpgsqlTransactionProvider` treats serialization failures and deadlocks as transient.
Postgres and Npgsql exceptions are otherwise permanent or unknown according to stage. Commit-stage
exceptions are classified as unknown unless provider evidence is definitive.

## Isolation and transaction setup

Core passes `TransactionOptions.DefaultIsolationLevel` or a caller-supplied isolation level to
`DbConnection.BeginTransactionAsync`. The provider's `BeginTransactionAsync` implementation decides
whether that level is supported. Validate options before database work, but document provider-
specific mapping and unsupported levels in the adapter package.

Callers may override isolation for an individual `BeginAsync` call. A caller-owned transaction must
have the exact transaction and connection accepted by `ITransactionProvider.CanUse`.

## Savepoint behavior

Core:

1. Creates a generated internal savepoint name.
2. Calls `DbTransaction.SaveAsync(savepoint, cancellationToken)`.
3. Executes the nested delegate.
4. Rolls back and releases the savepoint on nested failure.
5. Releases the savepoint on success.
6. Removes callbacks registered by rolled-back savepoint work.

An adapter that does not support savepoints must return false. It must not replace savepoint
operations with independent commits or transactions.

Provider savepoint failure marks the enclosing transaction rollback-only. PostgreSQL transaction
aborted by a statement can be recovered only through an existing savepoint; caller catch-up does
not restore transaction usability.

## Dependency injection

TxnFuse supports both a legacy unkeyed composition and independent named or strongly typed keyed
configurations. Each named configuration binds its provider, connection factory, retry policy,
options, and observers to its key. It is resolved explicitly; TxnFuse does not route based on the
connection or infer which provider to use.

For a single unkeyed provider, the core registration remains singleton-based:

```csharp
services.AddTxnFuse(options =>
{
    options.DefaultIsolationLevel = IsolationLevel.ReadCommitted;
});
services.Replace(
    ServiceDescriptor.Singleton<ITransactionConnectionFactory>(
        new MyConnectionFactory()));
services.Replace(
    ServiceDescriptor.Singleton<ITransactionProvider, MyProvider>());
```

An adapter that provides a helper for this single-provider composition can call `services.AddTxnFuse`
and replace the unkeyed `ITransactionConnectionFactory` and `ITransactionProvider`. Do not remove
services that the application is not replacing unless the adapter explicitly owns the composition.

To register separate providers in one service collection, use named or strongly typed keys instead
of replacing the unkeyed provider:

```csharp
public sealed class OrdersDatabase { }
public sealed class AuditDatabase { }

services.AddTxnFuseConfiguration<OrdersDatabase>(
    builder => builder
        .UseProvider<OrdersProvider>()
        .UseConnectionFactory<OrdersConnectionFactory>());

services.AddTxnFuseConfiguration(
    "audit",
    builder => builder
        .UseProvider(new AuditProvider())
        .UseConnectionFactory(new AuditConnectionFactory()));
```

Provider and factory types can be activated by DI through `ActivatorUtilities`; supplied instances
are used as-is. The registrations are keyed singletons, so provider, factory, retry policy, and
observer implementations must be safe for their registered lifetime.

Consumers can use native Microsoft keyed DI or the TxnFuse resolver:

```csharp
ITransactionExecutor orders = serviceProvider
    .GetRequiredKeyedService<ITransactionExecutor>(typeof(OrdersDatabase));
ITransactionExecutor audit = serviceProvider
    .GetRequiredKeyedService<ITransactionExecutor>("audit");

ITransactionCoordinatorResolver resolver =
    serviceProvider.GetRequiredService<ITransactionCoordinatorResolver>();
ITransactionCoordinator ordersCoordinator = resolver.GetCoordinator<OrdersDatabase>();
ITransactionCoordinator auditCoordinator = resolver.GetCoordinator("audit");
```

Mark one named registration as `isDefault: true` if it should also serve unkeyed
`ITransactionCoordinator` and `ITransactionExecutor` consumers. Without an explicit named default,
any legacy unkeyed registration remains available; registration order does not select a default.

Custom retry policy:

```csharp
services.Replace(
    ServiceDescriptor.Singleton<ITransactionRetryPolicy, MyRetryPolicy>());
```

For a named configuration, set the policy on that configuration's builder with
`.UseRetryPolicy<MyRetryPolicy>()` or `.UseRetryPolicy(new MyRetryPolicy())`.

Custom observer:

```csharp
services.RemoveAll<ITransactionObserver>();
services.AddSingleton<ITransactionObserver, MyObserver>();
```

The `Replace` and `RemoveAll` examples above customize the unkeyed composition. Named configuration
observers are attached per key using `.AddObserver<TObserver>()` or
`.AddObserver(new MyObserver())`. Different keyed configurations can coordinate their own local
transactions, but they do not create a distributed or cross-database atomic transaction.

## Retry and replay obligations

`ITransactionRetryPolicy.ShouldRetry` receives the completed attempt count and previous database
outcome. Adapter policies must not replay:

- `TransactionOutcome.Committed`.
- `TransactionOutcome.Uncertain`.
- commit-stage failures.
- caller-owned transactions.
- after-commit notification failure.
- permanent failures.
- cancelled operations.
- delegates not authorized by `TransactionExecutionOptions`.

External HTTP calls, email, files, and other side effects are not made transactional by replay.
The caller must establish replay safety before setting both:

```csharp
AllowReplay = true
IsOperationReplaySafe = true
```

## Lifecycle observers

Implement `ITransactionObserver` only if the adapter or application needs lifecycle notifications:

```csharp
ValueTask BeforeCommitAsync(
    TransactionIdentity identity,
    CancellationToken cancellationToken);

ValueTask AfterCommitAsync(
    TransactionIdentity identity,
    CancellationToken cancellationToken);

ValueTask BeforeRollbackAsync(
    TransactionIdentity identity,
    CancellationToken cancellationToken);

ValueTask AfterRollbackAsync(
    TransactionIdentity identity,
    CancellationToken cancellationToken);

ValueTask OnCompletionAsync(
    TransactionIdentity identity,
    TransactionOutcome outcome,
    CancellationToken cancellationToken);
```

Observers are trusted in-process callbacks. Before-commit callbacks receive
`ITransactionPreparationContext`, which deliberately has no nested-operation or callback-
registration methods. It exposes the active transaction and allows `MarkRollbackOnly` to veto
commit; throwing also vetoes commit. After-commit callbacks cannot change the already-confirmed
database outcome. Callback and observer failures are collected in
`TransactionResult.NotificationErrors`.

Completion observers receive the independent deadline from
`TransactionOptions.NotificationTimeout`. When it expires, TxnFuse cancels the notification token,
skips remaining observers, and stops awaiting without changing the authoritative database outcome.
An observer that ignores its cancellation token may continue running in the background.

## Caller-owned transactions

Joining validates:

- connection state is open;
- transaction is associated with exactly the supplied connection;
- provider `CanUse` accepts the pair;
- transaction provider compatibility.

The adapter must not rely on connection-string equality. It must not take ownership of or dispose
caller resources.

After successful `PrepareForExternalCommitAsync`, the external context is frozen: coordinated
participant work is rejected. Repeating preparation is an idempotent no-op and callbacks are not
run again. Reporting a committed outcome requires successful preparation; rollback and uncertain
outcomes may be reported while active or prepared.

## Independent package validation

Before release, verify:

- a connection is opened and closed as expected;
- the exact `DbConnection` and `DbTransaction` are used by Dapper or raw ADO.NET;
- `CanUse` rejects unrelated connection/transaction types;
- isolation unsupported by the database is rejected or documented;
- savepoints are either demonstrated or declared unsupported;
- statement failure and transaction-aborted behavior are demonstrated;
- commit and rollback outcomes are distinguishable;
- commit-time exceptions are classified conservatively;
- custom retry policy uses no uncertain or caller-owned replay;
- DI resolves one provider/factory pair and no internal TxnFuse types are referenced;
- package dependencies contain no convenience/Npgsql/EF/Dapper dependencies unless intentional.
