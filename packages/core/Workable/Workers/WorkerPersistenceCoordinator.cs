using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Workable;

internal enum WorkflowClaimStatus { Compatible, AlreadyCompleted, ParentCanceled, Incompatible }

internal delegate ValueTask<WorkflowClaimStatus> InspectWorkflowClaim(
    WorkflowProvenance child, WorkerId id, string workName, bool firstClaim, CancellationToken token,
    WorkflowRunPersistenceRecord? observed);

internal sealed record WorkflowReceiptPlan(Func<Task> Stage, Func<Task<WorkExecutionResult?>> ReadCommitted);

internal delegate WorkflowReceiptPlan PrepareWorkflowReceipt(
    WorkerRecord worker, IWorkflowChildCompletionTransaction transaction, CancellationToken cancellationToken);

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
    private readonly WorkApprovalHistoryOptions approvalHistory;
    private readonly string? systemName;
    private readonly ILogger? logger;
    private readonly Func<CancellationToken> getSystemExecutionToken;
    private readonly Lock sync = new();
    private bool claimsClosed;
    private readonly WorkSystemCatalog catalog;
    private readonly WorkSystemIdempotencyDiagnosticsTracker idempotencyDiagnostics;
    private readonly WorkIdempotencyCoordinator idempotency;
    private readonly WorkConcurrencyCoordinator concurrency;
    private readonly WorkQueueDurabilityCoordinator durability;
    private readonly WorkQueueAcceptanceCoordinator queueAcceptance;
    private readonly Action<WorkerRecord> acceptWorkerIntoMemory;
    private readonly Action<WorkerRecord> forgetAfterLeaseLoss;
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
        Action<WorkerRecord> forgetAfterLeaseLoss,
        ILogger? logger,
        WorkQueueDurabilityRuntimeOptions durabilityOptions)
    {
        ArgumentNullException.ThrowIfNull(durabilityOptions);

        this.lifecycle = persistenceStore as IWorkLifecycleStore;
        this.approvalHistory = durabilityOptions.ApprovalHistory;
        this.systemName = workSystemName;
        this.logger = logger;
        this.getSystemExecutionToken = getSystemExecutionToken;
        this.catalog = catalog;
        this.idempotencyDiagnostics = idempotencyDiagnostics;
        this.concurrency = concurrency;
        this.acceptWorkerIntoMemory = acceptWorkerIntoMemory;
        this.forgetAfterLeaseLoss = forgetAfterLeaseLoss;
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
            this.AcceptPersistedQueueEntries,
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
    {
        lock (this.sync)
        {
            // Stop discarded the workers. Renewing their old leases after a quick
            // restart would keep them unclaimable even on this same instance.
            if (this.claimsClosed) this.durability.ForgetClaims();
            this.claimsClosed = false;
        }
        return this.durability.InitializeAndDrain(definitions, cancellationToken);
    }

    // Serialize the shutdown boundary with publication of both ready and retained
    // claims. Never wait for a provider read while stopping the dispatcher.
    internal void CloseClaims()
    {
        lock (this.sync) this.claimsClosed = true;
    }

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

    internal PrepareWorkflowReceipt? PrepareReceipt { get; set; }

    internal InspectWorkflowClaim? InspectClaim { get; set; }

    private async ValueTask<WorkflowClaimStatus?> InspectRecovery(WorkflowProvenance? child, WorkQueueDurabilityLease lease,
        string name, CancellationToken token, WorkQueueDurabilityEntry? ready = null,
        IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>? observed = null)
    {
        if (child is null || this.InspectClaim is not { } inspect) return WorkflowClaimStatus.Compatible;
        var observation = observed?.GetValueOrDefault(lease.WorkerId);
        if (observed is not null && observation is not { IsCurrent: true })
        {
            await this.ReleaseUnusedReservation(ready, token);
            return null;
        }
        WorkflowClaimStatus status;
        try
        {
            status = await inspect(child, lease.WorkerId, name, ready?.IsFirstClaim == true, token, observation?.Run);
        }
        catch (Exception error) when (!token.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
        {
            this.logger?.LogWarning(error, "Could not read workflow for claimed worker {WorkerId}", lease.WorkerId.Value);
            await this.ReleaseUnusedReservation(ready, token);
            return null;
        }
        if (status is WorkflowClaimStatus.Compatible or WorkflowClaimStatus.ParentCanceled) return status;
        if (status == WorkflowClaimStatus.AlreadyCompleted)
        {
            // The previous owner disappeared before queue cleanup. Only the matching
            // child is settled. The new lease authorizes cleanup without execution.
            lock (this.sync)
            {
                token.ThrowIfCancellationRequested();
                if (this.claimsClosed) return null;
                this.durability.TrackLease(lease.WorkerId, lease);
                this.durability.DeleteFinal(lease.WorkerId);
            }
        }
        else
        {
            this.logger?.LogError(
                "Cannot recover worker {WorkerId} ({DefinitionName}) because workflow {Workflow} run {RunId} is incompatible with this host.",
                lease.WorkerId.Value, name, child.DefinitionName, child.RunId.Value);
            await this.ReleaseUnusedReservation(ready, token);
        }
        return null;
    }

    private async Task<WorkerPersistenceMaterializedWorker?> MaterializePersistedQueueEntry(
        WorkQueueDurabilityEntry entry, CancellationToken cancellationToken,
        IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>? observed, WorkflowExecutionChecks? checks)
    {
        var previous = this.getTrackedWorker(entry.Lease.WorkerId);
        if (previous is { CanReclaimAfterLeaseLoss: false } ||
            await this.InspectRecovery(entry.WorkflowProvenance, entry.Lease, entry.DefinitionName, cancellationToken, entry, observed) is not { } status)
        {
            return null;
        }

        if (!this.catalog.TryGetWork(entry.DefinitionName, out var registeredWork))
        {
            await this.ReleaseUnusedReservation(entry, cancellationToken);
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

        if (!await this.TryRecoverClaim(record, entry.Lease, status, cancellationToken, entry, checks)) return null;
        bool shouldScheduleStart;
        bool shouldDrainQueuedWorkers;
        lock (this.sync)
        {
            if (!this.AcceptClaim(record, previous, entry.Lease, cancellationToken, retained: false)) return null;

            shouldScheduleStart = record.State == WorkerState.Queued && record.ShouldStartAutomatically();
            shouldDrainQueuedWorkers = record.Configuration.Coordination.IsConcurrencyEnabled && shouldScheduleStart;
            if (record.Configuration.Coordination.IsConcurrencyEnabled && shouldScheduleStart)
            {
                var reservation = this.concurrency.QueueExistingWorkerForStart(record);
                shouldScheduleStart = reservation == WorkConcurrencyReservationStatus.Reserved;
            }
        }

        return new WorkerPersistenceMaterializedWorker(
            record,
            shouldScheduleStart,
            shouldDrainQueuedWorkers);
    }

    private async Task<bool> TryRecoverClaim(WorkerRecord record, WorkQueueDurabilityLease lease, WorkflowClaimStatus status,
        CancellationToken token, WorkQueueDurabilityEntry? ready = null, WorkflowExecutionChecks? checks = null)
    {
        try
        {
            await record.Recover(this.lifecycle, lease, token, ready?.Recovery, this.getSystemExecutionToken(),
                status == WorkflowClaimStatus.ParentCanceled ? this.approvalHistory : null);
            if (record.WorkflowProvenance is { } child && this.InspectClaim is { } inspect)
            {
                record.CheckWorkflowExecution = ct => this.CheckExecution(record, child, inspect, lease, checks, ct);
            }
            return true;
        }
        catch (Exception error) when (status == WorkflowClaimStatus.ParentCanceled &&
            !token.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
        {
            // Never expose a partial withdrawal. A new claim will read the
            // committed decision or retry it alongside the original request.
            this.logger?.LogWarning(error, "Could not settle canceled workflow child {WorkerId}", record.Id);
            await this.ReleaseUnusedReservation(ready, token);
            return false;
        }
        catch (WorkerRecoveryIncompatibleException error)
        {
            // Do not track or renew this lease. Preserve the checkpoint and disposition
            // so a compatible registration can recover the row after normal expiry.
            this.logger?.LogError(error,
                "Cannot recover worker {WorkerId} ({DefinitionName}) on this host. Leaving the row for a compatible host. {Reason}",
                record.Id.Value, record.Work.Definition.Name, error.Message);
            await this.ReleaseUnusedReservation(ready, token);
            return false;
        }
    }

    private async Task CheckExecution(WorkerRecord worker, WorkflowProvenance child, InspectWorkflowClaim inspect,
        WorkQueueDurabilityLease lease, WorkflowExecutionChecks? checks, CancellationToken token)
    {
        try
        {
            WorkflowClaimObservation? current = null;
            if (this.lifecycle is IWorkflowClaimStore store)
            {
                var claim = new WorkflowChildClaim(child.RunId, lease);
                current = checks is null
                    ? (await store.ReadWorkflowClaims(this.systemName!, [claim], token)).GetValueOrDefault(worker.Id)
                    : await checks.Read(claim, token);
            }

            var status = current is null && this.lifecycle is IWorkflowClaimStore
                ? WorkflowClaimStatus.Incompatible
                : await inspect(child, worker.Id, worker.Work.Definition.Name, false, token, current?.Run);
            if (status is WorkflowClaimStatus.Compatible or WorkflowClaimStatus.ParentCanceled &&
                current is not { IsCurrent: false })
            {
                if (current is null && this.lifecycle is not null) await this.lifecycle.Load(lease, token);
                if (status == WorkflowClaimStatus.ParentCanceled)
                    throw new WorkflowPersistenceConflictException(child.RunId) { CanceledChild = worker.Id };
                return;
            }
        }
        catch (WorkQueueDurabilityLeaseLostException) { throw; }
        catch (WorkflowPersistenceConflictException conflict) when (conflict.CanceledChild == worker.Id) { throw; }
        catch (Exception error) when (!token.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
        {
            this.logger?.LogWarning(error, "Could not confirm workflow execution for {WorkerId}", worker.Id.Value);
        }

        // Retire the local claim without recording an executor failure or deleting the row.
        if (worker.Configuration.Coordination.IsPersistentConcurrencyEnabled)
            await this.ReturnReservation(lease, token);
        throw new WorkQueueDurabilityLeaseLostException(lease);
    }

    private Task ReleaseUnusedReservation(WorkQueueDurabilityEntry? ready, CancellationToken token)
    {
        if (ready is null || !ready.Configuration.Coordination.IsPersistentConcurrencyEnabled)
            return Task.CompletedTask;

        return this.ReturnReservation(ready.Lease, token);
    }

    private async Task ReturnReservation(WorkQueueDurabilityLease lease, CancellationToken token)
    {
        if (this.lifecycle is not IUnusedWorkReservationStore reservations) return;

        try
        {
            await reservations.ReleaseUnusedReservation(lease, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
        {
            // The original lease still bounds the reservation. Finish the rest of this claim batch.
            this.logger?.LogWarning(error,
                "Could not release unused capacity for worker {WorkerId}. The reservation expires with the lease.",
                lease.WorkerId.Value);
        }
    }

    // The same host may win a fresh lease. Keep the interrupted record visible
    // until recovery succeeds, then replace only the exact record we observed.
    private bool AcceptClaim(WorkerRecord record, WorkerRecord? previous, WorkQueueDurabilityLease lease,
        CancellationToken token, bool retained)
    {
        // A reader from a previous lifetime can return even after restart.
        token.ThrowIfCancellationRequested();
        if (this.claimsClosed) return false;
        if (!ReferenceEquals(this.getTrackedWorker(record.Id), previous)) return false;
        if (previous is not null)
        {
            record.AdvancePast(previous);
            this.forgetAfterLeaseLoss(previous);
        }
        this.durability.TrackLease(record.Id, lease);
        if (record.State == WorkerState.Failed)
        {
            // A stopped recurrence can leave a ready row between the lifecycle
            // commit and cleanup. Register retention before Start can reserve a slot.
            if (retained) this.durability.TrackRetainedFailure(record.Id);
            else this.SynchronizeWorkerState(record);
        }
        this.acceptWorkerIntoMemory(record);
        return true;
    }

    internal async Task CheckWorkflowCancellations(InspectWorkflowClaim inspect,
        Func<WorkerRecord, CancellationToken, Task> cancel, CancellationToken token)
    {
        foreach (var batch in this.LeasedChildren().Chunk(256))
        {
            IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>? observations = null;
            if (this.lifecycle is IWorkflowClaimStore store && this.systemName is not null)
            {
                try
                {
                    observations = await store.ReadWorkflowClaims(this.systemName,
                        [.. batch.Select(w => new WorkflowChildClaim(w.WorkflowProvenance!.RunId, w.LifecycleLease!))], token);
                }
                catch (Exception error) when (!token.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
                {
                    this.logger?.LogWarning(error, "Unable to check workflow cancellations for {System}", this.systemName);
                    continue;
                }
            }

            foreach (var worker in batch)
            {
                try
                {
                    var observation = observations?.GetValueOrDefault(worker.Id);
                    if (observations is not null && observation is not { IsCurrent: true }) continue;
                    if (await inspect(worker.WorkflowProvenance!, worker.Id, worker.Work.Definition.Name,
                        false, token, observation?.Run) != WorkflowClaimStatus.ParentCanceled) continue;
                    if (!ReferenceEquals(this.getTrackedWorker(worker.Id), worker)) continue;
                    await cancel(worker, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
                {
                    this.logger?.LogWarning(error, "Unable to settle canceled workflow child {WorkerId}", worker.Id);
                }
            }
        }
    }

    private IEnumerable<WorkerRecord> LeasedChildren()
    {
        foreach (var lease in this.durability.ActiveLeases)
        {
            var worker = this.getTrackedWorker(lease.WorkerId);
            if (worker is { WorkflowProvenance: not null, IsFinal: false } &&
                (this.lifecycle is null || worker.LifecycleLease == lease))
                yield return worker;
        }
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
            worker.FailureRetention = this.durability.RetainFailed(worker.Id, worker.StateChangedAt, worker.Messages);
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

        if (worker.WorkflowProvenance is not null)
        {
            if (transaction is not IWorkflowChildCompletionTransaction completion || this.PrepareReceipt is null)
            {
                throw new NotSupportedException(
                    "CompleteDurably for a workflow child requires IWorkflowChildCompletionTransaction and transactional receipt support.");
            }

            return this.CompleteWorkflowChild(worker, completion, this.PrepareReceipt(worker, completion, cancellationToken), cancellationToken);
        }

        return this.durability.CompleteDurably(worker.Id, transaction, cancellationToken);
    }

    private async Task CompleteWorkflowChild(WorkerRecord worker, IWorkflowChildCompletionTransaction transaction,
        WorkflowReceiptPlan plan, CancellationToken cancellationToken)
    {
        worker.BeginWorkflowCompletion();
        try
        {
            var lease = await this.durability.CompleteDurably(worker.Id, transaction, cancellationToken, plan.Stage);
            var read = plan.ReadCommitted;
            worker.ResolveWorkflowCompletion = () => this.durability.ResolveWorkflowCompletion(lease!, read);
        }
        catch
        {
            worker.AbandonWorkflowCompletion();
            throw;
        }
    }

    public IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkSubjectId subjectId)
        => this.idempotency.GetSubjectWorkers(subjectId);

    public IReadOnlyList<WorkerSnapshot> GetSubjectWorkers(WorkDefinitionId definitionId, WorkSubjectId subjectId)
        => this.idempotency.GetSubjectWorkers(definitionId, subjectId);

    private async Task AcceptPersistedQueueEntries(IReadOnlyList<WorkQueueDurabilityEntry> entries, CancellationToken token)
    {
        IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>? observed = null;
        WorkflowExecutionChecks? checks = null;
        if (entries.Count > 1 && this.lifecycle is IWorkflowClaimStore store && this.systemName is not null)
        {
            var claims = entries.Where(e => e.WorkflowProvenance is not null)
                .Select(e => new WorkflowChildClaim(e.WorkflowProvenance!.RunId, e.Lease)).ToArray();
            if (claims.Length > 1)
            {
                try
                {
                    observed = await store.ReadWorkflowClaims(this.systemName, claims, token);
                    checks = new WorkflowExecutionChecks(store, this.systemName, this.getSystemExecutionToken());
                }
                catch (Exception error) when (!token.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
                {
                    // Do not abandon unrelated entries in the same leased batch.
                    this.logger?.LogWarning(error, "Cannot validate the workflow claims for {System}", this.systemName);
                    observed = new Dictionary<WorkerId, WorkflowClaimObservation>();
                }
            }
        }

        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var materialized = await this.MaterializePersistedQueueEntry(entry, token, observed, checks);
            if (materialized is not null) await this.persistedWorkerMaterialized(materialized, token);
        }
    }

    private async Task AcceptPersistedFailedEntry(
        WorkQueueDurabilityFailedEntry entry,
        CancellationToken cancellationToken)
    {
        var previous = this.getTrackedWorker(entry.Lease.WorkerId);
        if (previous is { CanReclaimAfterLeaseLoss: false } ||
            await this.InspectRecovery(entry.WorkflowProvenance, entry.Lease, entry.DefinitionName, cancellationToken) is not { } status ||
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

        if (!await this.TryRecoverClaim(record, entry.Lease, status, cancellationToken)) return;
        lock (this.sync)
        {
            if (!this.AcceptClaim(record, previous, entry.Lease, cancellationToken, retained: true)) return;
        }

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
