# TxnFuse

**One transaction. Multiple participants. One authoritative outcome.**

TxnFuse coordinates one local ADO.NET transaction across independently developed application
components and NuGet libraries. Components receive an explicit `ITransactionContext` and use its
exact `DbConnection` and `DbTransaction`:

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
```

TxnFuse is an in-process transaction coordinator. It does not route connections, discover
transactions implicitly, create distributed transactions, or make independent writes atomic across
multiple databases. Database routing belongs to libraries such as DbRouter; TxnFuse may receive
the already-selected connection and coordinate it.

There is no ambient `TransactionScope` or `AsyncLocal` discovery. Explicit context propagation is
the standard participation mechanism.

## Contents

- [Package selection](#package-selection)
- [Installation and dependency injection](#installation-and-dependency-injection)
- [Supported database providers](#supported-database-providers)
- [Provider-independent architecture](#provider-independent-architecture)
- [Developing Your Own Database Provider Adapter](#developing-your-own-database-provider-adapter)
- [Customizing individual capabilities](#customizing-individual-capabilities)
- [Using multiple database providers](#using-multiple-database-providers)
- [Ownership and caller-owned participation](#ownership-and-caller-owned-participation)
- [Provider capabilities and failure handling](#provider-capabilities-and-failure-handling)
- [Retries and replay safety](#retries-and-replay-safety)
- [Reusable-library interoperability](#reusable-library-interoperability)
- [Diagnostics](#diagnostics)
- [Limitations and non-goals](#limitations-and-non-goals)

## Package selection

All packages target `net10.0`. The package candidate version for this branch is `1.0.0-rc.3`:

| Package | Responsibility | Required dependencies | Consumption |
| --- | --- | --- | --- |
| `TxnFuse` | Dependency-only convenience package | Abstractions, Core, DependencyInjection | Optional aggregate for applications using core coordination and DI |
| `TxnFuse.Abstractions` | Public contracts, contexts, options, identities, outcomes | Microsoft .NET dependencies only | Independent component/adapters that should not reference Core |
| `TxnFuse.Core` | Provider-neutral ADO.NET lifecycle and coordination | Abstractions | Direct or DI-based coordinator use |
| `TxnFuse.DependencyInjection` | Microsoft DI registration | Core, Abstractions, DI abstractions | Applications using `IServiceCollection` |
| `TxnFuse.Npgsql` | Npgsql factory, PostgreSQL provider capability/failure classification | Abstractions, Core, `Npgsql`, DI | PostgreSQL applications |
| `TxnFuse.EntityFrameworkCore` | EF Core enlistment helper | Abstractions, Core, EF Core relational packages | Applications using EF Core with the shared TxnFuse connection |

Install only what the application uses:

```powershell
dotnet add package TxnFuse --version 1.0.0-rc.3
dotnet add package TxnFuse.Npgsql --version 1.0.0-rc.3
dotnet add package TxnFuse.EntityFrameworkCore --version 1.0.0-rc.3
```

The convenience package has no runtime assembly and no dependency on Npgsql, EF Core, Dapper,
OperationGuard, DbRouter, or TransactionalMessaging. It includes only the Abstractions, Core, and
DependencyInjection dependencies shown above.

## Installation and dependency injection

### Multiple named and strongly typed configurations

One application host can register independent transaction configurations. String keys and strongly
typed keys may coexist, and only an explicitly designated configuration becomes the default
unkeyed consumption target.

```csharp
public sealed class OrdersDatabase;
public sealed class InventoryDatabase;

NpgsqlDataSource orders = NpgsqlDataSource.Create(ordersConnectionString);
NpgsqlDataSource inventory = NpgsqlDataSource.Create(inventoryConnectionString);

services.AddTxnFuseNpgsql(
    "orders",
    orders,
    options => options.DefaultTimeout = TimeSpan.FromSeconds(20),
    isDefault: true);

services.AddTxnFuseNpgsql<InventoryDatabase>(
    inventory,
    options => options.DefaultTimeout = TimeSpan.FromSeconds(45));
```

Native Microsoft keyed DI consumes a named coordinator or executor:

```csharp
ITransactionExecutor orders = serviceProvider
    .GetRequiredKeyedService<ITransactionExecutor>("orders");

[FromKeyedServices(typeof(InventoryDatabase))]
ITransactionCoordinator inventoryCoordinator
```

The strongly typed key for `TDatabase` is `typeof(TDatabase)`. Dynamic consumption can use the
small TxnFuse resolver abstraction:

```csharp
ITransactionCoordinatorResolver resolver =
    serviceProvider.GetRequiredService<ITransactionCoordinatorResolver>();

ITransactionCoordinator orders = resolver.GetCoordinator("orders");
ITransactionCoordinator inventory = resolver.GetCoordinator<InventoryDatabase>();
ITransactionCoordinator defaultCoordinator = resolver.GetDefaultCoordinator();
ITransactionExecutor defaultExecutor = resolver.GetDefaultExecutor();
```

Named registrations use copied `TransactionOptions` values, so isolation, timeout, savepoints,
observers and retry defaults do not unintentionally leak between configurations. The
`TransactionExecutionOptions` passed to `ExecuteWithRetryAsync` can also vary by call; a
configuration may set `options.DefaultExecutionOptions`.

Custom providers and factories can be composed independently:

```csharp
services.AddTxnFuseConfiguration(
    "audit",
    builder => builder
        .UseProvider(new MyTransactionProvider())
        .UseConnectionFactory(new MyConnectionFactory())
        .UseRetryPolicy(new MyRetryPolicy())
        .AddObserver(new MyTransactionObserver())
        .Configure(options =>
        {
            options.DefaultIsolationLevel = IsolationLevel.Serializable;
            options.DefaultTimeout = TimeSpan.FromSeconds(10);
        }));

// Provider/factory implementation types can also be activated by DI:
services.AddTxnFuseConfiguration<MyDatabase>(
    builder => builder
        .UseProvider<MyProvider>()
        .UseConnectionFactory<MyConnectionFactory>()
        .UseRetryPolicy<MyRetryPolicy>());
```

Duplicate keys, multiple explicit defaults and unknown identities are rejected clearly. If no
named default exists, legacy unkeyed registration remains available; the dynamic default resolver
does not infer a default from registration order. String configuration keys are trimmed before
registration, keyed resolution and duplicate detection; whitespace-only keys are invalid.

A connection factory is optional for named configurations that only use caller-supplied open
connections or join caller-owned transactions. Factory-owned `BeginAsync()` and delegate execution
fail clearly if no factory is configured.

Separate named configurations coordinate independent local transactions only. They do not create
cross-database atomicity or distributed commit semantics. A transaction participating operation
must use the actual connection and transaction and cannot be reused across incompatible
configuration identities.

### Core registration

```csharp
using Microsoft.Extensions.DependencyInjection;
using TxnFuse.DependencyInjection;

services.AddTxnFuse(options =>
{
    options.DefaultIsolationLevel = IsolationLevel.ReadCommitted;
    options.DefaultTimeout = TimeSpan.FromSeconds(30);
    options.CleanupTimeout = TimeSpan.FromSeconds(10);
    options.NotificationTimeout = TimeSpan.FromSeconds(5);
});
```

Core services are registered as singleton services:

- `TransactionOptions`
- `ITransactionProvider`
- `ITransactionRetryPolicy`
- `ITransactionObserver` registrations
- `TransactionCoordinator`
- `ITransactionCoordinator`
- `ITransactionExecutor`
- `ITransactionConnectionFactory`, if supplied

`AddTxnFuse` uses `TryAdd`, and the `TransactionOptions` registration uses `Replace`. Replacing
individual capabilities with `Replace` or `RemoveAll` is appropriate for one selected provider;
registration order matters. The EF Core helper is scoped.

Core can also receive a connection factory directly:

```csharp
ITransactionConnectionFactory factory = new MyConnectionFactory();

services.AddTxnFuse(
    options => options.DefaultTimeout = TimeSpan.FromSeconds(30),
    connectionFactory: factory);
```

### PostgreSQL registration

The application owns a long-lived `NpgsqlDataSource`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TxnFuse.DependencyInjection;
using TxnFuse.Npgsql.Extensions;

services.AddSingleton(NpgsqlDataSource.Create(connectionString));
services.AddTxnFuse(options =>
{
    options.DefaultIsolationLevel = System.Data.IsolationLevel.ReadCommitted;
    options.DefaultTimeout = TimeSpan.FromSeconds(30);
});
services.AddTxnFuseNpgsql();
```

`AddTxnFuseNpgsql` replaces `ITransactionProvider` with `NpgsqlTransactionProvider` and supplies an
`ITransactionConnectionFactory` that opens connections from the application-owned
`NpgsqlDataSource`. The data source itself remains caller-owned.

For EF Core:

```csharp
using TxnFuse.EntityFrameworkCore;

services.AddTxnFuseEntityFrameworkCore();
```

Resolve `ITransactionExecutor` for normal delegate execution or `ITransactionCoordinator` for
manual `BeginAsync`/`JoinAsync` operations.

An `ITransactionExecutor` delegate receives a participant-only `ITransactionContext`, not the
owner scope. It cannot commit, roll back, or dispose the coordinator-owned transaction through the
TxnFuse API. Raw `DbConnection` and `DbTransaction` access remains a trusted boundary.

## Supported database providers

This table describes implemented adapters only; compatibility is not inferred from a provider being
an ADO.NET implementation.

| Database | ADO.NET provider | Dedicated TxnFuse adapter | Generic compatibility | Verification status |
| --- | --- | --- | --- | --- |
| PostgreSQL | `Npgsql` / `NpgsqlDataSource` | `TxnFuse.Npgsql` | Yes | Actual PostgreSQL 17 integration verification |
| Microsoft SQL Server | Microsoft.Data.SqlClient or another ADO.NET provider | None | Potential only | Not verified in this repository |
| MySQL | MySqlConnector or another provider | None | Potential only | Not verified |
| MariaDB | MySqlConnector or another provider | None | Potential only | Not verified |
| SQLite | Microsoft.Data.Sqlite or another provider | None | Potential only | Not verified |
| Oracle | Oracle provider or another ADO.NET provider | None | Potential only | Not verified |
| IBM Db2 | IBM or another ADO.NET provider | None | Potential only | Not verified |

A provider may be usable generically when it provides open `DbConnection` and `DbTransaction`
implementations and reliable asynchronous operation methods. Generic compatibility does not prove
savepoint behavior, aborted-transaction recovery, isolation support, or conservative failure
classification. A dedicated adapter supplies provider-specific `ITransactionProvider`
implementation and a public `ITransactionConnectionFactory`.

## Provider-independent architecture

```text
application component
        |
        v
ITransactionContext / ITransactionExecutor
        |
        v
TxnFuse.Abstractions
        |
        v
TxnFuse.Core  ----  ITransactionProvider
        |            ITransactionConnectionFactory
        |            ITransactionRetryPolicy
        |            ITransactionObserver
        v
TxnFuse.DependencyInjection
        |
        +--> TxnFuse.Npgsql
        +--> TxnFuse.EntityFrameworkCore
        +--> independently packaged third-party adapter
```

- **Abstractions:** public contracts and result types.
- **Core:** ADO.NET transaction establishment, ownership, lifecycle, nested joins/savepoints,
  retries, outcomes, cleanup, and diagnostics.
- **DependencyInjection:** registration of the default or replacement singleton capabilities.
- **Npgsql:** PostgreSQL-specific connection acquisition, provider checks, savepoint support, and
  transient/permanent failure classification.
- **EntityFrameworkCore:** enlist a consumer-owned `DbContext` in the exact TxnFuse connection and
  transaction.
- **External adapters:** implement public abstractions and register replacements; no Core or
  provider assembly source modifications are required for the public extension seam.

## Developing Your Own Database Provider Adapter

An independent adapter can be a NuGet package or a project in the application repository. It must
not reference TxnFuse internal classes or source code.

1. Create a `net10.0` class library.
2. Reference `TxnFuse.Abstractions` for contracts and `TxnFuse.Core` for public
   `TransactionCoordinator` and diagnostics. Reference `TxnFuse.DependencyInjection` if the adapter
   provides convenient `IServiceCollection` registration.
3. Reference one ADO.NET provider such as `Microsoft.Data.SqlClient`, MySqlConnector,
   `Microsoft.Data.Sqlite`, Oracle's provider, or an IBM provider.
4. Implement `ITransactionConnectionFactory` to create and open a usable connection. TxnFuse opens
   a returned connection if it is not already open and disposes a factory-owned connection.
5. Implement `ITransactionProvider`:
   - stable `Name`;
   - `SupportsSavepoints(DbTransaction)`;
   - `CanUse(connection, transaction)`; validate exact provider types and transaction connection;
   - `ClassifyFailure(exception, stage)`.
6. Register isolation levels that your provider and selected database version support. The core
   passes `IsolationLevel` to `DbConnection.BeginTransactionAsync` and validates enum values, but
   cannot determine provider support.
7. Implement savepoints only by reporting them as supported after verifying the provider
   transaction supports `DbTransaction.SaveAsync`, `RollbackAsync(savepoint)`, and
   `ReleaseAsync(savepoint)`. Core does not offer a custom savepoint implementation interface.
   Unsupported savepoints must make `SupportsSavepoints` return false and must not silently start
   a new transaction.
8. Classify provider exceptions conservatively. `DefinitiveNonCommit` is appropriate only when the
   provider guarantees that commit did not occur. Commit-time exceptions should normally be
   `Unknown` unless provider semantics establish a confirmed non-commit.
9. Distribute the adapter through its own NuGet package with versioned ADO.NET and TxnFuse
   dependencies. Do not package TxnFuse convenience/EF/Npgsql dependencies unless the adapter
   genuinely needs them.

### Complete public Npgsql adapter example

This example reuses Npgsql; it demonstrates third-party registration and does not certify a new
database:

```xml
<ItemGroup>
  <PackageReference Include="TxnFuse.Abstractions"
                    Version="1.0.0-rc.3" />
  <PackageReference Include="TxnFuse.Core"
                    Version="1.0.0-rc.3" />
  <PackageReference Include="TxnFuse.DependencyInjection"
                    Version="1.0.0-rc.3" />
  <PackageReference Include="Npgsql"
                    Version="10.0.0" />
</ItemGroup>
```

```csharp
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;
using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TxnFuse.Core;

public sealed class SampleNpgsqlConnectionFactory(NpgsqlDataSource dataSource)
    : ITransactionConnectionFactory
{
    public async ValueTask<DbConnection> CreateConnectionAsync(
        CancellationToken cancellationToken = default) =>
        await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
}

public sealed class SampleNpgsqlProvider : ITransactionProvider
{
    public string Name => "sample-npgsql";

    public bool CanUse(DbConnection connection, DbTransaction? transaction) =>
        connection is NpgsqlConnection
        && (transaction is null or NpgsqlTransaction)
        && (transaction is null || ReferenceEquals(transaction.Connection, connection));

    public bool SupportsSavepoints(DbTransaction transaction) =>
        transaction is NpgsqlTransaction;

    public TransactionFailureKind ClassifyFailure(
        Exception exception,
        TransactionFailureStage stage)
    {
        if (exception is PostgresException postgres
            && postgres.SqlState is PostgresErrorCodes.SerializationFailure
                or PostgresErrorCodes.DeadlockDetected)
        {
            return TransactionFailureKind.Transient;
        }

        if (stage == TransactionFailureStage.Commit)
            return TransactionFailureKind.Unknown;

        return exception is NpgsqlException { IsTransient: true } or TimeoutException
            ? TransactionFailureKind.Transient
            : TransactionFailureKind.Unknown;
    }
}

public static class SampleAdapterServiceCollectionExtensions
{
    public static IServiceCollection AddSampleAdapter(
        this IServiceCollection services,
        NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);

        services.AddTxnFuse();
        services.AddSingleton(dataSource);
        services.Replace(
            ServiceDescriptor.Singleton<ITransactionConnectionFactory>(
                new SampleNpgsqlConnectionFactory(dataSource)));
        services.Replace(
            ServiceDescriptor.Singleton<ITransactionProvider, SampleNpgsqlProvider>());
        return services;
    }
}
```

The application consumes only public packages:

```csharp
await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);
services.AddSampleAdapter(dataSource);

await using ServiceProvider provider = services.BuildServiceProvider();
ITransactionExecutor executor =
    provider.GetRequiredService<ITransactionExecutor>();
```

Detailed obligations and example code are in
[provider-development.md](docs/provider-development.md).

## Customizing individual capabilities

### Connection acquisition

Pass an `ITransactionConnectionFactory` to `AddTxnFuse`, or replace
`ITransactionConnectionFactory` in a service collection:

```csharp
services.AddTxnFuse();
services.Replace(ServiceDescriptor.Singleton<ITransactionConnectionFactory>(
    new MyConnectionFactory()));
```

The singleton factory must create a new connection for every factory-owned transaction. TxnFuse
opens it and disposes an owned connection at completion.

### Transaction-provider behavior and failure classification

Replace `ITransactionProvider` with a custom implementation:

```csharp
services.AddTxnFuse();
services.Replace(ServiceDescriptor.Singleton<ITransactionProvider, MyProvider>());
```

`ITransactionProvider.SupportsSavepoints` only enables/disables the provider savepoint path.
`CanUse` should validate exact connection/provider types and exact transaction connection identity.
It must not infer compatibility from connection-string equality.

### Retry policy

Replace `ITransactionRetryPolicy`:

```csharp
services.AddTxnFuse();
services.Replace(
    ServiceDescriptor.Singleton<ITransactionRetryPolicy, MyRetryPolicy>());
```

The default policy retries only explicitly replay-safe transient failures with a known
`NotStarted` or `RolledBack` database outcome. Implementations should preserve the same safety
boundaries.

### Lifecycle observers

The DI container can contain multiple `ITransactionObserver` implementations:

```csharp
services.AddTxnFuse();
services.RemoveAll<ITransactionObserver>();
services.AddSingleton<ITransactionObserver, MyObserver>();
```

Observers run as snapshot entries and receive only `TransactionIdentity`, cancellation, and known
database outcome where applicable. Before-commit and before-rollback errors affect commit/rollback;
after-commit notification errors are reported without changing the confirmed commit. A
before-commit callback receives `ITransactionPreparationContext`: it may inspect the active
transaction, issue commands through the raw ADO.NET resources, or veto the operation with
`MarkRollbackOnly`; it cannot start nested work or register callbacks. Throwing also vetoes commit.

`NotificationTimeout` gives completion observers an independent cancellation deadline. TxnFuse
cancels the notification token, skips any remaining observers, and stops awaiting at that deadline.
It records a timeout in `NotificationErrors` without changing the authoritative outcome. An observer
that ignores its token may continue in the background.

### Savepoints

Savepoints are controlled by `TransactionOptions.EnableSavepoints` and
`ITransactionProvider.SupportsSavepoints(DbTransaction)`. Core generates internal savepoint names
and uses provider-implemented ADO.NET savepoint operations. There is no public custom savepoint
API. Set `EnableSavepoints = false` when savepoints must not be used.

### Diagnostics

Diagnostics use public `TxnFuse.Core.TxnFuseDiagnostics` members. `ITransactionObserver` is the
public lifecycle extension point. There is no structured logging package or custom logger contract.

### Provider selection

The standard unkeyed DI registration provides one selected `ITransactionProvider`,
`ITransactionConnectionFactory`, and `TransactionCoordinator`.

Applications that need multiple configurations can register independent named or strongly typed
configurations. Each key can select its own provider, connection factory, retry policy, options,
and observers. Resolve the configuration explicitly through Microsoft keyed DI or
`ITransactionCoordinatorResolver`; TxnFuse does not infer a provider from the connection or execute
an implicit route.

## Using multiple database providers

Named and strongly typed DI configurations support separate local transactions for independent
providers or database instances:

```csharp
services.AddTxnFuseConfiguration(
    "orders",
    builder => builder
        .UseProvider(new OrdersProvider())
        .UseConnectionFactory(new OrdersConnectionFactory()));

services.AddTxnFuseConfiguration<InventoryDatabase>(
    builder => builder
        .UseProvider(new InventoryProvider())
        .UseConnectionFactory(new InventoryConnectionFactory()));

ITransactionExecutor orders = serviceProvider
    .GetRequiredKeyedService<ITransactionExecutor>("orders");
ITransactionExecutor inventory = serviceProvider
    .GetRequiredKeyedService<ITransactionExecutor>(typeof(InventoryDatabase));
```

This allows one application host to coordinate separate transactions in separate database contexts.
It does not make those contexts one atomic transaction. Cross-provider distributed commit semantics,
automatic provider discovery, and database connection routing are not provided; the application
must select the configuration and use its actual shared connection and transaction.

## Ownership and caller-owned participation

Ownership of connection and transaction is tracked independently:

| Operation | Connection owner | Transaction owner |
| --- | --- | --- |
| Coordinator + configured factory | Coordinator | Coordinator |
| `BeginAsync(open connection)` | Caller | Coordinator |
| `JoinAsync(connection, transaction)` | Caller | Caller |
| Joined/nested operation | Existing owner | Existing owner |

`BeginAsync(DbConnection)` requires the caller's connection to be open. TxnFuse starts and owns the
transaction but does not dispose the borrowed connection.

`JoinAsync` validates exact connection identity, provider compatibility, and connection usability.
Borrowed resources are never committed, rolled back, or disposed by TxnFuse. Participants use
`ExecuteParticipantAsync`; rollback-only state is cooperative and does not roll back the caller's
whole transaction. If a TxnFuse scope is passed to `ExecuteParticipantAsync`, its delegate receives
the participant-only context rather than the owner scope.

For an external owner:

1. Call `PrepareForExternalCommitAsync` to run pre-commit callbacks.
2. Successful preparation freezes coordinated work; repeating preparation is an idempotent no-op
   and does not rerun callbacks.
3. Perform the actual commit or rollback using the caller-owned provider transaction.
4. Call `NotifyExternalCompletionAsync` with the outcome known to the owner.

Report a commit only after successful preparation. Rollback or uncertain outcomes may be reported
without preparation. The external outcome is reported by the owner and is not independently
verified. Raw
`DbConnection` and `DbTransaction` access is a trusted interoperability boundary. TxnFuse cannot
prevent consumer code from committing, disposing, or misusing those objects, and it does not make a
shared connection thread-safe.

## Provider capabilities and failure handling

Generic ADO.NET operations include connection acquisition, opening, transaction begin/commit/
rollback, commands, isolation levels, and cancellation support where the provider implements its
contract. Provider adapters must consider:

- Isolation-level support and provider exceptions.
- Savepoint creation, rollback, and release.
- PostgreSQL-style aborted transaction behavior.
- Deadlock and serialization failures.
- Connection and timeout failures.
- Async operation and cancellation support.
- Commit acknowledgement loss.

Adapter authors must conservatively report `TransactionFailureKind.Unknown` when the commit outcome
cannot be established. They must not report all commit exceptions as rollback.

Provider-specific savepoint support is declared with `ITransactionProvider.SupportsSavepoints`.
When it is unsupported or fails, the core marks the transaction rollback-only or throws; it never
silently creates an independent transaction.

Transaction outcomes are separate from application operation status:

| Concept | Meaning |
| --- | --- |
| `NotStarted` | No transaction resource was established |
| `PendingOwnerCompletion` | Caller owner must perform/report finalization |
| `Committed` | Commit was confirmed by TxnFuse |
| `RolledBack` | Rollback was confirmed |
| `Uncertain` | Commit or rollback outcome could not be established |
| `Succeeded` / `Failed` / `Cancelled` | Application delegate status |

`TransactionResult<T>` retains `Exception`, `FailureStage`, `FailureKind`, notification errors,
cleanup errors, elapsed time, and rollback-only state.

## Retries and replay safety

Normal `ExecuteAsync` never retries. `ExecuteWithRetryAsync` requires:

```csharp
var execution = new TransactionExecutionOptions
{
    AllowReplay = true,
    IsOperationReplaySafe = true,
    MaximumAttempts = 2,
    InitialRetryDelay = TimeSpan.FromMilliseconds(100),
    MaximumRetryDelay = TimeSpan.FromSeconds(5),
    UseJitter = true
};
```

The default retry policy and default provider-classification logic do not replay commit-stage
failures or uncertain outcomes. Caller-owned transactions use `ExecuteParticipantAsync` and are not
eligible for retry. A replayed delegate must have no external side effects that are unsafe to run
twice.

Retries create a fresh transaction and preserve the logical transaction ID with a new physical
attempt ID. Custom retry policies implement `ITransactionRetryPolicy` and receive the previous
database outcome and failure stage.

## Reusable-library interoperability

- **DbRouter:** use its selected connection/factory result to supply a
  `ITransactionConnectionFactory`. DbRouter does not make selected connections participate in the
  same authoritative transaction; composition is consumer-side.
- **OperationGuard:** APIs inspected as accepting `DbConnection` and `DbTransaction` through
  operation-session creation. Pass the same TxnFuse resources; TxnFuse and OperationGuard retain
  separate transaction and idempotency responsibilities.
- **TransactionalMessaging:** its outbox APIs accept `DbConnection` and `DbTransaction`. Persist
  durable outbox records using exactly those resources so application writes commit atomically.
- **MoneyExact:** independent of transaction coordination and is not a TxnFuse dependency.

Reusable-library package-level integration remains unverified unless separately tested. No cross-
repository package references are required.

## Diagnostics

TxnFuse exposes standard .NET diagnostics through `TxnFuse.Core.TxnFuseDiagnostics`:

- ActivitySource: `TxnFuse`
- Meter: `TxnFuse`
- Activity name: `transaction.execute`
- Counters/histogram: `txnfuse.transactions`, `txnfuse.transaction.duration`
- Trace tags:
  `txnfuse.transaction.id`
  `txnfuse.attempt.id`
  `txnfuse.provider`
  `txnfuse.operation.status`
  `txnfuse.database.outcome`
  `txnfuse.failure.stage`

```csharp
using System.Diagnostics;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;

var activitySource = new ActivityListener
{
    ShouldListenTo = source => source.Name == "TxnFuse",
    Sample = static (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData
};
ActivitySource.AddActivityListener(activitySource);

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource("TxnFuse"))
    .WithMetrics(metrics => metrics
        .AddMeter("TxnFuse"));
```

Transaction identity and duration use the public implementation as instrumented. Consumers should
apply their own telemetry export/redaction policy.

## Limitations and non-goals

- No distributed transaction or cross-database atomic commit.
- No database connection routing or automatic provider discovery. Named/keyed provider selection
  requires an explicit registered key.
- No independent idempotency, outbox, durable workflow, or recovery database.
- No universal interception of commands run directly on an exposed raw connection.
- EF Core, Dapper, and provider package support depend on consumer enlistment using the exact
  shared connection and transaction.
- Direct commands and direct provider commits remain outside TxnFuse's ability to intercept.
- PostgreSQL 17 is the database version with runtime integration evidence in this repository.
- SQL Server, MySQL, MariaDB, SQLite, Oracle, and Db2 adapters are not supplied or certified.
- In-memory callbacks and notifications are not durable exactly-once delivery.
- Cleanup timeout requests bounded cancellation but does not guarantee a hard provider timeout.
