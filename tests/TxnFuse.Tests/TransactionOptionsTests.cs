using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using TxnFuse.Core;
using TxnFuse.DependencyInjection;

namespace TxnFuse.Tests;

public sealed class TransactionOptionsTests
{
    [Fact]
    public void DefaultsAreConservative()
    {
        var options = new TransactionOptions();

        Assert.Equal(System.Data.IsolationLevel.ReadCommitted, options.DefaultIsolationLevel);
        Assert.Equal(TimeSpan.FromSeconds(30), options.DefaultTimeout);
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
            if (rollbackFailure is not null)
            {
                throw rollbackFailure;
            }
        }
    }
}
