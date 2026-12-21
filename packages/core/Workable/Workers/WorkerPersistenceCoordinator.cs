using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Workable;

internal interface IWorkerPersistenceCoordinator
{
    Task InitializeAndDrain(IReadOnlyList<WorkDefinition> definitions, CancellationToken cancellationToken);

    void StartBackgroundTasks();

    Task StopBackgroundTasks(CancellationToken cancellationToken);

    void NotifyDurableWorkAvailable();

    Task<WorkerPersistenceQueueAcceptance> AcceptQueuedWorker(
        WorkerId workerId,
        RegisteredWork registeredWork,
        WorkInput? input,
        RegisteredWorkRuntimePlan runtimePlan,
        WorkRequestContext requestContext,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        WorkflowProvenance? workflowProvenance = null);

    void SignalAccepted(WorkerRecord worker);

    void SynchronizeWorkerState(WorkerRecord worker);

    Task CompleteDurably(
        WorkerRecord worker,
        IWorkQueueDurabilityTransaction transaction,
        CancellationToken cancellationToken);

    IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkSubjectId subjectId);

    IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkDefinitionId definitionId, WorkSubjectId subjectId);
}

internal sealed class WorkerPersistenceCoordinator : IWorkerPersistenceCoordinator
{
    private readonly IWorkLifecycleStore? lifecycle;
    private readonly Func<CancellationToken> getSystemExecutionToken;
    private readonly Lock sync = new();
    private readonly WorkSystemCatalog catalog;
    private readonly ConcurrentDictionary<WorkerId, WorkerRecord> workers;
    private readonly WorkSystemIdempotencyDiagnosticsTracker idempotencyDiagnostics;
    private readonly WorkIdempotencyCoordinator idempotency;
    private readonly WorkConcurrencyCoordinator concurrency;
    private readonly WorkQueueDurabilityCoordinator durability;
    private readonly WorkQueueAcceptanceCoordinator queueAcceptance;
    private readonly Action<WorkerRecord> acceptWorkerIntoMemory;
    private readonly Func<WorkerId, WorkerRecord?> getTrackedWorker;
    private readonly Func<WorkerPersistenceMaterializedWorker, CancellationToken, Task> persistedWorkerMaterialized;

    public WorkerPersistenceCoordinator(
        WorkSystemCatalog catalog,
        ConcurrentDictionary<WorkerId, WorkerRecord> workers,
        WorkerIndex index,
        WorkConcurrencyCoordinator concurrency,
        WorkSystemId workSystemId,
        string? workSystemName,
        IWorkPersistenceStore? persistenceStore,
        WorkSystemIdempotencyDiagnosticsTracker idempotencyDiagnostics,
        Func<bool> isAcceptingWork,
        Func<CancellationToken> getSystemExecutionToken,
        Action<WorkerRecord> acceptWorkerIntoMemory,
        Func<WorkerId, WorkerRecord?> getTrackedWorker,
        Func<WorkerPersistenceMaterializedWorker, CancellationToken, Task> persistedWorkerMaterialized,
        Action<WorkerRecord, WorkInterruptionReason> interruptWorker,
        ILogger? logger,
        WorkQueueDurabilityRuntimeOptions durabilityOptions)
    {
        ArgumentNullException.ThrowIfNull(durabilityOptions);

        this.lifecycle = persistenceStore as IWorkLifecycleStore;
        this.getSystemExecutionToken = getSystemExecutionToken;
        this.catalog = catalog;
        this.workers = workers;
        this.idempotencyDiagnostics = idempotencyDiagnostics;
        this.concurrency = concurrency;
        this.acceptWorkerIntoMemory = acceptWorkerIntoMemory;
        this.getTrackedWorker = getTrackedWorker;
        this.persistedWorkerMaterialized = persistedWorkerMaterialized;
        this.idempotency = new WorkIdempotencyCoordinator(index, workers, idempotencyDiagnostics);
        this.durability = new WorkQueueDurabilityCoordinator(
            persistenceStore,
            workSystemId,
            workSystemName,
            idempotencyDiagnostics,
            isAcceptingWork,
            getSystemExecutionToken,
            this.AcceptPersistedQueueEntry,
            workerId =>
            {
                if (getTrackedWorker(workerId) is { } worker)
                {
                    interruptWorker(worker, WorkInterruptionReason.LeaseLost);
                }
            },
            logger,
            batchSize: durabilityOptions.ClaimBatchSize,
            recentClaimSampleCapacity: durabilityOptions.RecentClaimSampleCapacity,
            acceptPersistedFailedEntry: this.AcceptPersistedFailedEntry);
        this.queueAcceptance = new WorkQueueAcceptanceCoordinator(
            this.idempotency,
            concurrency,
            this.durability);
    }

    public Task InitializeAndDrain(IReadOnlyList<WorkDefinition> definitions, CancellationToken cancellationToken)
        => this.durability.InitializeAndDrain(definitions, cancellationToken);

    public void StartBackgroundTasks()
        => this.durability.StartBackgroundTasks();

    public Task StopBackgroundTasks(CancellationToken cancellationToken)
        => this.durability.StopBackgroundTasks(cancellationToken);

    public void NotifyDurableWorkAvailable()
        => this.durability.SignalReader();

    public IWorkerHandle CreateHandle(
        WorkQueueOutcome outcome,
        Func<WorkerId, WorkerRecord?> getExisting)
        => this.durability.CreateHandle(outcome, getExisting);

    internal WorkSystemDurabilityDiagnostics DurabilityDiagnostics => this.durability.Diagnostics;

    internal long DurableReaderSignals => this.durability.ReaderSignals;

    internal WorkSystemIdempotencyDiagnostics IdempotencyDiagnostics
        => this.idempotencyDiagnostics.Diagnostics();

    public async Task<WorkerPersistenceQueueAcceptance> AcceptQueuedWorker(
        WorkerId workerId,
        RegisteredWork registeredWork,
        WorkInput? input,
        RegisteredWorkRuntimePlan runtimePlan,
        WorkRequestContext requestContext,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        WorkflowProvenance? workflowProvenance = null)
    {
        PreparedWorkQueueAcceptance acceptance;
        var acceptedIntoMemory = false;

        lock (this.sync)
        {
            acceptance = this.queueAcceptance.Prepare(
                workerId,
                registeredWork,
                input,
                runtimePlan,
                requestContext,
                now,
                workflowProvenance);
            if (acceptance.Outcome.IsAccepted &&
                acceptance.PersistenceRequest is null &&
                acceptance.IdempotencyRequest is null &&
                acceptance.Worker is { } localWorker)
            {
                this.acceptWorkerIntoMemory(localWorker);
                acceptedIntoMemory = true;
            }
        }

        if (!acceptance.Outcome.IsAccepted)
        {
            return WorkerPersistenceQueueAcceptance.Rejected(acceptance.Outcome);
        }

        if (acceptance.PersistenceRequest is { } persistenceRequest)
        {
            var persisted = await this.durability.Enqueue(persistenceRequest, cancellationToken);
            if (persisted.IsAccepted && persistenceRequest.Transaction is null)
            {
                this.durability.SignalReader(persistenceRequest.WorkerId);
            }

            return persisted.IsAccepted
                ? WorkerPersistenceQueueAcceptance.Durable(
                    persisted,
                    this.durability.CreateHandle(persisted, this.getTrackedWorker))
                : WorkerPersistenceQueueAcceptance.Rejected(persisted);
        }

        var record = acceptance.Worker ?? throw new InvalidOperationException("Accepted in-memory queue operation did not include a worker.");
        if (acceptance.IdempotencyRequest is { } idempotencyRequest)
        {
            var reserved = await this.durability.ReserveIdempotency(idempotencyRequest, cancellationToken);
            if (!reserved.IsAccepted)
            {
                this.concurrency.Forget(record);
                return WorkerPersistenceQueueAcceptance.Rejected(reserved);
            }
        }

        if (!acceptedIntoMemory)
        {
            lock (this.sync)
            {
                this.acceptWorkerIntoMemory(record);
            }
        }

        return WorkerPersistenceQueueAcceptance.InMemory(
            acceptance.Outcome,
            record,
            acceptance.ShouldScheduleStart,
            acceptance.ShouldDrainQueuedWorkers);
    }

    private async Task<WorkerPersistenceMaterializedWorker?> MaterializePersistedQueueEntry(
        WorkQueueDurabilityEntry entry,
        CancellationToken cancellationToken)
    {
        if (this.workers.ContainsKey(entry.Lease.WorkerId))
        {
            return null;
        }

        if (!this.catalog.TryGetWork(entry.DefinitionName, out var registeredWork))
        {
            return null;
        }

        var record = new WorkerRecord(
            entry.Lease.WorkerId,
            registeredWork,
            entry.Input,
            entry.Options,
            entry.Configuration,
            entry.RequestContext,
            WorkerState.Queued,
            isStartDeferred: false,
            messages: [],
            createdAt: entry.CreatedAt,
            updatedAt: entry.CreatedAt,
            workflowProvenance: entry.WorkflowProvenance);

        await record.Recover(this.lifecycle, entry.Lease, cancellationToken, entry.Recovery, this.getSystemExecutionToken());
        bool shouldScheduleStart;
        bool shouldDrainQueuedWorkers;
        lock (this.sync)
        {
            if (this.workers.ContainsKey(entry.Lease.WorkerId))
            {
                return null;
            }

            this.acceptWorkerIntoMemory(record);

            shouldScheduleStart = record.State == WorkerState.Queued &&
                (record.Configuration.Start.Policy != WorkStartPolicy.DoNotStart || record.Recovery.State == WorkerState.Running);
            shouldDrainQueuedWorkers = record.Configuration.Coordination.IsConcurrencyEnabled && shouldScheduleStart;
            if (record.Configuration.Coordination.IsConcurrencyEnabled && shouldScheduleStart)
            {
                var reservation = this.concurrency.QueueExistingWorkerForStart(record);
                shouldScheduleStart = reservation == WorkConcurrencyReservationStatus.Reserved;
            }
        }

        this.durability.TrackLease(record.Id, entry.Lease);

        return new WorkerPersistenceMaterializedWorker(
            record,
            shouldScheduleStart,
            shouldDrainQueuedWorkers);
    }

    public bool HasLease(WorkerId workerId) => this.durability.HasLease(workerId);

    public void HandleLostLeases(WorkQueueDurabilityLeaseLostException error)
        => this.durability.HandleLostLeases(error.Leases);

    public void SignalAccepted(WorkerRecord worker)
        => this.durability.SignalAccepted(worker);

    public void SynchronizeWorkerState(WorkerRecord worker)
    {
        if (worker.State is WorkerState.Completed or WorkerState.Canceled)
        {
            this.durability.DeleteFinal(worker.Id);
            return;
        }

        if (worker.State is WorkerState.Failed)
        {
            this.durability.RetainFailed(worker.Id, worker.StateChangedAt, worker.Messages);
        }
    }

    public Task CompleteDurably(
        WorkerRecord worker,
        IWorkQueueDurabilityTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (!worker.Configuration.Coordination.Durability.CompleteDurably)
        {
            throw new InvalidOperationException(
                "Durable completion is not enabled for this worker. Configure the work with CompleteDurably before calling IWorkExecutionContext.CompleteDurably.");
        }

        return this.durability.CompleteDurably(worker.Id, transaction, cancellationToken);
    }

    public IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkSubjectId subjectId)
        => this.idempotency.GetSubjectWorkers(subjectId);

    public IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkDefinitionId definitionId, WorkSubjectId subjectId)
        => this.idempotency.GetSubjectWorkers(definitionId, subjectId);

    private async Task AcceptPersistedQueueEntry(
        WorkQueueDurabilityEntry entry,
        CancellationToken cancellationToken)
    {
        var materialized = await this.MaterializePersistedQueueEntry(entry, cancellationToken);
        if (materialized is not null)
        {
            await this.persistedWorkerMaterialized(materialized, cancellationToken);
        }
    }

    private async Task AcceptPersistedFailedEntry(
        WorkQueueDurabilityFailedEntry entry,
        CancellationToken cancellationToken)
    {
        if (this.workers.ContainsKey(entry.Lease.WorkerId) ||
            !this.catalog.TryGetWork(entry.DefinitionName, out var registeredWork))
        {
            return;
        }

        var record = new WorkerRecord(
            entry.Lease.WorkerId,
            registeredWork,
            entry.Input,
            entry.Options,
            entry.Configuration,
            entry.RequestContext,
            WorkerState.Failed,
            isStartDeferred: false,
            entry.Messages,
            entry.CreatedAt,
            entry.FailedAt,
            entry.WorkflowProvenance);

        await record.Recover(this.lifecycle, entry.Lease, cancellationToken, systemLifetime: this.getSystemExecutionToken());
        lock (this.sync)
        {
            if (this.workers.ContainsKey(entry.Lease.WorkerId))
            {
                return;
            }

            this.acceptWorkerIntoMemory(record);
        }

        this.durability.TrackLease(record.Id, entry.Lease);
        this.durability.TrackRetainedFailure(record.Id);
        await this.persistedWorkerMaterialized(
            new WorkerPersistenceMaterializedWorker(
                record,
                ShouldScheduleStart: false,
                ShouldDrainQueuedWorkers: false),
            cancellationToken);
    }
}

internal sealed record WorkerPersistenceQueueAcceptance(
    WorkQueueOutcome Outcome,
    WorkerRecord? Worker,
    IWorkerHandle? Handle,
    bool ShouldScheduleStart,
    bool ShouldDrainQueuedWorkers)
{
    public static WorkerPersistenceQueueAcceptance Rejected(WorkQueueOutcome outcome)
        => new(outcome, Worker: null, Handle: null, ShouldScheduleStart: false, ShouldDrainQueuedWorkers: false);

    public static WorkerPersistenceQueueAcceptance Durable(WorkQueueOutcome outcome, IWorkerHandle handle)
        => new(outcome, Worker: null, handle, ShouldScheduleStart: false, ShouldDrainQueuedWorkers: false);

    public static WorkerPersistenceQueueAcceptance InMemory(
        WorkQueueOutcome outcome,
        WorkerRecord worker,
        bool shouldScheduleStart,
        bool shouldDrainQueuedWorkers)
        => new(outcome, worker, Handle: null, shouldScheduleStart, shouldDrainQueuedWorkers);
}

internal sealed record WorkerPersistenceMaterializedWorker(
    WorkerRecord Worker,
    bool ShouldScheduleStart,
    bool ShouldDrainQueuedWorkers);
