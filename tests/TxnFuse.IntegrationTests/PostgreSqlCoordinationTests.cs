using System.Data.Common;
using System.Data;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TxnFuse.Core;
using TxnFuse.DependencyInjection;
using TxnFuse.EntityFrameworkCore;
using TxnFuse.Npgsql;
using TxnFuse.Npgsql.Extensions;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Models;
using TxnFuse.Abstractions.Options;

namespace TxnFuse.IntegrationTests;

public sealed class PostgreSqlCoordinationTests
{
    private readonly string _connectionString =
        Environment.GetEnvironmentVariable("TXNFUSE_TEST_CONNECTION_STRING")
        ?? throw new InvalidOperationException("Set TXNFUSE_TEST_CONNECTION_STRING to an isolated test database.");
    private readonly string _secondaryConnectionString =
        Environment.GetEnvironmentVariable("TXNFUSE_TEST_CONNECTION_STRING_SECONDARY")
        ?? Environment.GetEnvironmentVariable("TXNFUSE_TEST_CONNECTION_STRING")
        ?? throw new InvalidOperationException("Set TXNFUSE_TEST_CONNECTION_STRING to an isolated test database.");

    [Fact]
    public async Task IndependentAdoDapperAndEfParticipantsCommitTogether()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        await CreateTableAsync(dataSource);
        var factory = new NpgsqlDataSourceConnectionFactory(dataSource);
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new NpgsqlTransactionProvider(),
            connectionFactory: factory);

        Guid adoId = Guid.NewGuid();
        Guid dapperId = Guid.NewGuid();
        Guid efId = Guid.NewGuid();
        TransactionResult<int> result = await coordinator.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, adoId, "ado", cancellationToken);
                await context.Connection.ExecuteAsync(
                    "INSERT INTO txnfuse_rows (id, value) VALUES (@Id, @Value)",
                    new { Id = dapperId, Value = "dapper" },
                    context.Transaction);

                var options = new DbContextOptionsBuilder<RowsContext>().UseNpgsql(context.Connection).Options;
                await using var db = new RowsContext(options);
                await using IDbContextTransaction enlistment =
                    await db.EnlistTxnFuseAsync(context, cancellationToken);
                db.Rows.Add(new Row { Id = efId, Value = "ef" });
                await db.SaveChangesAsync(cancellationToken);
                return TransactionDecision<int>.Success(3);
            });

        Assert.True(result.IsCommitted, result.Exception?.ToString());
        Assert.Equal(3, result.Value);
        await using DbConnection verification = await dataSource.OpenConnectionAsync();
        int persisted = await verification.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM txnfuse_rows WHERE id = ANY(@Ids)",
            new { Ids = new[] { adoId, dapperId, efId } });
        Assert.Equal(3, persisted);
    }

    [Fact]
    public async Task ParticipantFailureRollsBackAllWritesAndSavepointFailureCanBeRecovered()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        await CreateTableAsync(dataSource);
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new NpgsqlTransactionProvider(),
            connectionFactory: new NpgsqlDataSourceConnectionFactory(dataSource));

        Guid failedId = Guid.NewGuid();
        Guid failedDapperId = Guid.NewGuid();
        Guid failedEfId = Guid.NewGuid();
        TransactionResult<Guid> failed = await coordinator.ExecuteAsync<Guid>(
            (context, cancellationToken) => FailAfterMixedWritesAsync(
                context,
                failedId,
                failedDapperId,
                failedEfId,
                cancellationToken));

        Assert.Equal(TransactionOperationStatus.Failed, failed.OperationStatus);
        Assert.Equal(TransactionOutcome.RolledBack, failed.DatabaseOutcome);
        Assert.Equal(0, await CountAsync(dataSource, failedId));
        Assert.Equal(0, await CountAsync(dataSource, failedDapperId));
        Assert.Equal(0, await CountAsync(dataSource, failedEfId));

        Guid explicitFailureId = Guid.NewGuid();
        TransactionResult<Guid> explicitlyFailed = await coordinator.ExecuteAsync<Guid>(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, explicitFailureId, "explicit failure", cancellationToken);
                return TransactionDecision<Guid>.Failed(new InvalidOperationException("explicit operation failure"));
            });
        Assert.Equal(TransactionOutcome.RolledBack, explicitlyFailed.DatabaseOutcome);
        Assert.Equal(0, await CountAsync(dataSource, explicitFailureId));

        Guid outerId = Guid.NewGuid();
        Guid nestedId = Guid.NewGuid();
        Guid finalId = Guid.NewGuid();
        int nestedNotifications = 0;
        TransactionResult<Guid> recovered = await coordinator.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, outerId, "outer", cancellationToken);
                await context.ExecuteJoinedAsync(
                    async (joined, token) =>
                    {
                        await Assert.ThrowsAsync<PostgresException>(async () =>
                            await joined.ExecuteSavepointAsync<int>(
                                async (nested, nestedToken) =>
                                {
                                    nested.RegisterAfterCommit((_, _) =>
                                    {
                                        nestedNotifications++;
                                        return ValueTask.CompletedTask;
                                    });
                                    await InsertAsync(nested.Connection, nested.Transaction, nestedId, "nested", nestedToken);
                                    await InsertAsync(nested.Connection, nested.Transaction, outerId, "duplicate outer row", nestedToken);
                                    return 0;
                                },
                                token));
                        return 0;
                    },
                    cancellationToken);
                await InsertAsync(context.Connection, context.Transaction, finalId, "final", cancellationToken);
                return TransactionDecision<Guid>.Success(finalId);
            });

        Assert.True(recovered.IsCommitted, recovered.Exception?.ToString());
        Assert.Equal(1, await CountAsync(dataSource, outerId));
        Assert.Equal(0, await CountAsync(dataSource, nestedId));
        Assert.Equal(1, await CountAsync(dataSource, finalId));
        Assert.Equal(0, nestedNotifications);
    }

    [Fact]
    public async Task CallerOwnedTransactionIsNeitherCommittedNorDisposed()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        await CreateTableAsync(dataSource);
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        var coordinator = new TransactionCoordinator(new TransactionOptions(), new NpgsqlTransactionProvider());
        await using IExternalTransactionScope context = await coordinator.JoinAsync(connection, transaction);
        Guid id = Guid.NewGuid();

        TransactionResult<Guid> participation = await coordinator.ExecuteParticipantAsync(
            context,
            async (participant, cancellationToken) =>
            {
                await InsertAsync(
                    participant.Connection,
                    participant.Transaction,
                    id,
                    "caller-owned",
                    cancellationToken);
                return TransactionDecision<Guid>.Success(id);
            });
        Assert.Equal(TransactionOutcome.PendingOwnerCompletion, participation.DatabaseOutcome);
        Assert.Equal(TransactionOperationStatus.Succeeded, participation.OperationStatus);
        Assert.Equal(0, await CountAsync(dataSource, id));
        await context.PrepareForExternalCommitAsync();
        Assert.Equal(TransactionOutcome.PendingOwnerCompletion, context.Outcome);
        Assert.Same(transaction, context.Transaction);
        Assert.Same(connection, context.Connection);

        await transaction.CommitAsync();
        await context.NotifyExternalCompletionAsync(TransactionOutcome.Committed);
        Assert.Equal(TransactionOutcome.Committed, context.Outcome);
        Assert.Equal(1, await CountAsync(dataSource, id));
    }

    [Fact]
    public async Task CaughtJoinedFailurePreservesRollbackReasonAndPreventsCommit()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        await CreateTableAsync(dataSource);
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new NpgsqlTransactionProvider(),
            connectionFactory: new NpgsqlDataSourceConnectionFactory(dataSource));
        Guid id = Guid.NewGuid();
        var expectedFailure = new InvalidOperationException("nested participant failed");

        TransactionResult<Guid> result = await coordinator.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, id, "must roll back", cancellationToken);
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await context.ExecuteJoinedAsync<Guid>(
                        (_, _) => ValueTask.FromException<Guid>(expectedFailure),
                        cancellationToken));
                return TransactionDecision<Guid>.Success(id);
            });

        Assert.Equal(TransactionOperationStatus.Failed, result.OperationStatus);
        Assert.Equal(TransactionOutcome.RolledBack, result.DatabaseOutcome);
        Assert.Same(expectedFailure, result.Exception);
        Assert.Equal(0, await CountAsync(dataSource, id));
    }

    [Fact]
    public async Task AuthorizedRetryUsesFreshTransactionAndPreservesLogicalIdentity()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        await CreateTableAsync(dataSource);
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new TransientFailureProvider(),
            connectionFactory: new NpgsqlDataSourceConnectionFactory(dataSource));
        var execution = new TransactionExecutionOptions
        {
            AllowReplay = true,
            IsOperationReplaySafe = true,
            MaximumAttempts = 2,
            InitialRetryDelay = TimeSpan.Zero,
            MaximumRetryDelay = TimeSpan.Zero,
            UseJitter = false
        };
        var identities = new List<TransactionIdentity>();
        Guid id = Guid.NewGuid();

        TransactionResult<Guid> result = await coordinator.ExecuteWithRetryAsync(
            async (context, cancellationToken) =>
            {
                identities.Add(context.Identity);
                if (identities.Count == 1)
                {
                    await InsertAsync(context.Connection, context.Transaction, id, "first attempt", cancellationToken);
                    throw new TransientParticipantException();
                }

                await InsertAsync(context.Connection, context.Transaction, id, "second attempt", cancellationToken);
                return TransactionDecision<Guid>.Success(id);
            },
            execution);

        Assert.True(result.IsCommitted, result.Exception?.ToString());
        Assert.Equal(2, identities.Count);
        Assert.Equal(identities[0].LogicalId, identities[1].LogicalId);
        Assert.NotEqual(identities[0].AttemptId, identities[1].AttemptId);
        Assert.Equal(2, result.Identity.AttemptNumber);
        Assert.Equal(1, await CountAsync(dataSource, id));
    }

    [Fact]
    public async Task CancellationBeforeCommitRollsBackAndAfterCommitObserverFailureDoesNotChangeOutcome()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        await CreateTableAsync(dataSource);
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new NpgsqlTransactionProvider(),
            connectionFactory: new NpgsqlDataSourceConnectionFactory(dataSource));
        using var cancellation = new CancellationTokenSource();
        Guid cancelledId = Guid.NewGuid();
        TransactionResult<Guid> cancelled = await coordinator.ExecuteAsync(
            (context, _) =>
            {
                context.Connection.Execute(
                    "INSERT INTO txnfuse_rows (id, value) VALUES (@Id, @Value)",
                    new { Id = cancelledId, Value = "cancelled" },
                    context.Transaction);
                context.RegisterBeforeCommit((_, _) =>
                {
                    cancellation.Cancel();
                    return ValueTask.CompletedTask;
                });
                return ValueTask.FromResult(TransactionDecision<Guid>.Success(cancelledId));
            },
            cancellationToken: cancellation.Token);

        Assert.Equal(TransactionOperationStatus.Cancelled, cancelled.OperationStatus);
        Assert.Equal(TransactionOutcome.RolledBack, cancelled.DatabaseOutcome);
        Assert.Equal(0, await CountAsync(dataSource, cancelledId));

        var observer = new FailingAfterCommitObserver();
        var observedCoordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new NpgsqlTransactionProvider(),
            [observer],
            new NpgsqlDataSourceConnectionFactory(dataSource));
        Guid committedId = Guid.NewGuid();
        TransactionResult<Guid> committed = await observedCoordinator.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, committedId, "committed", cancellationToken);
                return TransactionDecision<Guid>.Success(committedId);
            });

        Assert.Equal(TransactionOutcome.Committed, committed.DatabaseOutcome);
        Assert.True(committed.IsCommitted);
        Assert.Single(committed.NotificationErrors);
        Assert.True(observer.CompletionObserved);
        Assert.Equal(1, await CountAsync(dataSource, committedId));
    }

    [Fact]
    public async Task OverlappingNestedOperationsAreRejectedForParticipants()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        var coordinator = new TransactionCoordinator(
            new TransactionOptions(),
            new NpgsqlTransactionProvider(),
            connectionFactory: new NpgsqlDataSourceConnectionFactory(dataSource));
        var childEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        TransactionResult<int> result = await coordinator.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                Task<int> child = context.ExecuteJoinedAsync(
                    async (_, _) =>
                    {
                        childEntered.SetResult();
                        await releaseChild.Task;
                        return 1;
                    },
                    cancellationToken).AsTask();
                await childEntered.Task;
                try
                {
                    Assert.False(context is ITransactionScope);
                    await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                        await context.ExecuteJoinedAsync((_, _) => ValueTask.FromResult(2), cancellationToken));
                }
                finally
                {
                    releaseChild.SetResult();
                }

                Assert.Equal(1, await child);
                return TransactionDecision<int>.Success(1);
            });

        Assert.True(result.IsCommitted, result.Exception?.ToString());
    }

    [Fact]
    public async Task NpgsqlDependencyInjectionRegistrationExecutesAgainstApplicationDataSource()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_connectionString);
        await CreateTableAsync(dataSource);
        var services = new ServiceCollection();
        services.AddSingleton(dataSource);
        services.AddTxnFuse(options => options.DefaultTimeout = TimeSpan.FromSeconds(9));
        services.AddTxnFuseNpgsql();
        await using ServiceProvider provider = services.BuildServiceProvider();
        ITransactionExecutor executor = provider.GetRequiredService<ITransactionExecutor>();
        Guid id = Guid.NewGuid();

        TransactionResult<Guid> result = await executor.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, id, "di", cancellationToken);
                return TransactionDecision<Guid>.Success(id);
            });

        Assert.True(result.IsCommitted, result.Exception?.ToString());
        Assert.Equal(1, await CountAsync(dataSource, id));
        Assert.Equal(TimeSpan.FromSeconds(9), provider.GetRequiredService<TransactionOptions>().DefaultTimeout);
    }

    [Fact]
    public async Task NamedNpgsqlConfigurationsCommitRollbackAndParticipateIndependently()
    {
        await using NpgsqlDataSource primary = NpgsqlDataSource.Create(_connectionString);
        await using NpgsqlDataSource secondary = NpgsqlDataSource.Create(_secondaryConnectionString);
        await CreateTableAsync(primary);
        await CreateTableAsync(secondary);

        var services = new ServiceCollection();
        services.AddTxnFuseNpgsql(
            "primary",
            primary,
            options => options.DefaultTimeout = TimeSpan.FromSeconds(12),
            isDefault: true);
        services.AddTxnFuseNpgsql<SecondaryDatabase>(
            secondary,
            options => options.DefaultTimeout = TimeSpan.FromSeconds(18));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ITransactionExecutor primaryExecutor =
            provider.GetRequiredKeyedService<ITransactionExecutor>("primary");
        ITransactionExecutor secondaryExecutor =
            provider.GetRequiredKeyedService<ITransactionExecutor>(typeof(SecondaryDatabase));

        Guid committedPrimary = Guid.NewGuid();
        Guid committedSecondary = Guid.NewGuid();
        Guid rolledBackPrimary = Guid.NewGuid();

        TransactionResult<Guid> primaryCommit = await primaryExecutor.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, committedPrimary, "primary", cancellationToken);
                return TransactionDecision<Guid>.Success(committedPrimary);
            });
        TransactionResult<Guid> secondaryCommit = await secondaryExecutor.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, committedSecondary, "secondary", cancellationToken);
                return TransactionDecision<Guid>.Success(committedSecondary);
            });
        TransactionResult<Guid> primaryRollback = await primaryExecutor.ExecuteAsync(
            async (context, cancellationToken) =>
            {
                await InsertAsync(context.Connection, context.Transaction, rolledBackPrimary, "rollback", cancellationToken);
                return TransactionDecision<Guid>.Failed(new InvalidOperationException("expected rollback"));
            });

        Assert.True(primaryCommit.IsCommitted, primaryCommit.Exception?.ToString());
        Assert.True(secondaryCommit.IsCommitted, secondaryCommit.Exception?.ToString());
        Assert.False(primaryRollback.IsCommitted);
        Assert.Equal(1, await CountAsync(primary, committedPrimary));
        Assert.Equal(1, await CountAsync(secondary, committedSecondary));
        Assert.Equal(0, await CountAsync(primary, rolledBackPrimary));
        Assert.Same(
            provider.GetRequiredService<ITransactionCoordinator>(),
            provider.GetRequiredKeyedService<ITransactionCoordinator>("primary"));
        Assert.Equal(
            TimeSpan.FromSeconds(12),
            provider.GetRequiredKeyedService<TransactionOptions>("primary").DefaultTimeout);
        Assert.Equal(
            TimeSpan.FromSeconds(18),
            provider.GetRequiredKeyedService<TransactionOptions>(typeof(SecondaryDatabase)).DefaultTimeout);

        await using DbConnection borrowedConnection = await primary.OpenConnectionAsync();
        ITransactionCoordinator primaryCoordinator =
            provider.GetRequiredKeyedService<ITransactionCoordinator>("primary");
        await using DbTransaction borrowedTransaction =
            await borrowedConnection.BeginTransactionAsync();
        await using IExternalTransactionScope joined =
            await primaryCoordinator.JoinAsync(borrowedConnection, borrowedTransaction);
        Guid borrowedId = Guid.NewGuid();
        await InsertAsync(
            borrowedConnection,
            joined.Transaction,
            borrowedId,
            "borrowed",
            CancellationToken.None);
        await joined.PrepareForExternalCommitAsync();
        await borrowedTransaction.CommitAsync();
        await joined.NotifyExternalCompletionAsync(TransactionOutcome.Committed);

        Assert.Equal(ConnectionState.Open, borrowedConnection.State);
        Assert.Equal(1, await CountAsync(primary, borrowedId));
        Assert.Equal(1, await CountAsync(primary, borrowedId));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            secondaryExecutor.ExecuteParticipantAsync(
                joined,
                (_, _) => ValueTask.FromResult(TransactionDecision<int>.Success(1))).AsTask());
    }

    private sealed class SecondaryDatabase
    {
    }

    private static async Task CreateTableAsync(NpgsqlDataSource dataSource)
    {
        await using DbConnection connection = await dataSource.OpenConnectionAsync();
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS txnfuse_rows (
                id uuid PRIMARY KEY,
                value text NOT NULL
            )
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid id,
        string value,
        CancellationToken cancellationToken)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO txnfuse_rows (id, value) VALUES (@id, @value)";
        DbParameter idParameter = command.CreateParameter();
        idParameter.ParameterName = "id";
        idParameter.Value = id;
        command.Parameters.Add(idParameter);
        DbParameter valueParameter = command.CreateParameter();
        valueParameter.ParameterName = "value";
        valueParameter.Value = value;
        command.Parameters.Add(valueParameter);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask<TransactionDecision<Guid>> FailAfterMixedWritesAsync(
        ITransactionContext context,
        Guid id,
        Guid dapperId,
        Guid efId,
        CancellationToken cancellationToken)
    {
        await InsertAsync(context.Connection, context.Transaction, id, "rollback", cancellationToken);
        await context.Connection.ExecuteAsync(
            "INSERT INTO txnfuse_rows (id, value) VALUES (@Id, @Value)",
            new { Id = dapperId, Value = "dapper rollback" },
            context.Transaction);
        var options = new DbContextOptionsBuilder<RowsContext>().UseNpgsql(context.Connection).Options;
        await using var db = new RowsContext(options);
        await using IDbContextTransaction enlistment = await db.EnlistTxnFuseAsync(context, cancellationToken);
        db.Rows.Add(new Row { Id = efId, Value = "ef rollback" });
        await db.SaveChangesAsync(cancellationToken);
        throw new InvalidOperationException("deterministic participant failure");
    }

    private static async Task<int> CountAsync(NpgsqlDataSource dataSource, Guid id)
    {
        await using DbConnection connection = await dataSource.OpenConnectionAsync();
        return await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM txnfuse_rows WHERE id = @Id",
            new { Id = id });
    }

    private sealed class RowsContext(DbContextOptions<RowsContext> options) : DbContext(options)
    {
        public DbSet<Row> Rows => Set<Row>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Row>().ToTable("txnfuse_rows");
            modelBuilder.Entity<Row>().HasKey(row => row.Id);
            modelBuilder.Entity<Row>().Property(row => row.Id).HasColumnName("id");
            modelBuilder.Entity<Row>().Property(row => row.Value).HasColumnName("value");
        }
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public string Value { get; set; } = string.Empty;
    }

    private sealed class TransientParticipantException : Exception
    {
    }

    private sealed class TransientFailureProvider : ITransactionProvider
    {
        public string Name => "postgresql-test";

        public bool SupportsSavepoints(DbTransaction transaction) => true;

        public TransactionFailureKind ClassifyFailure(Exception exception, TransactionFailureStage stage) =>
            exception is TransientParticipantException
                ? TransactionFailureKind.Transient
                : TransactionFailureKind.Unknown;
    }

    private sealed class FailingAfterCommitObserver : ITransactionObserver
    {
        public bool CompletionObserved { get; private set; }

        public ValueTask BeforeCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask AfterCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.FromException(new InvalidOperationException("deterministic notification failure"));

        public ValueTask BeforeRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask AfterRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask OnCompletionAsync(
            TransactionIdentity identity,
            TransactionOutcome outcome,
            CancellationToken cancellationToken)
        {
            CompletionObserved = true;
            return ValueTask.CompletedTask;
        }
    }
}
