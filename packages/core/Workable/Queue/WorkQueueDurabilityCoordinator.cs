using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Workable;

internal sealed class WorkQueueDurabilityCoordinator(
    IWorkPersistenceStore? store,
    WorkSystemId workSystemId,
    string? workSystemName,
    WorkSystemIdempotencyDiagnosticsTracker idempotencyDiagnostics,
    Func<bool> isAcceptingWork,
    Func<CancellationToken> getSystemExecutionToken,
    Func<IReadOnlyList<WorkQueueDurabilityEntry>, CancellationToken, Task> acceptPersistedEntries,
    Action<WorkerId> leaseLost,
    ILogger? logger = null,
    TimeSpan? readerPollInterval = null,
    TimeSpan? leaseRenewalInterval = null,
    TimeSpan? retryDelay = null,
    TimeSpan? leaseDuration = null,
    int batchSize = 100,
    int recentClaimSampleCapacity = 0,
    Func<WorkQueueDurabilityFailedEntry, CancellationToken, Task>? acceptPersistedFailedEntry = null,
    TimeSpan? cleanupRetryDelay = null)
{
    private readonly ILogger effectiveLogger = logger ?? NullLogger.Instance;
    private readonly ConcurrentDictionary<WorkerId, WorkQueueDurabilityLease> leases = [];
    private readonly ConcurrentDictionary<WorkerId, byte> idempotencyReservations = [];
    private readonly ConcurrentDictionary<WorkerId, byte> retainedFailures = [];
    private readonly Dictionary<WorkerId, AcceptedWorkerWaiter> acceptedWorkerWaiters = [];
    private readonly WorkSystemDurabilityDiagnosticsTracker diagnostics = new(recentClaimSampleCapacity);
    private readonly Channel<WorkQueueDurabilityCleanupItem> cleanup = Channel.CreateUnbounded<WorkQueueDurabilityCleanupItem>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly DurableReaderSignal readerSignal = new();
    private readonly TimeSpan defaultReaderPollInterval = readerPollInterval ?? WorkQueueDurabilityConfiguration.DefaultFallbackPollingInterval;
    private readonly TimeSpan leaseRenewalInterval = leaseRenewalInterval ?? TimeSpan.FromSeconds(10);
    private readonly TimeSpan retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
    private readonly TimeSpan cleanupRetryDelay = cleanupRetryDelay ?? TimeSpan.FromSeconds(10);
    private readonly TimeSpan cleanupDebounce = TimeSpan.FromMilliseconds(50);
    private readonly TimeSpan leaseDuration = leaseDuration ?? TimeSpan.FromMinutes(1);
    private readonly string ownerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";
    private readonly int claimBatchSize = batchSize;
    private readonly bool recordClaimSamples = recentClaimSampleCapacity > 0;
    private readonly IWorkPersistenceStore? activeStore = store;
    private long readerPollIntervalTicks = (readerPollInterval ?? WorkQueueDurabilityConfiguration.DefaultFallbackPollingInterval).Ticks;
    private Task? readerTask;
    private Task? failedRecoveryTask;
    private Task? leaseRenewalTask;
    private Task? cleanupTask;

    public WorkSystemDurabilityDiagnostics Diagnostics
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            AcceptedWorkerWaiter[] acceptedWaiterSnapshot;
            lock (this.acceptedWorkerWaiters)
            {
                acceptedWaiterSnapshot = this.acceptedWorkerWaiters.Values.ToArray();
            }
            var oldestAcceptedWaiterAt = acceptedWaiterSnapshot.Length == 0
                ? (DateTimeOffset?)null
                : acceptedWaiterSnapshot.Min(waiter => waiter.CreatedAt);
            var oldestAcceptedWaiterAge = oldestAcceptedWaiterAt is { } acceptedAt && acceptedAt < now
                ? now - acceptedAt
                : TimeSpan.Zero;

            return this.diagnostics.Snapshot(
                acceptedWaiterSnapshot.Length,
                oldestAcceptedWaiterAge);
        }
    }

    internal long ReaderSignals => this.readerSignal.Count;

    public async Task InitializeAndDrain(
        IReadOnlyList<WorkDefinition> definitions,
        CancellationToken cancellationToken)
    {
        if (this.activeStore is null)
        {
            return;
        }

        this.ConfigureFallbackPolling(definitions);
        this.LogInitializationStarting();
        var loggedStoreUnavailableWarning = false;

        try
        {
            await this.activeStore.Initialize(
                new WorkQueueDurabilityInitializationContext(
                    workSystemId,
                    workSystemName,
                    definitions),
                cancellationToken);
        }
        catch (WorkPersistenceStoreUnavailableException exception)
        {
            this.LogInitializationFailure(exception);
            loggedStoreUnavailableWarning = true;
        }

        if (this.activeStore.SupportsFailedWorkerRecovery)
        {
            try
            {
                await this.RetryStartupDrainUntilSucceeded(
                    this.RecoverFailedUntilEmpty,
                    "failed-work recovery",
                    cancellationToken);
            }
            catch (WorkPersistenceStoreUnavailableException exception)
            {
                if (!loggedStoreUnavailableWarning)
                {
                    this.LogStartupDrainFailure(exception);
                    loggedStoreUnavailableWarning = true;
                }
            }
        }

        try
        {
            await this.RetryStartupDrainUntilSucceeded(
                this.DrainReadyUntilEmpty,
                "ready-work drain",
                cancellationToken);
        }
        catch (WorkPersistenceStoreUnavailableException exception)
        {
            if (!loggedStoreUnavailableWarning)
            {
                this.LogStartupDrainFailure(exception);
            }
        }
    }

    public async Task<WorkQueueOutcome> Enqueue(
        WorkQueueDurabilityEnqueueRequest request,
        CancellationToken cancellationToken)
    {
        if (this.activeStore is null)
        {
            return WorkQueueOutcome.Invalid(
                [WorkMessage.Error(
                    "workable.queue_durability.store_required",
                    "Durable queueing is enabled for this work, but no durable queue store is registered.",
                    "configuration.coordination.durability")]);
        }

        try
        {
            await this.activeStore.Enqueue(request, cancellationToken);
        }
        catch (WorkQueueDurabilityDuplicateException exception)
        {
            if (request.Idempotency?.SubjectId is { } subjectId)
            {
                idempotencyDiagnostics.RecordDuplicateRejected(
                    request.Definition.Id,
                    subjectId,
                    WorkCoordinationStorage.Persistent);
            }

            return WorkQueueOutcome.Invalid(
                [WorkMessage.Error(
                    "workable.queue_durability.duplicate",
                    exception.Message,
                    "input.subjectId")]);
        }
        catch (WorkPersistenceStoreUnavailableException exception)
        {
            return WorkQueueOutcome.Invalid(
                [WorkMessage.Error(
                    "workable.queue_durability.store_unreachable",
                    this.CreateStoreUnreachableMessage(exception),
                    "configuration.coordination.durability")]);
        }

        return WorkQueueOutcome.Accepted(
            request.WorkerId,
            [WorkMessage.Info(
                "workable.queue_durability.persisted",
                "Worker enqueue was persisted to the durable queue store and will start after the durable row is visible to the queue reader.",
                "configuration.coordination.durability")]);
    }

    public async Task<WorkQueueOutcome> ReserveIdempotency(
        WorkIdempotencyPersistenceRequest request,
        CancellationToken cancellationToken)
    {
        if (this.activeStore is null)
        {
            return WorkQueueOutcome.Invalid(
                [WorkMessage.Error(
                    "workable.idempotency.persistence_store_required",
                    "Persistence-backed idempotency is enabled for this work, but no work persistence store is registered.",
                    "configuration.coordination.storage")]);
        }

        try
        {
            await this.activeStore.ReserveIdempotency(request, cancellationToken);
            this.idempotencyReservations[request.WorkerId] = 0;
        }
        catch (WorkQueueDurabilityDuplicateException exception)
        {
            idempotencyDiagnostics.RecordDuplicateRejected(
                request.Definition.Id,
                request.SubjectId,
                WorkCoordinationStorage.Persistent);
            return WorkQueueOutcome.Invalid(
                [WorkMessage.Error(
                    "workable.idempotency.duplicate_subject",
                    exception.Message,
                    "input.subjectId")]);
        }
        catch (WorkPersistenceStoreUnavailableException exception)
        {
            return WorkQueueOutcome.Invalid(
                [WorkMessage.Error(
                    "workable.idempotency.persistence_store_unreachable",
                    this.CreateStoreUnreachableMessage(exception),
                    "configuration.coordination.storage")]);
        }

        return WorkQueueOutcome.Accepted(request.WorkerId);
    }

    public WorkQueueDurabilityEnqueueRequest CreateRequest(
        WorkerId workerId,
        RegisteredWork registeredWork,
        WorkInput? input,
        WorkerOptions options,
        WorkConfiguration configuration,
        WorkRequestContext requestContext,
        DateTimeOffset createdAt,
        WorkQueueDurabilityIdempotency? idempotency,
        WorkflowProvenance? workflowProvenance = null)
        => new WorkQueueDurabilityEnqueueRequest(
            workSystemId,
            workSystemName,
            workerId,
            registeredWork.Definition,
            input,
            options,
            configuration,
            requestContext,
            createdAt,
            idempotency,
            options.QueueDurabilityTransaction)
        {
            WorkflowProvenance = workflowProvenance,
        };

    public WorkIdempotencyPersistenceRequest CreateIdempotencyRequest(
        WorkerId workerId,
        RegisteredWork registeredWork,
        WorkSubjectId subjectId,
        WorkerOptions options,
        WorkRequestContext requestContext,
        DateTimeOffset createdAt)
        => new(
            workSystemId,
            workSystemName,
            workerId,
            registeredWork.Definition,
            subjectId,
            requestContext,
            createdAt,
            options.QueueDurabilityTransaction);

    public void StartBackgroundTasks()
    {
        if (this.activeStore is null)
        {
            return;
        }

        var executionToken = getSystemExecutionToken();
        if (this.activeStore is IWorkLifecycleStore history)
        {
            _ = Task.Run(() => this.RunApprovalRetention(history, executionToken), CancellationToken.None);
        }

        this.readerTask = Task.Run(() => this.RunReader(executionToken), CancellationToken.None);
        if (this.activeStore.SupportsFailedWorkerRecovery)
        {
            this.failedRecoveryTask = Task.Run(() => this.RunFailedRecovery(executionToken), CancellationToken.None);
        }

        this.leaseRenewalTask = Task.Run(() => this.RunLeaseRenewal(executionToken), CancellationToken.None);
        // Stop flushes this single-reader channel but leaves it open for late
        // cleanup. Reuse its consumer when the same work system starts again.
        this.cleanupTask ??= Task.Run(() => this.RunCleanup(CancellationToken.None), CancellationToken.None);
    }

    public async Task StopBackgroundTasks(CancellationToken cancellationToken)
    {
        if (this.activeStore is null || this.cleanupTask is null)
        {
            return;
        }

        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await this.cleanup.Writer.WriteAsync(
            new WorkQueueDurabilityCleanupItem(
                default,
                WorkQueueDurabilityCleanupKind.Flush,
                Flushed: flushed),
            cancellationToken);
        await flushed.Task.WaitAsync(cancellationToken);
    }

    public void SignalReader(WorkerId? workerId = null)
    {
        if (this.activeStore is not null)
        {
            this.readerSignal.Notify(workerId);
        }
    }

    public void SignalAccepted(WorkerRecord worker)
    {
        lock (this.acceptedWorkerWaiters)
        {
            if (this.acceptedWorkerWaiters.Remove(worker.Id, out var accepted))
            {
                accepted.Waiter.TrySetResult(worker);
            }
        }
    }

    public IWorkerHandle CreateHandle(
        WorkQueueOutcome outcome,
        Func<WorkerId, WorkerRecord?> getExisting)
        => WorkerHandle.AcceptedWhenAvailable(
            outcome,
            (workerId, cancellationToken) => this.WaitForAcceptedWorker(workerId, getExisting, cancellationToken));

    private async Task<WorkerRecord?> WaitForAcceptedWorker(
        WorkerId workerId,
        Func<WorkerId, WorkerRecord?> getExisting,
        CancellationToken cancellationToken)
    {
        if (getExisting(workerId) is { } existing)
        {
            return existing;
        }

        AcceptedWorkerWaiter accepted;
        lock (this.acceptedWorkerWaiters)
        {
            if (!this.acceptedWorkerWaiters.TryGetValue(workerId, out accepted!))
            {
                accepted = new AcceptedWorkerWaiter();
                this.acceptedWorkerWaiters.Add(workerId, accepted);
            }
            accepted.Callers++;
        }
        this.SignalReader(workerId);

        if (getExisting(workerId) is { } materialized)
        {
            this.SignalAccepted(materialized);
            return materialized;
        }

        try
        {
            return await accepted.Waiter.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // This caller's wait already canceled. Publication during cleanup must not
            // replace that result or cause us to remove a later registration.
            lock (this.acceptedWorkerWaiters)
            {
                if (!accepted.Waiter.Task.IsCompletedSuccessfully && --accepted.Callers == 0)
                {
                    this.acceptedWorkerWaiters.Remove(workerId);
                }
            }
            throw;
        }
    }

    internal IEnumerable<WorkQueueDurabilityLease> ActiveLeases => this.leases.Select(pair => pair.Value);

    internal bool HasLease(WorkerId workerId) => this.leases.ContainsKey(workerId);

    public void TrackLease(WorkerId workerId, WorkQueueDurabilityLease lease)
        => this.leases[workerId] = lease;

    internal void ForgetClaims()
    {
        this.leases.Clear();
        this.retainedFailures.Clear();
    }

    public async Task<WorkQueueDurabilityLease?> CompleteDurably(
        WorkerId workerId,
        IWorkQueueDurabilityTransaction transaction,
        CancellationToken cancellationToken,
        Func<Task>? stageWorkflowReceipt = null)
    {
        if (this.activeStore is null)
        {
            throw new InvalidOperationException("Durable completion requires a registered work persistence store.");
        }

        if (!this.TryGetCleanupLease(workerId, out var lease) || (stageWorkflowReceipt is not null && lease is null))
        {
            throw new InvalidOperationException(
                "Durable completion requires a persisted durable queue row or persistence-backed idempotency reservation for the worker.");
        }

        var request = new WorkQueueDurabilityCleanupRequest(workerId, lease);
        try
        {
            await this.activeStore.DeleteFinal([request], transaction, cancellationToken);
            if (stageWorkflowReceipt is not null)
            {
                // The delete proved ownership and still holds its locks. A failure
                // here must roll back both the business write and queue deletion.
                await stageWorkflowReceipt();
            }
            this.RemoveLeaseIfCurrent(lease);
            this.idempotencyReservations.TryRemove(workerId, out _);
            this.retainedFailures.TryRemove(workerId, out _);
            return lease;
        }
        catch (WorkQueueDurabilityLeaseLostException exception)
        {
            this.HandleLostLeases(exception.Leases);
            throw;
        }
    }

    internal async Task<WorkExecutionResult?> ResolveWorkflowCompletion(WorkQueueDurabilityLease lease,
        Func<Task<WorkExecutionResult?>> readCommitted)
    {
        try
        {
            var result = await readCommitted();
            if (result is not null) return result;

            // An absent receipt alone cannot authorize a retry. The original queue
            // row and its unexpired lease must also have survived the rollback.
            await this.activeStore!.RenewLeases([lease], this.leaseDuration, CancellationToken.None);
            this.TrackLease(lease.WorkerId, lease);
            return null;
        }
        catch (Exception error) when (WorkerLifecycleExceptions.IsNonCritical(error))
        {
            this.effectiveLogger.LogWarning(error,
                "Could not confirm the transaction outcome or lease for workflow child {WorkerId}. Leaving recovery to the store.",
                lease.WorkerId);
            leaseLost(lease.WorkerId);
            throw new WorkQueueDurabilityLeaseLostException(lease);
        }
    }

    private bool TryGetCleanupLease(WorkerId workerId, out WorkQueueDurabilityLease? lease)
        => this.leases.TryGetValue(workerId, out lease) ||
            this.idempotencyReservations.ContainsKey(workerId) ||
            (this.activeStore?.SupportsFailedWorkerRecovery == false && this.retainedFailures.ContainsKey(workerId));

    public Task RetainFailed(
        WorkerId workerId,
        DateTimeOffset failedAt,
        IReadOnlyList<WorkMessage> messages)
    {
        if (this.activeStore is null || !this.TryGetCleanupLease(workerId, out var lease))
        {
            return Task.CompletedTask;
        }

        var retained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.QueueCleanup(workerId, lease, WorkQueueDurabilityCleanupKind.RetainFailed, failedAt, messages, retained);
        return retained.Task;
    }

    public void TrackRetainedFailure(WorkerId workerId)
        => this.retainedFailures[workerId] = 0;

    public void DeleteFinal(WorkerId workerId)
    {
        if (this.activeStore is null || !this.TryGetCleanupLease(workerId, out var lease))
        {
            return;
        }

        this.QueueCleanup(workerId, lease, WorkQueueDurabilityCleanupKind.DeleteFinal);
    }

    private async Task RunApprovalRetention(IWorkLifecycleStore history, CancellationToken token)
    {
        do
        {
            try
            {
                while (await history.DeleteExpiredApprovals(workSystemName, token) > 0)
                {
                    token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            // Providers can report timeouts and database errors directly, including during startup.
            catch (Exception error) when (WorkerLifecycleExceptions.IsNonCritical(error))
            {
                this.effectiveLogger.LogWarning(error, "Approval history cleanup failed for {WorkSystemName}. Retrying in one minute.", workSystemName);
            }
        }
        while (await this.DelayUnlessStopping(TimeSpan.FromMinutes(1), token));
    }

    private async Task RunReader(CancellationToken cancellationToken)
    {
        var waitForSignal = true;
        while (!cancellationToken.IsCancellationRequested && isAcceptingWork())
        {
            try
            {
                if (waitForSignal)
                {
                    await this.readerSignal.WaitAsync(this.ReaderPollInterval, cancellationToken);
                }

                await this.DrainReadyUntilEmpty(cancellationToken);
                this.RecordReaderSuccess();
                waitForSignal = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                this.RecordReaderFailure(exception);
                this.LogRetryingDurabilityFailure("ready-work reader", exception, this.retryDelay);
                waitForSignal = false;
                if (!await this.DelayUnlessStopping(this.retryDelay, cancellationToken))
                {
                    return;
                }
            }
        }
    }

    private async Task RunFailedRecovery(CancellationToken cancellationToken)
    {
        var waitForRecoveryInterval = true;
        while (!cancellationToken.IsCancellationRequested && isAcceptingWork())
        {
            try
            {
                if (waitForRecoveryInterval)
                {
                    await Task.Delay(this.leaseDuration, cancellationToken);
                }

                await this.RecoverFailedUntilEmpty(cancellationToken);
                this.RecordReaderSuccess();
                waitForRecoveryInterval = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                this.RecordReaderFailure(exception);
                this.LogRetryingDurabilityFailure("failed-work recovery", exception, this.retryDelay);
                waitForRecoveryInterval = false;
                if (!await this.DelayUnlessStopping(this.retryDelay, cancellationToken))
                {
                    return;
                }
            }
        }
    }

    private void QueueCleanup(
        WorkerId workerId,
        WorkQueueDurabilityLease? lease,
        WorkQueueDurabilityCleanupKind kind,
        DateTimeOffset? failedAt = null,
        IReadOnlyList<WorkMessage>? messages = null,
        TaskCompletionSource? flushed = null)
    {
        this.diagnostics.TrackCleanupQueued(workerId);
        var item = new WorkQueueDurabilityCleanupItem(workerId, kind, lease, failedAt, messages, flushed);
        if (!this.cleanup.Writer.TryWrite(item))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await this.cleanup.Writer.WriteAsync(item, CancellationToken.None);
                }
                catch (ChannelClosedException)
                {
                }
            }, CancellationToken.None);
        }
    }

    private async Task RunCleanup(CancellationToken cancellationToken)
    {
        var pending = new List<WorkQueueDurabilityCleanupItem>();
        var flushes = new List<TaskCompletionSource>();
        while (await this.WaitForCleanupWork(pending, cancellationToken))
        {
            try
            {
                for (var index = pending.Count - 1; index >= 0; index--)
                {
                    if (pending[index].Kind == WorkQueueDurabilityCleanupKind.Flush)
                    {
                        if (pending[index].Flushed is { } flushed)
                        {
                            flushes.Add(flushed);
                        }

                        pending.RemoveAt(index);
                    }
                }

                await this.ProcessCleanupBatch(pending, cancellationToken);
                foreach (var item in pending)
                {
                    item.Flushed?.TrySetResult();
                }
                pending.Clear();
                this.RecordCleanupSuccess();
                foreach (var flushed in flushes)
                {
                    flushed.TrySetResult();
                }

                flushes.Clear();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                this.RecordCleanupFailure(exception);
                this.LogRetryingDurabilityFailure(
                    "durable cleanup",
                    exception,
                    this.cleanupRetryDelay);
                if (!await this.DelayUnlessStopping(this.cleanupRetryDelay, cancellationToken))
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> WaitForCleanupWork(
        List<WorkQueueDurabilityCleanupItem> pending,
        CancellationToken cancellationToken)
    {
        if (pending.Count > 0)
        {
            return true;
        }

        if (!await this.cleanup.Reader.WaitToReadAsync(cancellationToken))
        {
            return false;
        }

        while (this.cleanup.Reader.TryRead(out var item))
        {
            pending.Add(item);
        }

        if (pending.Count == 0)
        {
            return true;
        }

        await Task.Delay(this.cleanupDebounce, cancellationToken);
        while (this.cleanup.Reader.TryRead(out var item))
        {
            pending.Add(item);
        }

        return true;
    }

    private async Task ProcessCleanupBatch(
        List<WorkQueueDurabilityCleanupItem> pending,
        CancellationToken cancellationToken)
    {
        if (this.activeStore is null || pending.Count == 0)
        {
            return;
        }

        var latestByWorker = new Dictionary<WorkerId, WorkQueueDurabilityCleanupItem>();
        foreach (var item in pending)
        {
            // Never upgrade an old callback to the new owner's lease, or turn
            // a lost lease into an unconditional cleanup. Check before coalescing.
            if (!this.TryGetCleanupLease(item.WorkerId, out var current) ||
                (current is not null && current != item.Lease))
            {
                continue;
            }
            if (item.Kind == WorkQueueDurabilityCleanupKind.DeleteFinal || !latestByWorker.ContainsKey(item.WorkerId))
            {
                // A legacy provider can release the lease on successful retention.
                // Only an independently tracked reservation or retained row permits unleased cleanup.
                latestByWorker[item.WorkerId] = current is null ? item with { Lease = null } : item;
            }
        }

        var delete = CreateCleanupRequests(latestByWorker, WorkQueueDurabilityCleanupKind.DeleteFinal);
        var retain = CreateFailureRequests(latestByWorker);

        await this.ProcessCleanupItems(
            delete,
            this.activeStore.DeleteFinal,
            item =>
            {
                this.RemoveLeaseIfCurrent(item.Lease);
                this.idempotencyReservations.TryRemove(item.WorkerId, out _);
                this.retainedFailures.TryRemove(item.WorkerId, out _);
                this.diagnostics.TrackCleanupCompleted(item.WorkerId);
            },
            cancellationToken);

        await this.ProcessFailureItems(
            retain,
            this.activeStore.RetainFailed,
            item =>
            {
                if (!this.activeStore.SupportsFailedWorkerRecovery)
                {
                    this.RemoveLeaseIfCurrent(item.Lease);
                }

                this.retainedFailures[item.WorkerId] = 0;
                this.diagnostics.TrackCleanupCompleted(item.WorkerId);
            },
            cancellationToken);

    }

    private static List<WorkQueueDurabilityCleanupRequest> CreateCleanupRequests(
        Dictionary<WorkerId, WorkQueueDurabilityCleanupItem> items,
        WorkQueueDurabilityCleanupKind kind)
    {
        var requests = new List<WorkQueueDurabilityCleanupRequest>();
        foreach (var item in items)
        {
            if (item.Value.Kind != kind)
            {
                continue;
            }

            requests.Add(new WorkQueueDurabilityCleanupRequest(item.Key, item.Value.Lease));
        }

        return requests;
    }

    private static List<WorkQueueDurabilityFailureRequest> CreateFailureRequests(
        Dictionary<WorkerId, WorkQueueDurabilityCleanupItem> items)
    {
        var requests = new List<WorkQueueDurabilityFailureRequest>();
        foreach (var item in items.Values)
        {
            if (item.Kind != WorkQueueDurabilityCleanupKind.RetainFailed ||
                item.FailedAt is not { } failedAt)
            {
                continue;
            }

            requests.Add(new WorkQueueDurabilityFailureRequest(
                item.WorkerId,
                item.Lease,
                failedAt,
                item.Messages ?? []));
        }

        return requests;
    }

    private async Task ProcessFailureItems(
        List<WorkQueueDurabilityFailureRequest> requests,
        Func<IReadOnlyList<WorkQueueDurabilityFailureRequest>, CancellationToken, Task> cleanupAction,
        Action<WorkQueueDurabilityFailureRequest> completed,
        CancellationToken cancellationToken)
    {
        while (requests.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await cleanupAction(requests, cancellationToken);
                foreach (var request in requests)
                {
                    completed(request);
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (WorkQueueDurabilityLeaseLostException exception)
            {
                this.HandleLostLeases(exception.Leases);
                var lostWorkerIds = exception.Leases.Select(lease => lease.WorkerId).ToHashSet();
                this.diagnostics.TrackCleanupCompleted(lostWorkerIds);

                foreach (var request in requests.Where(request => !lostWorkerIds.Contains(request.WorkerId)))
                {
                    completed(request);
                }

                return;
            }
        }
    }

    private async Task ProcessCleanupItems(
        List<WorkQueueDurabilityCleanupRequest> requests,
        Func<IReadOnlyList<WorkQueueDurabilityCleanupRequest>, CancellationToken, Task> cleanupAction,
        Action<WorkQueueDurabilityCleanupRequest> completed,
        CancellationToken cancellationToken)
    {
        while (requests.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await cleanupAction(requests, cancellationToken);
                foreach (var request in requests)
                {
                    completed(request);
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (WorkQueueDurabilityLeaseLostException exception)
            {
                this.HandleLostLeases(exception.Leases);
                var lostWorkerIds = exception.Leases.Select(lease => lease.WorkerId).ToHashSet();
                this.diagnostics.TrackCleanupCompleted(lostWorkerIds);

                foreach (var request in requests.Where(request => !lostWorkerIds.Contains(request.WorkerId)))
                {
                    completed(request);
                }

                return;
            }
        }
    }

    private async Task RunLeaseRenewal(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && isAcceptingWork())
        {
            try
            {
                await Task.Delay(this.leaseRenewalInterval, cancellationToken);
                var activeLeases = this.leases.Values.ToList();
                if (activeLeases.Count > 0 && this.activeStore is not null)
                {
                    await this.activeStore.RenewLeases(activeLeases, this.leaseDuration, cancellationToken);
                    this.RecordLeaseRenewalSuccess();
                }
                else
                {
                    this.RecordLeaseRenewalSuccess();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (WorkQueueDurabilityLeaseLostException exception)
            {
                this.HandleLostLeases(exception.Leases);
            }
            catch (Exception exception)
            {
                this.RecordLeaseRenewalFailure(exception);
                this.LogRetryingDurabilityFailure("lease renewal", exception, this.retryDelay);
                if (!await this.DelayUnlessStopping(this.retryDelay, cancellationToken))
                {
                    return;
                }
            }
        }
    }

    private async Task DrainReadyUntilEmpty(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            this.readerSignal.BeginClaim();
            if (!await this.DrainReadyOnce(cancellationToken))
            {
                return;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task RecoverFailedUntilEmpty(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (await this.RecoverFailedOnce(cancellationToken) == 0)
            {
                return;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task RetryStartupDrainUntilSucceeded(
        Func<CancellationToken, Task> drain,
        string operation,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await drain(cancellationToken);
                this.RecordReaderSuccess();
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (WorkPersistenceStoreUnavailableException)
            {
                throw;
            }
            catch (Exception exception)
            {
                this.RecordReaderFailure(exception);
                this.LogRetryingDurabilityFailure(operation, exception, this.retryDelay);
                if (!await this.DelayUnlessStopping(this.retryDelay, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<bool> DrainReadyOnce(CancellationToken cancellationToken)
    {
        if (this.activeStore is null)
        {
            return false;
        }

        var request = new WorkQueueDurabilityClaimRequest(
            workSystemName,
            this.ownerId,
            BatchSize: this.claimBatchSize,
            LeaseDuration: this.leaseDuration);

        var entries = new List<WorkQueueDurabilityEntry>();
        var claimStartedAt = this.recordClaimSamples ? DateTimeOffset.UtcNow : default;
        var claimStopwatch = Stopwatch.StartNew();
        await foreach (var entry in this.activeStore.ClaimReady(request, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(entry);
        }

        claimStopwatch.Stop();

        var acceptanceStopwatch = Stopwatch.StartNew();
        try
        {
            if (entries.Count > 0) await acceptPersistedEntries(entries, cancellationToken);
        }
        finally
        {
            acceptanceStopwatch.Stop();
            this.diagnostics.RecordClaim(
                entries.Count,
                claimStopwatch.Elapsed,
                acceptanceStopwatch.Elapsed,
                this.recordClaimSamples ? claimStartedAt : null,
                this.recordClaimSamples ? DateTimeOffset.UtcNow : null);
        }

        if (entries.Count == 0)
        {
            return false;
        }

        if (!entries[^1].ReadyQueueDrained)
        {
            return true;
        }

        this.readerSignal.Acknowledge(entries);
        return false;
    }

    private async Task<int> RecoverFailedOnce(CancellationToken cancellationToken)
    {
        if (this.activeStore is null ||
            !this.activeStore.SupportsFailedWorkerRecovery ||
            acceptPersistedFailedEntry is null)
        {
            return 0;
        }

        var request = new WorkQueueDurabilityClaimRequest(
            workSystemName,
            this.ownerId,
            BatchSize: this.claimBatchSize,
            LeaseDuration: this.leaseDuration);
        var entries = new List<WorkQueueDurabilityFailedEntry>();
        var claimStartedAt = this.recordClaimSamples ? DateTimeOffset.UtcNow : default;
        var claimStopwatch = Stopwatch.StartNew();
        await foreach (var entry in this.activeStore.ClaimFailed(request, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(entry);
        }

        claimStopwatch.Stop();
        var acceptanceStopwatch = Stopwatch.StartNew();
        try
        {
            foreach (var entry in entries)
            {
                await acceptPersistedFailedEntry(entry, cancellationToken);
            }
        }
        finally
        {
            acceptanceStopwatch.Stop();
            this.diagnostics.RecordClaim(
                entries.Count,
                claimStopwatch.Elapsed,
                acceptanceStopwatch.Elapsed,
                this.recordClaimSamples ? claimStartedAt : null,
                this.recordClaimSamples ? DateTimeOffset.UtcNow : null);
        }

        return entries.Count;
    }

    private void ConfigureFallbackPolling(IReadOnlyList<WorkDefinition> definitions)
    {
        var configuredInterval = definitions
            .Where(definition => definition.Configuration.Coordination.IsDurabilityEnabled)
            .Select(definition => definition.Configuration.Coordination.Durability.FallbackPollingInterval)
            .DefaultIfEmpty(this.defaultReaderPollInterval)
            .Min();

        Interlocked.Exchange(ref this.readerPollIntervalTicks, configuredInterval.Ticks);
    }

    private TimeSpan ReaderPollInterval
        => TimeSpan.FromTicks(Interlocked.Read(ref this.readerPollIntervalTicks));

    internal void HandleLostLeases(IReadOnlyList<WorkQueueDurabilityLease> lostLeases)
    {
        var removedCount = 0;
        foreach (var lostLease in lostLeases.Where(this.RemoveLeaseIfCurrent))
        {
            removedCount++;
            this.retainedFailures.TryRemove(lostLease.WorkerId, out _);
            this.diagnostics.TrackCleanupCompleted(lostLease.WorkerId);
            leaseLost(lostLease.WorkerId);
        }

    }

    private bool RemoveLeaseIfCurrent(WorkQueueDurabilityLease? lease)
    {
        if (lease is null)
        {
            return false;
        }

        return this.leases.TryGetValue(lease.WorkerId, out var current) &&
            current.LeaseId == lease.LeaseId &&
            ((ICollection<KeyValuePair<WorkerId, WorkQueueDurabilityLease>>)this.leases)
                .Remove(new KeyValuePair<WorkerId, WorkQueueDurabilityLease>(lease.WorkerId, current));
    }

    private async Task<bool> DelayUnlessStopping(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private void RecordReaderSuccess()
        => this.diagnostics.RecordReaderSuccess();

    private void RecordReaderFailure(Exception exception)
        => this.diagnostics.RecordReaderFailure(exception);

    private void RecordLeaseRenewalSuccess()
        => this.diagnostics.RecordLeaseRenewalSuccess();

    private void RecordLeaseRenewalFailure(Exception exception)
        => this.diagnostics.RecordLeaseRenewalFailure(exception);

    private void RecordCleanupSuccess()
        => this.diagnostics.RecordCleanupSuccess();

    private void RecordCleanupFailure(Exception exception)
        => this.diagnostics.RecordCleanupFailure(exception);

    private void LogInitializationStarting()
    {
        var systemName = string.IsNullOrWhiteSpace(workSystemName) ? "default" : workSystemName;
        this.effectiveLogger.LogInformation(
            "Workable is initializing the persistence store for system '{WorkSystemName}'.",
            systemName);
    }

    private void LogInitializationFailure(Exception exception)
    {
        var systemName = string.IsNullOrWhiteSpace(workSystemName) ? "default" : workSystemName;
        var detail = exception.Message;
        this.effectiveLogger.LogWarning(
            "Workable persistence store initialization failed for system '{WorkSystemName}': {PersistenceProblem}. Work definitions that require durable queueing, persistence-backed idempotency, or persistence-backed concurrency may reject queue requests while the store remains unreachable.",
            systemName,
            detail);
    }

    private void LogStartupDrainFailure(Exception exception)
    {
        var systemName = string.IsNullOrWhiteSpace(workSystemName) ? "default" : workSystemName;
        var detail = exception.Message;
        this.effectiveLogger.LogWarning(
            "Workable startup drain could not reach the persistence store for system '{WorkSystemName}': {PersistenceProblem}. Startup will continue and background durability processing will retry after the host starts.",
            systemName,
            detail);
    }

    private void LogRetryingDurabilityFailure(
        string operation,
        Exception exception,
        TimeSpan retryAfter)
    {
        var systemName = string.IsNullOrWhiteSpace(workSystemName) ? "default" : workSystemName;
        this.effectiveLogger.LogWarning(
            exception,
            "Workable {DurabilityOperation} failed for system '{WorkSystemName}'. Retrying in {RetryDelay}.",
            operation,
            systemName,
            retryAfter);
    }

    private string CreateStoreUnreachableMessage(Exception exception)
    {
        var systemName = string.IsNullOrWhiteSpace(workSystemName) ? "default" : workSystemName;
        var detail = exception.Message;
        return $"The persistence store for Workable system '{systemName}' is currently unreachable: {detail}";
    }

    private sealed record WorkQueueDurabilityCleanupItem(
        WorkerId WorkerId,
        WorkQueueDurabilityCleanupKind Kind,
        WorkQueueDurabilityLease? Lease = null,
        DateTimeOffset? FailedAt = null,
        IReadOnlyList<WorkMessage>? Messages = null,
        TaskCompletionSource? Flushed = null);

    private sealed class AcceptedWorkerWaiter
    {
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public TaskCompletionSource<WorkerRecord> Waiter { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Callers { get; set; }
    }

    private enum WorkQueueDurabilityCleanupKind
    {
        RetainFailed,
        DeleteFinal,
        Flush,
    }
}
