using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using TxnFuse.Core;
using TxnFuse.DependencyInjection;
using TxnFuse.Abstractions.Defaults;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Models;
using TxnFuse.Abstractions.Options;

namespace TxnFuse.Tests;

public sealed class TransactionOptionsTests
{
    [Fact]
    public void DefaultsAreConservative()
    {
        var options = new TransactionOptions();

        Assert.Equal(System.Data.IsolationLevel.ReadCommitted, options.DefaultIsolationLevel);
        Assert.Equal(TimeSpan.FromSeconds(30), options.DefaultTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.NotificationTimeout);
        Assert.False(new DefaultTransactionProvider().ClassifyFailure(
            new IOException("lost commit acknowledgement"),
            TransactionFailureStage.Commit) == TransactionFailureKind.DefinitiveNonCommit);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void InvalidTimeoutIsRejectedBeforeConnectionAcquisition(int seconds)
    {
        var options = new TransactionOptions { DefaultTimeout = TimeSpan.FromSeconds(seconds) };

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }

    [Fact]
    public void NotificationTimeoutBeyondRuntimeTimerRangeIsRejected()
    {
        var options = new TransactionOptions { NotificationTimeout = TimeSpan.FromDays(50) };

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }

    [Fact]
    public async Task AmbiguousCommitIsUncertainAndNeverReplayed()
    {
        var connection = new FakeConnection(
            commitFailure: new IOException("commit acknowledgement lost"),
            rollbackFailure: new InvalidOperationException("ambiguous commit cannot be rolled back safely"));
        var observer = new RecordingObserver { ThrowOnCompletion = true };
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new TransientCommitFailureProvider(),
            observers: [observer],
            connectionFactory: new FakeConnectionFactory(connection));
        var execution = new TransactionExecutionOptions
        {
            AllowReplay = true,
            IsOperationReplaySafe = true,
            MaximumAttempts = 3,
            InitialRetryDelay = TimeSpan.Zero,
            MaximumRetryDelay = TimeSpan.Zero,
            UseJitter = false
        };
        int participantCalls = 0;

        TransactionResult<int> result = await coordinator.ExecuteWithRetryAsync(
            (_, _) =>
            {
                participantCalls++;
                return ValueTask.FromResult(TransactionDecision<int>.Success(1));
            },
            execution);

        Assert.Equal(TransactionOutcome.Uncertain, result.DatabaseOutcome);
        Assert.Equal(TransactionFailureStage.Commit, result.FailureStage);
        Assert.Equal(1, participantCalls);
        Assert.Equal(1, connection.Transaction!.CommitAttempts);
        Assert.Equal([TransactionOutcome.Uncertain], observer.CompletionOutcomes);
        Assert.IsType<IOException>(result.Exception);
        Assert.Single(result.NotificationErrors);
    }

    [Fact]
    public async Task UncertainRollbackNotifiesCompletionObserverAndPreservesOperationFailure()
    {
        var connection = new FakeConnection(
            rollbackFailure: new InvalidOperationException("rollback outcome is unknown"));
        var observer = new RecordingObserver();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            observers: [observer],
            connectionFactory: new FakeConnectionFactory(connection));
        var operationFailure = new InvalidOperationException("participant failure");

        TransactionResult<int> result = await coordinator.ExecuteAsync<int>(
            (_, _) => ValueTask.FromResult(TransactionDecision<int>.Failed(operationFailure)));

        Assert.Equal(TransactionOutcome.Uncertain, result.DatabaseOutcome);
        Assert.Same(operationFailure, result.Exception);
        Assert.Equal([TransactionOutcome.Uncertain], observer.CompletionOutcomes);
    }

    [Fact]
    public async Task CompletionObserverTimeoutDoesNotChangeUncertainOutcomeOrBlockResult()
    {
        var connection = new FakeConnection(
            commitFailure: new IOException("commit acknowledgement lost"));
        var observer = new NonCooperativeCompletionObserver();
        var skippedObserver = new RecordingObserver();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions { NotificationTimeout = TimeSpan.FromMilliseconds(50) },
            observers: [observer, skippedObserver],
            connectionFactory: new FakeConnectionFactory(connection));

        TransactionResult<int> result = await coordinator.ExecuteAsync(
            (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(1)));

        Assert.Equal(TransactionOutcome.Uncertain, result.DatabaseOutcome);
        Assert.IsType<IOException>(result.Exception);
        Assert.Contains(result.NotificationErrors, error => error is TimeoutException);
        Assert.True(observer.CompletionToken.IsCancellationRequested);
        Assert.Empty(skippedObserver.CompletionOutcomes);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(ConnectionFailurePhase.Acquisition, TransactionFailureStage.ConnectionAcquisition)]
    [InlineData(ConnectionFailurePhase.Open, TransactionFailureStage.ConnectionOpen)]
    [InlineData(ConnectionFailurePhase.BeginTransaction, TransactionFailureStage.TransactionBegin)]
    public async Task ConnectionEstablishmentReportsTheActualFailureStage(
        ConnectionFailurePhase failurePhase,
        TransactionFailureStage expectedStage)
    {
        var failure = new IOException($"failure during {failurePhase}");
        ITransactionConnectionFactory factory = failurePhase == ConnectionFailurePhase.Acquisition
            ? new FakeConnectionFactory(failure: failure)
            : new FakeConnectionFactory(new FakeConnection(failurePhase, failure));
        var provider = new StageRecordingProvider();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            provider,
            connectionFactory: factory);

        TransactionResult<int> result = await coordinator.ExecuteAsync(
            (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(1)));

        Assert.Same(failure, result.Exception);
        Assert.Equal(expectedStage, result.FailureStage);
        Assert.Equal(expectedStage, provider.LastClassificationStage);
    }

    [Fact]
    public async Task CancellationDuringConnectionOpenRetainsTheConnectionOpenStage()
    {
        var cancellation = new OperationCanceledException("connection opening was cancelled");
        var provider = new StageRecordingProvider();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            provider,
            connectionFactory: new FakeConnectionFactory(
                new FakeConnection(ConnectionFailurePhase.Open, cancellation)));

        TransactionResult<int> result = await coordinator.ExecuteAsync(
            (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(1)));

        Assert.Equal(TransactionOperationStatus.Cancelled, result.OperationStatus);
        Assert.Same(cancellation, result.Exception);
        Assert.Equal(TransactionFailureStage.ConnectionOpen, result.FailureStage);
        Assert.Equal(TransactionFailureStage.ConnectionOpen, provider.LastClassificationStage);
    }

    [Fact]
    public async Task SuccessfulExecutionReportsNoFailureStageInResultOrActivity()
    {
        Activity? stoppedActivity = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == TxnFuseDiagnostics.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStopped = activity => stoppedActivity = activity
        };
        ActivitySource.AddActivityListener(listener);
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            connectionFactory: new FakeConnectionFactory(new FakeConnection()));

        TransactionResult<int> result = await coordinator.ExecuteAsync(
            (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(1)));

        Assert.True(result.IsCommitted);
        Assert.Equal(TransactionFailureStage.None, result.FailureStage);
        Assert.Equal(
            TransactionFailureStage.None.ToString(),
            stoppedActivity?.GetTagItem("txnfuse.failure.stage"));
    }

    [Fact]
    public async Task ExecutorDelegateCannotFinalizeItsTransaction()
    {
        var connection = new FakeConnection();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            connectionFactory: new FakeConnectionFactory(connection));
        var participantFailure = new InvalidOperationException("participant failure");

        TransactionResult<int> result = await coordinator.ExecuteAsync<int>(
            async (context, _) =>
            {
                Assert.False(context is ITransactionScope);
                if (context is ITransactionScope owner)
                {
                    await owner.CommitAsync();
                }

                return TransactionDecision<int>.Failed(participantFailure);
            });

        Assert.Equal(TransactionOutcome.RolledBack, result.DatabaseOutcome);
        Assert.Same(participantFailure, result.Exception);
        Assert.Equal(0, connection.Transaction!.CommitAttempts);
        Assert.Equal(1, connection.Transaction.RollbackAttempts);
    }

    [Fact]
    public async Task ParticipantExecutorDoesNotExposeOwnerScopeAsContext()
    {
        var connection = new FakeConnection();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            connectionFactory: new FakeConnectionFactory(connection));
        await using ITransactionScope owner = await coordinator.BeginAsync();

        TransactionResult<int> result = await coordinator.ExecuteParticipantAsync(
            owner,
            (context, _) =>
            {
                Assert.False(context is ITransactionScope);
                return ValueTask.FromResult(TransactionDecision<int>.Success(1));
            });

        Assert.Equal(TransactionOperationStatus.Succeeded, result.OperationStatus);
        Assert.Equal(TransactionOutcome.PendingOwnerCompletion, result.DatabaseOutcome);
        await owner.CommitAsync();
        Assert.Equal(TransactionOutcome.Committed, owner.Outcome);
        Assert.Equal(1, connection.Transaction!.CommitAttempts);
    }

    [Fact]
    public async Task BeforeCommitCallbackCanVetoCommitThroughRestrictedContext()
    {
        var connection = new FakeConnection();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            connectionFactory: new FakeConnectionFactory(connection));
        var reason = new InvalidOperationException("pre-commit validation failed");

        TransactionResult<int> result = await coordinator.ExecuteAsync<int>(
            (context, _) =>
            {
                context.RegisterBeforeCommit((preparation, _) =>
                {
                    Assert.False(preparation is ITransactionContext);
                    preparation.MarkRollbackOnly(reason);
                    return ValueTask.CompletedTask;
                });
                return ValueTask.FromResult(TransactionDecision<int>.Success(1));
            });

        Assert.Equal(TransactionOutcome.RolledBack, result.DatabaseOutcome);
        Assert.Equal(1, connection.Transaction!.RollbackAttempts);
    }

    [Fact]
    public async Task ExternalPreparationIsIdempotentAndRejectsFurtherCoordinatedWork()
    {
        var connection = new FakeConnection();
        connection.Open();
        using DbTransaction transaction = connection.BeginTransaction();
        var coordinator = new TransactionCoordinator(new TransactionOptions());
        await using IExternalTransactionScope context =
            await coordinator.JoinAsync(connection, transaction);
        int callbackCount = 0;
        context.RegisterBeforeCommit((_, _) =>
        {
            callbackCount++;
            return ValueTask.CompletedTask;
        });

        await context.PrepareForExternalCommitAsync();
        await context.PrepareForExternalCommitAsync();

        Assert.Equal(1, callbackCount);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await context.ExecuteJoinedAsync((_, _) => ValueTask.FromResult(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await coordinator.ExecuteParticipantAsync(
                context,
                (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(1))));

        await transaction.CommitAsync();
        await context.NotifyExternalCompletionAsync(TransactionOutcome.Committed);
        Assert.Equal(TransactionOutcome.Committed, context.Outcome);
    }

    [Fact]
    public async Task ExternalPreparationRejectsActiveParticipants()
    {
        var connection = new FakeConnection();
        connection.Open();
        using DbTransaction transaction = connection.BeginTransaction();
        var coordinator = new TransactionCoordinator(new TransactionOptions());
        await using IExternalTransactionScope context =
            await coordinator.JoinAsync(connection, transaction);
        var participantEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseParticipant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<TransactionResult<int>> participant = coordinator.ExecuteParticipantAsync(
            context,
            async (_, _) =>
            {
                participantEntered.SetResult();
                await releaseParticipant.Task;
                return TransactionDecision<int>.Success(1);
            }).AsTask();

        await participantEntered.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await context.PrepareForExternalCommitAsync());
        releaseParticipant.SetResult();
        TransactionResult<int> result = await participant;

        Assert.Equal(TransactionOperationStatus.Succeeded, result.OperationStatus);
        await context.PrepareForExternalCommitAsync();
        await transaction.CommitAsync();
        await context.NotifyExternalCompletionAsync(TransactionOutcome.Committed);
    }

    [Fact]
    public void RetryAttemptsRequireBothReplayAuthorizations()
    {
        var options = new TransactionExecutionOptions
        {
            MaximumAttempts = 2,
            AllowReplay = true,
            IsOperationReplaySafe = false
        };

        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void DependencyInjectionResolvesOneCoordinatorForOwnerAndExecutorContracts()
    {
        var services = new ServiceCollection();
        services.AddTxnFuse(options => options.DefaultTimeout = TimeSpan.FromSeconds(7));

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<ITransactionCoordinator>(), provider.GetRequiredService<ITransactionExecutor>());
        Assert.Equal(
            TimeSpan.FromSeconds(7),
            provider.GetRequiredService<TransactionOptions>().DefaultTimeout);
    }

    [Fact]
    public void NamedConfigurationsResolveIndependentlyWithTypedAndStringKeys()
    {
        var services = new ServiceCollection();
        services.AddTxnFuseConfiguration(
            "orders",
            builder => builder
                .UseProvider(new StageRecordingProvider())
                .UseConnectionFactory(new FakeConnectionFactory(new FakeConnection()))
                .Configure(options => options.DefaultTimeout = TimeSpan.FromSeconds(11)),
            isDefault: true);
        services.AddTxnFuseConfiguration<InventoryDatabase>(
            builder => builder
                .UseProvider(new TransientCommitFailureProvider())
                .UseConnectionFactory(new FakeConnectionFactory(new FakeConnection()))
                .Configure(options => options.DefaultTimeout = TimeSpan.FromSeconds(23)));

        using ServiceProvider provider = services.BuildServiceProvider();

        ITransactionCoordinator orders = provider.GetRequiredKeyedService<ITransactionCoordinator>("orders");
        ITransactionCoordinator inventory =
            provider.GetRequiredKeyedService<ITransactionCoordinator>(typeof(InventoryDatabase));
        ITransactionCoordinator defaultCoordinator =
            provider.GetRequiredService<ITransactionCoordinator>();
        var resolver = provider.GetRequiredService<ITransactionCoordinatorResolver>();

        Assert.Same(orders, defaultCoordinator);
        Assert.NotSame(orders, inventory);
        Assert.Same(orders, resolver.GetCoordinator("orders"));
        Assert.Same(inventory, resolver.GetCoordinator<InventoryDatabase>());
        Assert.Equal(
            TimeSpan.FromSeconds(11),
            provider.GetRequiredKeyedService<TransactionOptions>("orders").DefaultTimeout);
        Assert.Equal(
            TimeSpan.FromSeconds(23),
            provider.GetRequiredKeyedService<TransactionOptions>(typeof(InventoryDatabase)).DefaultTimeout);
    }

    [Fact]
    public async Task NamedConfigurationsKeepExecutionStateIndependentAndConcurrent()
    {
        var firstConnection = new FakeConnection();
        var secondConnection = new FakeConnection();
        var services = new ServiceCollection();
        services.AddTxnFuseConfiguration(
            "first",
            builder => builder
                .UseProvider(new StageRecordingProvider())
                .UseConnectionFactory(new FakeConnectionFactory(firstConnection)));
        services.AddTxnFuseConfiguration(
            "second",
            builder => builder
                .UseProvider(new StageRecordingProvider())
                .UseConnectionFactory(new FakeConnectionFactory(secondConnection)));

        using ServiceProvider provider = services.BuildServiceProvider();
        var first = provider.GetRequiredKeyedService<ITransactionExecutor>("first");
        var second = provider.GetRequiredKeyedService<ITransactionExecutor>("second");

        Task<TransactionResult<int>> firstTask = first.ExecuteAsync(
            async (_, cancellationToken) =>
            {
                await Task.Delay(20, cancellationToken);
                return TransactionDecision<int>.Success(1);
            }).AsTask();
        Task<TransactionResult<int>> secondTask = second.ExecuteAsync(
            (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(2))).AsTask();

        TransactionResult<int>[] results = await Task.WhenAll(firstTask, secondTask);

        Assert.Equal(1, results[0].Value);
        Assert.Equal(2, results[1].Value);
        Assert.True(results[0].IsCommitted);
        Assert.True(results[1].IsCommitted);
        Assert.Equal("first", results[0].Identity.ConfigurationKey);
        Assert.Equal("second", results[1].Identity.ConfigurationKey);
        Assert.Equal(1, firstConnection.Transaction!.CommitAttempts);
        Assert.Equal(1, secondConnection.Transaction!.CommitAttempts);
    }

    [Fact]
    public void DuplicateAndConflictingDefaultRegistrationsAreRejected()
    {
        var services = new ServiceCollection();
        services.AddTxnFuseConfiguration(
            "orders",
            builder => builder
                .UseProvider(new StageRecordingProvider())
                .UseConnectionFactory(new FakeConnectionFactory(new FakeConnection())),
            isDefault: true);

        Assert.Throws<InvalidOperationException>(() =>
            services.AddTxnFuseConfiguration(
                "orders",
                builder => builder
                    .UseProvider(new StageRecordingProvider())
                    .UseConnectionFactory(new FakeConnectionFactory(new FakeConnection()))));

        Assert.Throws<InvalidOperationException>(() =>
            services.AddTxnFuseConfiguration(
                "inventory",
                builder => builder
                    .UseProvider(new StageRecordingProvider())
                    .UseConnectionFactory(new FakeConnectionFactory(new FakeConnection())),
                isDefault: true));

        Assert.Throws<InvalidOperationException>(() =>
            services.AddTxnFuseConfiguration(
                " orders ",
                builder => builder
                    .UseProvider(new StageRecordingProvider())
                    .UseConnectionFactory(new FakeConnectionFactory(new FakeConnection()))));
    }

    [Fact]
    public async Task NamedConfigurationWithoutFactorySupportsCallerOwnedResources()
    {
        var services = new ServiceCollection();
        services.AddTxnFuseConfiguration(
            "caller-owned",
            builder => builder.UseProvider(new StageRecordingProvider()));

        using ServiceProvider provider = services.BuildServiceProvider();
        ITransactionCoordinator coordinator =
            provider.GetRequiredKeyedService<ITransactionCoordinator>("caller-owned");

        var connection = new FakeConnection();
        await connection.OpenAsync(CancellationToken.None);
        await using (ITransactionScope scope = await coordinator.BeginAsync(connection))
        {
            Assert.Equal(TransactionOwnership.Caller, scope.ConnectionOwnership);
            await scope.CommitAsync();
        }

        Assert.Equal(System.Data.ConnectionState.Open, connection.State);

        var joinedConnection = new FakeConnection();
        await joinedConnection.OpenAsync(CancellationToken.None);
        await using FakeTransaction transaction =
            (FakeTransaction)await joinedConnection.BeginTransactionAsync();
        await using IExternalTransactionScope externalScope =
            await coordinator.JoinAsync(joinedConnection, transaction);
        Assert.Same(joinedConnection, externalScope.Connection);
        Assert.Same(transaction, externalScope.Transaction);
        await externalScope.PrepareForExternalCommitAsync();
        await transaction.CommitAsync();
        await externalScope.NotifyExternalCompletionAsync(TransactionOutcome.Committed);
        Assert.Equal(TransactionOutcome.Committed, externalScope.Outcome);
        Assert.Equal(System.Data.ConnectionState.Open, joinedConnection.State);
    }

    [Fact]
    public async Task ParticipantCallsCannotCrossConfigurationBoundaries()
    {
        var firstConnection = new FakeConnection();
        var secondConnection = new FakeConnection();
        var services = new ServiceCollection();
        services.AddTxnFuseConfiguration(
            "first",
            builder => builder
                .UseProvider(new StageRecordingProvider())
                .UseConnectionFactory(new FakeConnectionFactory(firstConnection)));
        services.AddTxnFuseConfiguration(
            "second",
            builder => builder
                .UseProvider(new StageRecordingProvider())
                .UseConnectionFactory(new FakeConnectionFactory(secondConnection)));

        using ServiceProvider provider = services.BuildServiceProvider();
        var first = provider.GetRequiredKeyedService<ITransactionCoordinator>("first");
        var second = provider.GetRequiredKeyedService<ITransactionExecutor>("second");
        await using ITransactionScope scope = await first.BeginAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            second.ExecuteParticipantAsync(
                scope,
                (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(1))).AsTask());
    }

    [Fact]
    public void UnknownAndUnavailableDefaultConfigurationsFailClearly()
    {
        var services = new ServiceCollection();
        services.AddTxnFuseConfiguration(
            "orders",
            builder => builder
                .UseProvider(new StageRecordingProvider())
                .UseConnectionFactory(new FakeConnectionFactory(new FakeConnection())));
        using ServiceProvider provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<ITransactionCoordinatorResolver>();

        Assert.Throws<InvalidOperationException>(() => resolver.GetCoordinator("missing"));
        Assert.Throws<InvalidOperationException>(() => resolver.GetDefaultCoordinator());
    }

    private sealed class InventoryDatabase
    {
    }

    private sealed class FakeConnectionFactory(
        DbConnection? connection = null,
        Exception? failure = null) : ITransactionConnectionFactory
    {
        public ValueTask<DbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) =>
            failure is null
                ? ValueTask.FromResult(connection ?? throw new InvalidOperationException("No fake connection was supplied."))
                : ValueTask.FromException<DbConnection>(failure);
    }

    private sealed class TransientCommitFailureProvider : ITransactionProvider
    {
        public string Name => "commit-failure-test";
        public bool SupportsSavepoints(DbTransaction transaction) => false;
        public TransactionFailureKind ClassifyFailure(Exception exception, TransactionFailureStage stage) =>
            TransactionFailureKind.Transient;
    }

    private sealed class StageRecordingProvider : ITransactionProvider
    {
        public string Name => "stage-recording-test";
        public TransactionFailureStage LastClassificationStage { get; private set; }
        public bool SupportsSavepoints(DbTransaction transaction) => false;
        public TransactionFailureKind ClassifyFailure(Exception exception, TransactionFailureStage stage)
        {
            LastClassificationStage = stage;
            return TransactionFailureKind.Unknown;
        }
    }

    private sealed class RecordingObserver : ITransactionObserver
    {
        public bool ThrowOnCompletion { get; init; }
        public List<TransactionOutcome> CompletionOutcomes { get; } = [];

        public ValueTask BeforeCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask AfterCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask BeforeRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask AfterRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask OnCompletionAsync(
            TransactionIdentity identity,
            TransactionOutcome outcome,
            CancellationToken cancellationToken)
        {
            CompletionOutcomes.Add(outcome);
            return ThrowOnCompletion
                ? ValueTask.FromException(new InvalidOperationException("observer completion failure"))
                : ValueTask.CompletedTask;
        }
    }

    private sealed class NonCooperativeCompletionObserver : ITransactionObserver
    {
        private readonly TaskCompletionSource _neverCompletes =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken CompletionToken { get; private set; }

        public ValueTask BeforeCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask AfterCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask BeforeRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask AfterRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask OnCompletionAsync(
            TransactionIdentity identity,
            TransactionOutcome outcome,
            CancellationToken cancellationToken)
        {
            CompletionToken = cancellationToken;
            return new ValueTask(_neverCompletes.Task);
        }
    }

    public enum ConnectionFailurePhase
    {
        None,
        Acquisition,
        Open,
        BeginTransaction
    }

    private sealed class FakeConnection(
        ConnectionFailurePhase failurePhase = ConnectionFailurePhase.None,
        Exception? establishmentFailure = null,
        Exception? commitFailure = null,
        Exception? rollbackFailure = null) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;
        public FakeTransaction? Transaction { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "test";
        public override string ServerVersion => "1";
        public override ConnectionState State => _state;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() => _state = ConnectionState.Closed;

        public override void Open()
        {
            if (failurePhase == ConnectionFailurePhase.Open)
            {
                throw establishmentFailure!;
            }

            _state = ConnectionState.Open;
        }

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Open();
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            if (failurePhase == ConnectionFailurePhase.BeginTransaction)
            {
                throw establishmentFailure!;
            }

            return Transaction = new FakeTransaction(this, commitFailure, rollbackFailure);
        }

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class FakeTransaction(
        DbConnection connection,
        Exception? commitFailure,
        Exception? rollbackFailure) : DbTransaction
    {
        public int CommitAttempts { get; private set; }
        public int RollbackAttempts { get; private set; }
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit()
        {
            if (commitFailure is not null)
            {
                throw commitFailure;
            }
        }

        public override Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitAttempts++;
            return commitFailure is null
                ? Task.CompletedTask
                : Task.FromException(commitFailure);
        }

        public override void Rollback()
        {
            RollbackAttempts++;
            if (rollbackFailure is not null)
            {
                throw rollbackFailure;
            }
        }
    }
}
