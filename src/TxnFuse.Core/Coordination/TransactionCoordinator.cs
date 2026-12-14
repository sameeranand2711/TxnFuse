using System.Data;
using System.Data.Common;
using System.Diagnostics;
using TxnFuse.Abstractions.Defaults;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Models;
using TxnFuse.Abstractions.Options;

namespace TxnFuse.Core;

/// <summary>Coordinates local ADO.NET transactions without requiring a database provider.</summary>
public sealed class TransactionCoordinator : ITransactionCoordinator, ITransactionExecutor
{
    private readonly ITransactionConnectionFactory? _connectionFactory;
    private readonly TransactionOptions _options;
    private readonly ITransactionProvider _provider;
    private readonly IReadOnlyList<ITransactionObserver> _observers;
    private readonly ITransactionRetryPolicy _retryPolicy;
    private readonly string? _configurationKey;

    /// <summary>Creates a coordinator. A connection factory is required only for factory-owned execution.</summary>
    public TransactionCoordinator(
        TransactionOptions options,
        ITransactionProvider? provider = null,
        IEnumerable<ITransactionObserver>? observers = null,
        ITransactionConnectionFactory? connectionFactory = null,
        ITransactionRetryPolicy? retryPolicy = null,
        string? configurationKey = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _provider = provider ?? new DefaultTransactionProvider();
        _observers = observers?.ToArray() ?? [];
        _connectionFactory = connectionFactory;
        _retryPolicy = retryPolicy ?? new DefaultTransactionRetryPolicy();
        _configurationKey = string.IsNullOrWhiteSpace(configurationKey)
            ? null
            : configurationKey.Trim();
    }

    /// <inheritdoc />
    public async ValueTask<ITransactionScope> BeginAsync(
        IsolationLevel? isolationLevel = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default) =>
        await BeginOwnedAsync(isolationLevel, CreateIdentity(correlationId), cancellationToken).ConfigureAwait(false);

    private async ValueTask<TransactionScope> BeginOwnedAsync(
        IsolationLevel? isolationLevel,
        TransactionIdentity identity,
        CancellationToken cancellationToken,
        Action<TransactionFailureStage>? phaseChanged = null)
    {
        _options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (_connectionFactory is null)
        {
            throw new InvalidOperationException("No transaction connection factory is configured.");
        }

        phaseChanged?.Invoke(TransactionFailureStage.ConnectionAcquisition);
        DbConnection connection;
        try
        {
            connection = await _connectionFactory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The connection factory returned null.");
        }
        catch
        {
            throw;
        }

        try
        {
            phaseChanged?.Invoke(TransactionFailureStage.ConnectionOpen);
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            if (connection.State != ConnectionState.Open)
            {
                throw new InvalidOperationException("The transaction connection did not enter the open state.");
            }

            phaseChanged?.Invoke(TransactionFailureStage.TransactionBegin);
            if (!_provider.CanUse(connection, null))
            {
                throw new InvalidOperationException(
                    $"Provider '{_provider.Name}' cannot coordinate connection type '{connection.GetType().FullName}'.");
            }

            DbTransaction transaction = await connection.BeginTransactionAsync(
                isolationLevel ?? _options.DefaultIsolationLevel,
                cancellationToken).ConfigureAwait(false);
            return new TransactionScope(
                connection,
                transaction,
                ownsConnection: true,
                ownsTransaction: true,
                identity,
                _options,
                _provider,
                _observers);
        }
        catch (Exception acquisitionError)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Transaction establishment and connection cleanup both failed.", acquisitionError, cleanupError);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<ITransactionScope> BeginAsync(
        DbConnection connection,
        IsolationLevel? isolationLevel = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("A caller-supplied connection must already be open.");
        }

        if (!_provider.CanUse(connection, null))
        {
            throw new InvalidOperationException(
                $"Provider '{_provider.Name}' cannot coordinate connection type '{connection.GetType().FullName}'.");
        }

        DbTransaction transaction = await connection.BeginTransactionAsync(
            isolationLevel ?? _options.DefaultIsolationLevel,
            cancellationToken).ConfigureAwait(false);
        return new TransactionScope(
            connection,
            transaction,
            ownsConnection: false,
            ownsTransaction: true,
            CreateIdentity(correlationId),
            _options,
            _provider,
            _observers);
    }

    /// <inheritdoc />
    public ValueTask<IExternalTransactionScope> JoinAsync(
        DbConnection connection,
        DbTransaction transaction,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        _options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("A caller-supplied connection must already be open.");
        }

        DbConnection? transactionConnection;
        try
        {
            transactionConnection = transaction.Connection;
        }
        catch (Exception exception)
        {
            throw new ArgumentException("The supplied transaction is not usable.", nameof(transaction), exception);
        }

        if (!ReferenceEquals(transactionConnection, connection))
        {
            throw new ArgumentException("The transaction must belong to the exact supplied connection.", nameof(transaction));
        }

        if (!_provider.CanUse(connection, transaction))
        {
            throw new ArgumentException(
                $"Provider '{_provider.Name}' does not accept the supplied connection and transaction types.",
                nameof(transaction));
        }

        return ValueTask.FromResult<IExternalTransactionScope>(new TransactionScope(
            connection,
            transaction,
            ownsConnection: false,
            ownsTransaction: false,
            CreateIdentity(correlationId),
            _options,
            _provider,
            _observers));
    }

    /// <inheritdoc />
    public ValueTask<TransactionResult<T>> ExecuteAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteOnceAsync(operation, CreateIdentity(correlationId), cancellationToken);
    }

    private async ValueTask<TransactionResult<T>> ExecuteOnceAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        TransactionIdentity identity,
        CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        using Activity? activity = TxnFuseDiagnostics.ActivitySource.StartActivity("transaction.execute");
        activity?.SetTag("txnfuse.transaction.id", identity.LogicalId);
        activity?.SetTag("txnfuse.attempt.id", identity.AttemptId);
        activity?.SetTag("txnfuse.provider", identity.Provider);
        activity?.SetTag("txnfuse.configuration", identity.ConfigurationKey);
        TransactionScope? scope = null;
        T? value = default;
        Exception? failure = null;
        TransactionFailureStage stage = TransactionFailureStage.None;
        TransactionOperationStatus status = TransactionOperationStatus.Succeeded;

        using CancellationTokenSource? timeoutSource = _options.DefaultTimeout is { } timeout
            ? new CancellationTokenSource(timeout)
            : null;
        using CancellationTokenSource linkedSource = timeoutSource is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        CancellationToken operationToken = linkedSource.Token;

        try
        {
            stage = TransactionFailureStage.ConnectionAcquisition;
            operationToken.ThrowIfCancellationRequested();
            scope = await BeginOwnedAsync(
                null,
                identity,
                operationToken,
                phaseChanged: currentStage => stage = currentStage).ConfigureAwait(false);
            identity = scope.Identity;
            activity?.SetTag("txnfuse.attempt.id", identity.AttemptId);
            stage = TransactionFailureStage.ParticipantExecution;
            var participantContext = new TransactionScope.TransactionContextView(scope);
            TransactionDecision<T> decision = await operation(participantContext, operationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The operation returned a null transaction decision.");
            if (!decision.IsSuccess)
            {
                failure = decision.Failure;
                status = TransactionOperationStatus.Failed;
                scope.MarkRollbackOnly(failure);
            }
            else
            {
                value = decision.Value;
            }

            if (scope.IsRollbackOnly)
            {
                if (failure is null)
                {
                    failure = scope.RollbackReason
                        ?? new InvalidOperationException("The transaction was marked rollback-only.");
                    status = TransactionOperationStatus.Failed;
                }

                await TryRollbackAsync(scope).ConfigureAwait(false);
            }
            else if (status == TransactionOperationStatus.Succeeded)
            {
                stage = TransactionFailureStage.BeforeCommit;
                await scope.CommitAsync(operationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception)
        {
            failure = exception;
            status = TransactionOperationStatus.Cancelled;
            if (scope is not null && scope.Outcome == TransactionOutcome.PendingOwnerCompletion)
            {
                await TryRollbackAsync(scope).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            failure ??= exception;
            status = TransactionOperationStatus.Failed;
            if (scope is not null && scope.Outcome == TransactionOutcome.PendingOwnerCompletion)
            {
                await TryRollbackAsync(scope).ConfigureAwait(false);
            }
        }

        if (scope is not null)
        {
            try
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (failure is null)
                {
                    failure = exception;
                    stage = TransactionFailureStage.Cleanup;
                }
            }

            TransactionFailureStage resultStage = failure is null
                ? TransactionFailureStage.None
                : scope.FailureStage switch
                {
                    TransactionFailureStage.None => stage,
                    TransactionFailureStage.Rollback => stage,
                    _ => scope.FailureStage
                };
            var result = new TransactionResult<T>(
                identity,
                status,
                scope.Outcome,
                value,
                failure,
                resultStage,
                failure is null ? TransactionFailureKind.Unknown : _provider.ClassifyFailure(failure, resultStage),
                scope.IsRollbackOnly,
                Stopwatch.GetElapsedTime(start),
                scope.NotificationErrors,
                scope.CleanupErrors);
            RecordDiagnostics(result, start, activity);
            return result;
        }

        var notStarted = new TransactionResult<T>(
            identity,
            status,
            TransactionOutcome.NotStarted,
            default,
            failure,
            stage,
            failure is null ? TransactionFailureKind.Unknown : _provider.ClassifyFailure(failure, stage),
            false,
            Stopwatch.GetElapsedTime(start),
            [],
            []);
        RecordDiagnostics(notStarted, start, activity);
        return notStarted;
    }

    /// <inheritdoc />
    public ValueTask<TransactionResult<T>> ExecuteAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteAsync(
            async (context, token) => TransactionDecision<T>.Success(
                await operation(context, token).ConfigureAwait(false)),
            correlationId,
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<TransactionResult<T>> ExecuteWithRetryAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        TransactionExecutionOptions executionOptions,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(executionOptions);
        executionOptions.Validate();
        TransactionIdentity logicalIdentity = CreateIdentity(correlationId);
        TransactionResult<T>? lastResult = null;
        long start = Stopwatch.GetTimestamp();

        for (int attempt = 1; attempt <= executionOptions.MaximumAttempts; attempt++)
        {
            TransactionIdentity attemptIdentity = logicalIdentity with
            {
                AttemptId = Guid.NewGuid(),
                AttemptNumber = attempt,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            lastResult = await ExecuteOnceAsync(operation, attemptIdentity, cancellationToken).ConfigureAwait(false);

            bool outcomeIsKnownUncommitted = lastResult.DatabaseOutcome is
                TransactionOutcome.NotStarted or TransactionOutcome.RolledBack;
            bool cannotReplay = lastResult.OperationStatus == TransactionOperationStatus.Cancelled
                || !outcomeIsKnownUncommitted
                || lastResult.FailureStage == TransactionFailureStage.Commit
                || attempt >= executionOptions.MaximumAttempts;
            if (cannotReplay || !_retryPolicy.ShouldRetry(
                lastResult.FailureKind,
                lastResult.FailureStage,
                lastResult.DatabaseOutcome,
                attempt,
                executionOptions))
            {
                return lastResult with { Elapsed = Stopwatch.GetElapsedTime(start) };
            }

            try
            {
                await _retryPolicy.DelayAsync(attempt, executionOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception)
            {
                return lastResult with
                {
                    OperationStatus = TransactionOperationStatus.Cancelled,
                    Exception = exception,
                    FailureStage = TransactionFailureStage.RetryDelay,
                    Elapsed = Stopwatch.GetElapsedTime(start)
                };
            }
        }

        return lastResult!;
    }

    /// <inheritdoc />
    public ValueTask<TransactionResult<T>> ExecuteWithRetryAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        string? correlationId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteWithRetryAsync(
            operation,
            _options.DefaultExecutionOptions,
            correlationId,
            cancellationToken);

    /// <inheritdoc />
    public async ValueTask<TransactionResult<T>> ExecuteParticipantAsync<T>(
        ITransactionContext context,
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        if (!string.Equals(
            context.Identity.ConfigurationKey,
            _configurationKey,
            StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Transaction participation is incompatible with this configuration. " +
                $"Participant configuration '{context.Identity.ConfigurationKey ?? "default"}' " +
                $"cannot be used by coordinator configuration '{_configurationKey ?? "default"}'.");
        }
        ITransactionContext participantContext = context is TransactionScope scope
            ? new TransactionScope.TransactionContextView(scope)
            : context;
        ITransactionContextLifecycle? lifecycle = participantContext as ITransactionContextLifecycle;
        lifecycle?.EnterParticipantWork();
        try
        {
            long start = Stopwatch.GetTimestamp();
            T? value = default;
            Exception? failure = null;
            TransactionOperationStatus status = TransactionOperationStatus.Succeeded;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                TransactionDecision<T> decision = await operation(participantContext, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The operation returned a null transaction decision.");
                if (decision.IsSuccess)
                {
                    value = decision.Value;
                }
                else
                {
                    failure = decision.Failure;
                    status = TransactionOperationStatus.Failed;
                    participantContext.MarkRollbackOnly(failure);
                }
            }
            catch (OperationCanceledException exception)
            {
                failure = exception;
                status = TransactionOperationStatus.Cancelled;
                participantContext.MarkRollbackOnly(exception);
            }
            catch (Exception exception)
            {
                failure = exception;
                status = TransactionOperationStatus.Failed;
                participantContext.MarkRollbackOnly(exception);
            }

            return new TransactionResult<T>(
                participantContext.Identity,
                status,
                participantContext.Outcome,
                value,
                failure,
                failure is null ? TransactionFailureStage.None : TransactionFailureStage.ParticipantExecution,
                failure is null ? TransactionFailureKind.Unknown : _provider.ClassifyFailure(failure, TransactionFailureStage.ParticipantExecution),
                participantContext.IsRollbackOnly,
                Stopwatch.GetElapsedTime(start),
                [],
                []);
        }
        finally
        {
            lifecycle?.ExitParticipantWork();
        }
    }

    private TransactionIdentity CreateIdentity(string? correlationId) =>
        TransactionIdentity.Create(correlationId, _provider.Name, _configurationKey);

    private static void RecordDiagnostics<T>(TransactionResult<T> result, long start, Activity? activity)
    {
        activity?.SetTag("txnfuse.operation.status", result.OperationStatus.ToString());
        activity?.SetTag("txnfuse.database.outcome", result.DatabaseOutcome.ToString());
        activity?.SetTag("txnfuse.failure.stage", result.FailureStage.ToString());
        activity?.SetTag("txnfuse.configuration", result.Identity.ConfigurationKey);
        var tags = new TagList
        {
            { "provider", result.Identity.Provider ?? "unknown" },
            { "outcome", result.DatabaseOutcome.ToString() },
            { "operation", result.OperationStatus.ToString() },
            { "configuration", result.Identity.ConfigurationKey ?? "default" }
        };
        TxnFuseDiagnostics.Executions.Add(1, tags);
        TxnFuseDiagnostics.Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, tags);
    }

    private static async ValueTask TryRollbackAsync(ITransactionScope scope)
    {
        try
        {
            await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The scope retains rollback/cleanup failures and its authoritative outcome.
        }
    }
}
