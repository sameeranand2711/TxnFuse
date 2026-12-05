using System.Data.Common;
using System.Runtime.ExceptionServices;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Models;
using TxnFuse.Abstractions.Options;

namespace TxnFuse.Core;

internal interface ITransactionContextLifecycle
{
    void EnterParticipantWork();
    void ExitParticipantWork();
}

internal sealed class TransactionScope :
    ITransactionScope,
    IExternalTransactionScope,
    ITransactionContextLifecycle
{
    private enum Lifecycle
    {
        Active,
        Committing,
        RollingBack,
        Prepared,
        Completed,
        Disposed
    }

    internal sealed class TransactionContextView(TransactionScope scope) :
        ITransactionContext,
        ITransactionContextLifecycle
    {
        private int _activeChild;

        public TransactionIdentity Identity => scope.Identity;
        public TransactionOwnership ConnectionOwnership => scope.ConnectionOwnership;
        public TransactionOwnership TransactionOwnership => scope.TransactionOwnership;
        public DbConnection Connection => scope.Connection;
        public DbTransaction Transaction => scope.Transaction;
        public TransactionOutcome Outcome => scope.Outcome;
        public bool IsRollbackOnly => scope.IsRollbackOnly;
        public Exception? RollbackReason => scope.RollbackReason;

        public void MarkRollbackOnly(Exception? reason = null) => scope.MarkRollbackOnly(reason);

        public ValueTask<T> ExecuteJoinedAsync<T>(
            Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
            CancellationToken cancellationToken = default) =>
            ExecuteChildAsync(() => scope.ExecuteJoinedFromNestedContextAsync(operation, cancellationToken));

        public ValueTask<T> ExecuteSavepointAsync<T>(
            Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
            CancellationToken cancellationToken = default) =>
            ExecuteChildAsync(() => scope.ExecuteSavepointFromNestedContextAsync(operation, cancellationToken));

        public void RegisterBeforeCommit(
            Func<ITransactionPreparationContext, CancellationToken, ValueTask> callback) =>
            scope.RegisterBeforeCommitFromNestedContext(callback);

        public void RegisterAfterCommit(Func<TransactionIdentity, CancellationToken, ValueTask> callback) =>
            scope.RegisterAfterCommitFromNestedContext(callback);

        private async ValueTask<T> ExecuteChildAsync<T>(Func<ValueTask<T>> execute)
        {
            if (Interlocked.CompareExchange(ref _activeChild, 1, 0) != 0)
            {
                throw new InvalidOperationException("Overlapping nested operations on one transaction context are not supported.");
            }

            try
            {
                return await execute().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _activeChild, 0);
            }
        }

        void ITransactionContextLifecycle.EnterParticipantWork() =>
            scope.EnterParticipantWork();

        void ITransactionContextLifecycle.ExitParticipantWork() =>
            scope.ExitParticipantWork();
    }

    private sealed class TransactionPreparationContextView(TransactionScope scope) :
        ITransactionPreparationContext
    {
        public TransactionIdentity Identity => scope.Identity;
        public TransactionOwnership ConnectionOwnership => scope.ConnectionOwnership;
        public TransactionOwnership TransactionOwnership => scope.TransactionOwnership;
        public DbConnection Connection => scope.Connection;
        public DbTransaction Transaction => scope.Transaction;
        public TransactionOutcome Outcome => scope.Outcome;
        public bool IsRollbackOnly => scope.IsRollbackOnly;
        public Exception? RollbackReason => scope.RollbackReason;

        public void MarkRollbackOnly(Exception? reason = null) =>
            scope.MarkRollbackOnlyDuringPreparation(reason);
    }

    private readonly DbConnection _connection;
    private readonly DbTransaction _transaction;
    private readonly bool _ownsConnection;
    private readonly bool _ownsTransaction;
    private readonly TransactionOptions _options;
    private readonly ITransactionProvider _provider;
    private readonly IReadOnlyList<ITransactionObserver> _observers;
    private readonly List<Func<ITransactionPreparationContext, CancellationToken, ValueTask>> _beforeCommit = [];
    private readonly List<Func<TransactionIdentity, CancellationToken, ValueTask>> _afterCommit = [];
    private readonly List<Exception> _notificationErrors = [];
    private readonly List<Exception> _cleanupErrors = [];
    private readonly object _stateGate = new();
    private int _finalizationActive;
    private int _rootChildOperation;
    private int _activeChildren;
    private Lifecycle _lifecycle = Lifecycle.Active;
    private bool _beforeCommitCallbacksActive;
    private TransactionOutcome _outcome = TransactionOutcome.PendingOwnerCompletion;
    private Exception? _rollbackReason;
    private bool _rollbackOnly;
    private bool _notificationsCompleted;
    private long _savepointNumber;
    private TransactionFailureStage _failureStage;

    public TransactionScope(
        DbConnection connection,
        DbTransaction transaction,
        bool ownsConnection,
        bool ownsTransaction,
        TransactionIdentity identity,
        TransactionOptions options,
        ITransactionProvider provider,
        IReadOnlyList<ITransactionObserver> observers)
    {
        _connection = connection;
        _transaction = transaction;
        _ownsConnection = ownsConnection;
        _ownsTransaction = ownsTransaction;
        Identity = identity;
        _options = options;
        _provider = provider;
        _observers = observers;
    }

    public TransactionIdentity Identity { get; }
    public TransactionOwnership ConnectionOwnership => _ownsConnection ? TransactionOwnership.Coordinator : TransactionOwnership.Caller;
    public TransactionOwnership TransactionOwnership => _ownsTransaction ? TransactionOwnership.Coordinator : TransactionOwnership.Caller;
    public DbConnection Connection => _connection;
    public DbTransaction Transaction => _transaction;
    public TransactionOutcome Outcome => _outcome;
    public bool IsRollbackOnly => _rollbackOnly;
    public Exception? RollbackReason => _rollbackReason;
    public IReadOnlyList<Exception> NotificationErrors => _notificationErrors;
    public IReadOnlyList<Exception> CleanupErrors => _cleanupErrors;
    public TransactionFailureStage FailureStage => _failureStage;

    public void MarkRollbackOnly(Exception? reason = null)
    {
        lock (_stateGate)
        {
            EnsureActiveUnsafe();
            if (_finalizationActive != 0)
            {
                throw new InvalidOperationException("Cannot change rollback-only state during finalization.");
            }

            _rollbackOnly = true;
            _rollbackReason ??= reason;
        }
    }

    private void MarkRollbackOnlyDuringPreparation(Exception? reason)
    {
        lock (_stateGate)
        {
            if (_lifecycle != Lifecycle.Committing || !_beforeCommitCallbacksActive)
            {
                throw new InvalidOperationException("Rollback-only can only be requested through an active preparation callback.");
            }

            _rollbackOnly = true;
            _rollbackReason ??= reason;
        }
    }

    internal void EnterParticipantWork() => EnterNestedOperation();

    internal void ExitParticipantWork() => ExitNestedOperation();

    void ITransactionContextLifecycle.EnterParticipantWork() =>
        EnterParticipantWork();

    void ITransactionContextLifecycle.ExitParticipantWork() =>
        ExitParticipantWork();

    public async ValueTask<T> ExecuteJoinedAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        EnterRootChildOperation();

        try
        {
            return await ExecuteJoinedCoreAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _rootChildOperation, 0);
        }
    }

    public async ValueTask<T> ExecuteSavepointAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        EnterRootChildOperation();
        try
        {
            return await ExecuteSavepointCoreAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _rootChildOperation, 0);
        }
    }

    internal ValueTask<T> ExecuteJoinedFromNestedContextAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken) =>
        ExecuteJoinedCoreAsync(operation, cancellationToken);

    internal ValueTask<T> ExecuteSavepointFromNestedContextAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken) =>
        ExecuteSavepointCoreAsync(operation, cancellationToken);

    private async ValueTask<T> ExecuteJoinedCoreAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken)
    {
        EnterNestedOperation();
        try
        {
            return await operation(new TransactionContextView(this), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            MarkRollbackOnly(exception);
            throw;
        }
        finally
        {
            ExitNestedOperation();
        }
    }

    private async ValueTask<T> ExecuteSavepointCoreAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken)
    {
        EnsureActive();
        if (!_options.EnableSavepoints || !_provider.SupportsSavepoints(_transaction))
        {
            throw new NotSupportedException($"Provider '{_provider.Name}' does not support enabled savepoints.");
        }

        EnterNestedOperation();
        string savepoint = $"txnfuse_{Interlocked.Increment(ref _savepointNumber):x}";
        int beforeCommitCount = _beforeCommit.Count;
        int afterCommitCount = _afterCommit.Count;
        try
        {
            try
            {
                await _transaction.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _failureStage = TransactionFailureStage.Savepoint;
                MarkRollbackOnly(exception);
                throw;
            }

            T result;
            try
            {
                result = await operation(new TransactionContextView(this), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception operationError)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
                    await _transaction.RollbackAsync(savepoint, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception recoveryError)
                {
                    MarkRollbackOnly(recoveryError);
                    _failureStage = TransactionFailureStage.Savepoint;
                    throw new AggregateException(
                        "The nested operation failed and savepoint recovery also failed.",
                        operationError,
                        recoveryError);
                }

                RemoveNestedCallbacks(beforeCommitCount, afterCommitCount);
                try
                {
                    using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
                    await _transaction.ReleaseAsync(savepoint, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception releaseError)
                {
                    MarkRollbackOnly(releaseError);
                    _failureStage = TransactionFailureStage.Savepoint;
                    throw new AggregateException(
                        "The nested operation was rolled back but its savepoint could not be released.",
                        operationError,
                        releaseError);
                }

                ExceptionDispatchInfo.Capture(operationError).Throw();
                throw;
            }

            try
            {
                await _transaction.ReleaseAsync(savepoint, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _failureStage = TransactionFailureStage.Savepoint;
                MarkRollbackOnly(exception);
                throw;
            }

            return result;
        }
        finally
        {
            ExitNestedOperation();
        }
    }

    public void RegisterBeforeCommit(
        Func<ITransactionPreparationContext, CancellationToken, ValueTask> callback) =>
        RegisterBeforeCommitCore(callback, allowNestedContext: false);

    internal void RegisterBeforeCommitFromNestedContext(
        Func<ITransactionPreparationContext, CancellationToken, ValueTask> callback) =>
        RegisterBeforeCommitCore(callback, allowNestedContext: true);

    private void RegisterBeforeCommitCore(
        Func<ITransactionPreparationContext, CancellationToken, ValueTask> callback,
        bool allowNestedContext)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_stateGate)
        {
            EnsureActiveUnsafe();
            if (_finalizationActive != 0 || (!allowNestedContext && _activeChildren != 0))
            {
                throw new InvalidOperationException("Cannot register callbacks during finalization or overlapping nested work.");
            }

            _beforeCommit.Add(callback);
        }
    }

    public void RegisterAfterCommit(Func<TransactionIdentity, CancellationToken, ValueTask> callback) =>
        RegisterAfterCommitCore(callback, allowNestedContext: false);

    internal void RegisterAfterCommitFromNestedContext(
        Func<TransactionIdentity, CancellationToken, ValueTask> callback) =>
        RegisterAfterCommitCore(callback, allowNestedContext: true);

    private void RegisterAfterCommitCore(
        Func<TransactionIdentity, CancellationToken, ValueTask> callback,
        bool allowNestedContext)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_stateGate)
        {
            EnsureActiveUnsafe();
            if (_finalizationActive != 0 || (!allowNestedContext && _activeChildren != 0))
            {
                throw new InvalidOperationException("Cannot register callbacks during finalization or overlapping nested work.");
            }

            _afterCommit.Add(callback);
        }
    }

    private async ValueTask RunBeforeCommitCallbacksAsync(CancellationToken cancellationToken)
    {
        foreach (ITransactionObserver observer in _observers)
        {
            await observer.BeforeCommitAsync(Identity, cancellationToken).ConfigureAwait(false);
        }

        lock (_stateGate)
        {
            _beforeCommitCallbacksActive = true;
        }

        try
        {
            var context = new TransactionPreparationContextView(this);
            foreach (Func<ITransactionPreparationContext, CancellationToken, ValueTask> callback in _beforeCommit)
            {
                await callback(context, cancellationToken).ConfigureAwait(false);
                if (_rollbackOnly)
                {
                    throw new InvalidOperationException(
                        "A before-commit callback marked the transaction rollback-only.",
                        _rollbackReason);
                }
            }
        }
        finally
        {
            lock (_stateGate)
            {
                _beforeCommitCallbacksActive = false;
            }
        }
    }

    public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        EnterFinalization();
        try
        {
            EnsureActive();
            if (!_ownsTransaction)
            {
                throw new InvalidOperationException("TxnFuse does not own this transaction; call PrepareForExternalCommitAsync instead.");
            }

            if (HasActiveChildren())
            {
                throw new InvalidOperationException("Cannot finalize while nested work is still active.");
            }

            if (_rollbackOnly)
            {
                throw new InvalidOperationException("A rollback-only transaction cannot be committed.", _rollbackReason);
            }

            _lifecycle = Lifecycle.Committing;
            try
            {
                await RunBeforeCommitCallbacksAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _failureStage = TransactionFailureStage.BeforeCommit;
                _rollbackOnly = true;
                _rollbackReason ??= exception;
                _lifecycle = Lifecycle.Active;
                throw;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                _lifecycle = Lifecycle.Active;
                cancellationToken.ThrowIfCancellationRequested();
            }

            try
            {
                await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                _outcome = TransactionOutcome.Committed;
                _lifecycle = Lifecycle.Completed;
            }
            catch (Exception exception)
            {
                _failureStage = TransactionFailureStage.Commit;
                _outcome = TransactionOutcome.Uncertain;
                _lifecycle = Lifecycle.Completed;
                _rollbackOnly = true;
                _rollbackReason = exception;
                await NotifyCompletionAsync().ConfigureAwait(false);
                throw;
            }

            await NotifyCommittedAsync(cancellationToken).ConfigureAwait(false);
            await NotifyCompletionAsync().ConfigureAwait(false);
        }
        finally
        {
            ExitFinalization();
        }
    }

    public async ValueTask PrepareForExternalCommitAsync(CancellationToken cancellationToken = default)
    {
        EnterFinalization();
        try
        {
            lock (_stateGate)
            {
                if (_lifecycle == Lifecycle.Prepared)
                {
                    return;
                }

                EnsureActiveUnsafe();
            }

            if (_ownsTransaction)
            {
                throw new InvalidOperationException("The coordinator owns this transaction; call CommitAsync instead.");
            }

            if (_rollbackOnly)
            {
                throw new InvalidOperationException("A rollback-only transaction cannot be authorized for external commit.", _rollbackReason);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (HasActiveChildren())
            {
                throw new InvalidOperationException("Cannot prepare while nested work is still active.");
            }

            _lifecycle = Lifecycle.Committing;
            try
            {
                await RunBeforeCommitCallbacksAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception exception)
            {
                _failureStage = TransactionFailureStage.BeforeCommit;
                _rollbackOnly = true;
                _rollbackReason ??= exception;
                _lifecycle = Lifecycle.Active;
                throw;
            }

            lock (_stateGate)
            {
                _lifecycle = Lifecycle.Prepared;
            }
        }
        finally
        {
            ExitFinalization();
        }
    }

    public async ValueTask NotifyExternalCompletionAsync(
        TransactionOutcome outcome,
        CancellationToken cancellationToken = default)
    {
        if (outcome is not (TransactionOutcome.Committed or TransactionOutcome.RolledBack or TransactionOutcome.Uncertain))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), "Only a final authoritative outcome can be reported.");
        }

        EnterFinalization();
        try
        {
            if (_ownsTransaction)
            {
                throw new InvalidOperationException("The coordinator owns this transaction and cannot accept an external outcome.");
            }

            EnsureExternalCompletionState(outcome);
            if (HasActiveChildren())
            {
                throw new InvalidOperationException("Cannot report completion while nested work is still active.");
            }

            _outcome = outcome;
            _lifecycle = Lifecycle.Completed;
            if (outcome == TransactionOutcome.Committed)
            {
                await NotifyCommittedAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (outcome == TransactionOutcome.RolledBack)
            {
                await NotifyRolledBackAsync(cancellationToken).ConfigureAwait(false);
            }

            await NotifyCompletionAsync().ConfigureAwait(false);
        }
        finally
        {
            ExitFinalization();
        }
    }

    public async ValueTask RollbackAsync(CancellationToken cancellationToken = default)
    {
        EnterFinalization();
        try
        {
            EnsureActive();
            if (!_ownsTransaction)
            {
                throw new InvalidOperationException("TxnFuse does not own this transaction and cannot roll it back.");
            }

            if (HasActiveChildren())
            {
                throw new InvalidOperationException("Cannot finalize while nested work is still active.");
            }

            await RollbackOwnedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitFinalization();
        }
    }

    public async ValueTask DisposeAsync()
    {
        EnterFinalization();
        List<Exception> disposeErrors = [];
        try
        {
            if (_lifecycle == Lifecycle.Disposed)
            {
                return;
            }

            if (HasActiveChildren())
            {
                throw new InvalidOperationException("Cannot dispose while nested work is still active.");
            }

            if (_lifecycle == Lifecycle.Active && _ownsTransaction)
            {
                using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
                try
                {
                    await RollbackOwnedAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    disposeErrors.Add(exception);
                }
            }

            if (_ownsTransaction)
            {
                try
                {
                    await _transaction.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    disposeErrors.Add(exception);
                }
            }

            if (_ownsConnection)
            {
                try
                {
                    await _connection.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    disposeErrors.Add(exception);
                }
            }

            _lifecycle = Lifecycle.Disposed;
            foreach (Exception error in disposeErrors)
            {
                if (!_cleanupErrors.Contains(error))
                {
                    _cleanupErrors.Add(error);
                }
            }
        }
        finally
        {
            ExitFinalization();
        }

        if (disposeErrors.Count != 0)
        {
            throw new AggregateException("One or more transaction resources could not be released.", disposeErrors);
        }
    }

    private async ValueTask RollbackOwnedAsync(CancellationToken cancellationToken)
    {
        if (_lifecycle is Lifecycle.Completed or Lifecycle.Disposed)
        {
            throw new InvalidOperationException("A completed transaction cannot be rolled back.");
        }

        _lifecycle = Lifecycle.RollingBack;
        using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
        CancellationToken cleanupToken = cleanup.Token;
        foreach (ITransactionObserver observer in _observers)
        {
            try
            {
                await observer.BeforeRollbackAsync(Identity, cleanupToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _notificationErrors.Add(exception);
            }
        }

        try
        {
            await _transaction.RollbackAsync(cleanupToken).ConfigureAwait(false);
            _outcome = TransactionOutcome.RolledBack;
            _lifecycle = Lifecycle.Completed;
        }
        catch (Exception exception)
        {
            _failureStage = TransactionFailureStage.Rollback;
            _outcome = TransactionOutcome.Uncertain;
            _lifecycle = Lifecycle.Completed;
            _cleanupErrors.Add(exception);
            await NotifyCompletionAsync().ConfigureAwait(false);
            throw;
        }

        await NotifyRolledBackAsync(cleanupToken).ConfigureAwait(false);
        await NotifyCompletionAsync().ConfigureAwait(false);
    }

    private async ValueTask NotifyCommittedAsync(CancellationToken cancellationToken)
    {
        foreach (ITransactionObserver observer in _observers)
        {
            try
            {
                await observer.AfterCommitAsync(Identity, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _notificationErrors.Add(exception);
            }
        }

        foreach (Func<TransactionIdentity, CancellationToken, ValueTask> callback in _afterCommit)
        {
            try
            {
                await callback(Identity, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _notificationErrors.Add(exception);
            }
        }
    }

    private async ValueTask NotifyRolledBackAsync(CancellationToken cancellationToken)
    {
        foreach (ITransactionObserver observer in _observers)
        {
            try
            {
                await observer.AfterRollbackAsync(Identity, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _notificationErrors.Add(exception);
            }
        }
    }

    private async ValueTask NotifyCompletionAsync()
    {
        if (_notificationsCompleted)
        {
            return;
        }

        _notificationsCompleted = true;
        using var notificationTimeout = new CancellationTokenSource(_options.NotificationTimeout);
        foreach (ITransactionObserver observer in _observers)
        {
            if (notificationTimeout.IsCancellationRequested)
            {
                _notificationErrors.Add(new TimeoutException(
                    $"Transaction completion notifications exceeded {_options.NotificationTimeout}."));
                break;
            }

            Task notification = Task.Run(
                async () => await observer.OnCompletionAsync(
                    Identity,
                    _outcome,
                    notificationTimeout.Token).ConfigureAwait(false),
                CancellationToken.None);
            _ = notification.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            try
            {
                await notification.WaitAsync(notificationTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (notificationTimeout.IsCancellationRequested)
            {
                _notificationErrors.Add(new TimeoutException(
                    $"Transaction completion notifications exceeded {_options.NotificationTimeout}.",
                    exception));
                break;
            }
            catch (Exception exception)
            {
                _notificationErrors.Add(exception);
            }
        }
    }

    private void RemoveNestedCallbacks(int beforeCommitCount, int afterCommitCount)
    {
        if (_beforeCommit.Count > beforeCommitCount)
        {
            _beforeCommit.RemoveRange(beforeCommitCount, _beforeCommit.Count - beforeCommitCount);
        }

        if (_afterCommit.Count > afterCommitCount)
        {
            _afterCommit.RemoveRange(afterCommitCount, _afterCommit.Count - afterCommitCount);
        }
    }

    private void EnsureActive()
    {
        lock (_stateGate)
        {
            EnsureActiveUnsafe();
        }
    }

    private void EnsureActiveUnsafe()
    {
        if (_lifecycle != Lifecycle.Active)
        {
            throw new InvalidOperationException($"Transaction context is not active (state: {_lifecycle}).");
        }
    }

    private void EnsureExternalCompletionState(TransactionOutcome outcome)
    {
        lock (_stateGate)
        {
            if (_lifecycle is not (Lifecycle.Active or Lifecycle.Prepared))
            {
                throw new InvalidOperationException(
                    $"External completion cannot be reported in state {_lifecycle}.");
            }

            if (outcome == TransactionOutcome.Committed && _lifecycle != Lifecycle.Prepared)
            {
                throw new InvalidOperationException(
                    "PrepareForExternalCommitAsync must succeed before reporting an external commit.");
            }
        }
    }

    private void EnterRootChildOperation()
    {
        if (Interlocked.CompareExchange(ref _rootChildOperation, 1, 0) != 0)
        {
            throw new InvalidOperationException("Overlapping nested operations on one transaction context are not supported.");
        }

        try
        {
            EnsureActive();
        }
        catch
        {
            Volatile.Write(ref _rootChildOperation, 0);
            throw;
        }
    }

    private void EnterNestedOperation()
    {
        lock (_stateGate)
        {
            EnsureActiveUnsafe();
            if (_finalizationActive != 0)
            {
                throw new InvalidOperationException("Transaction finalization is already in progress.");
            }

            _activeChildren++;
        }
    }

    private void ExitNestedOperation()
    {
        lock (_stateGate)
        {
            _activeChildren--;
        }
    }

    private bool HasActiveChildren()
    {
        lock (_stateGate)
        {
            return _activeChildren != 0;
        }
    }

    private void EnterFinalization()
    {
        lock (_stateGate)
        {
            if (_finalizationActive != 0)
            {
                throw new InvalidOperationException("A transaction finalization operation is already in progress.");
            }

            _finalizationActive = 1;
        }
    }

    private void ExitFinalization()
    {
        lock (_stateGate)
        {
            _finalizationActive = 0;
        }
    }
}
