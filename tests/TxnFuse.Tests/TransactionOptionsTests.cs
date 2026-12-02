using System.Data;
using System.Data.Common;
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
        var connection = new CommitFailureConnection();
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new TransientCommitFailureProvider(),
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
        Assert.Equal(1, connection.Transaction.CommitAttempts);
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

    private sealed class FakeConnectionFactory(CommitFailureConnection connection) : ITransactionConnectionFactory
    {
        public ValueTask<DbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<DbConnection>(connection);
    }

    private sealed class TransientCommitFailureProvider : ITransactionProvider
    {
        public string Name => "commit-failure-test";
        public bool SupportsSavepoints(DbTransaction transaction) => false;
        public TransactionFailureKind ClassifyFailure(Exception exception, TransactionFailureStage stage) =>
            TransactionFailureKind.Transient;
    }

    private sealed class CommitFailureConnection : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        public CommitFailureConnection()
        {
            Transaction = new CommitFailureTransaction(this);
        }

        public CommitFailureTransaction Transaction { get; }
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "test";
        public override string ServerVersion => "1";
        public override ConnectionState State => _state;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() => _state = ConnectionState.Closed;
        public override void Open() => _state = ConnectionState.Open;
        public override Task OpenAsync(CancellationToken cancellationToken) 
        {
            cancellationToken.ThrowIfCancellationRequested();
            Open();
            return Task.CompletedTask;
        }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => Transaction;
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class CommitFailureTransaction(CommitFailureConnection connection) : DbTransaction
    {
        public int CommitAttempts { get; private set; }
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => throw new IOException("commit acknowledgement lost");
        public override Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitAttempts++;
            return Task.FromException(new IOException("commit acknowledgement lost"));
        }
        public override void Rollback() => throw new InvalidOperationException("ambiguous commit cannot be rolled back safely");
        protected override void Dispose(bool disposing) => base.Dispose(disposing);
    }
}
