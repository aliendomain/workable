using System.Collections.Concurrent;

namespace Workable;

/// <summary>
/// Persists durable queue state and idempotency reservations for a system.
/// </summary>
public interface IWorkPersistenceStore
{
    /// <summary>
    /// Gets whether the provider keeps failed durable entries leased and can restore them after restart.
    /// </summary>
    bool SupportsFailedWorkerRecovery => false;

    /// <summary>
    /// Initializes the persistence store for a system and its registered definitions.
    /// </summary>
    /// <param name="context">The system and definition context to initialize.</param>
    /// <param name="cancellationToken">A token that cancels the initialization operation.</param>
    Task Initialize(WorkQueueDurabilityInitializationContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists a worker for later durable execution.
    /// </summary>
    /// <param name="request">The durable enqueue request.</param>
    /// <param name="cancellationToken">A token that cancels the enqueue operation.</param>
    Task Enqueue(WorkQueueDurabilityEnqueueRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists an idempotency reservation for a worker.
    /// </summary>
    /// <param name="request">The idempotency reservation request.</param>
    /// <param name="cancellationToken">A token that cancels the persistence operation.</param>
    Task ReserveIdempotency(WorkIdempotencyPersistenceRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims a batch of ready durable queue entries for an owner.
    /// </summary>
    /// <param name="request">The claim request describing ownership and batch limits.</param>
    /// <param name="cancellationToken">A token that cancels the claim operation.</param>
    /// <returns>The durable queue entries whose leases were successfully claimed.</returns>
    IAsyncEnumerable<WorkQueueDurabilityEntry> ClaimReady(
        WorkQueueDurabilityClaimRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims retained failed durable entries for control-plane recovery without making them executable.
    /// </summary>
    /// <param name="request">The claim request describing ownership and batch limits.</param>
    /// <param name="cancellationToken">A token that cancels the claim operation.</param>
    /// <returns>The retained failed entries whose leases were successfully claimed.</returns>
    IAsyncEnumerable<WorkQueueDurabilityFailedEntry> ClaimFailed(
        WorkQueueDurabilityClaimRequest request,
        CancellationToken cancellationToken = default)
        => EmptyFailedEntries();

    /// <summary>
    /// Renews ownership leases for previously claimed durable queue entries.
    /// </summary>
    /// <param name="leases">The claimed leases to renew.</param>
    /// <param name="leaseDuration">The new lease duration to apply.</param>
    /// <param name="cancellationToken">A token that cancels the renewal operation.</param>
    Task RenewLeases(
        IReadOnlyList<WorkQueueDurabilityLease> leases,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retains durable queue records for failed workers according to store policy.
    /// </summary>
    /// <param name="workers">The workers whose durable entries should be retained as failed.</param>
    /// <param name="cancellationToken">A token that cancels the retention operation.</param>
    Task RetainFailed(IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retains durable queue records and the state required to restore failed workers after restart.
    /// </summary>
    /// <remarks>
    /// The default implementation preserves compatibility with providers that retain only worker identity.
    /// </remarks>
    /// <param name="workers">The failed workers and failure state to retain.</param>
    /// <param name="cancellationToken">A token that cancels the retention operation.</param>
    Task RetainFailed(
        IReadOnlyList<WorkQueueDurabilityFailureRequest> workers,
        CancellationToken cancellationToken = default)
        => this.RetainFailed(
            workers.Select(static worker => new WorkQueueDurabilityCleanupRequest(worker.WorkerId, worker.Lease)).ToArray(),
            cancellationToken);

    /// <summary>
    /// Deletes durable queue records for final workers.
    /// </summary>
    /// <param name="workers">The workers whose durable entries should be deleted.</param>
    /// <param name="cancellationToken">A token that cancels the delete operation.</param>
    Task DeleteFinal(IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes durable queue records for final workers within an existing durability transaction.
    /// </summary>
    /// <param name="workers">The workers whose durable entries should be deleted.</param>
    /// <param name="transaction">The durability transaction to participate in.</param>
    /// <param name="cancellationToken">A token that cancels the delete operation.</param>
    Task DeleteFinal(
        IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
        IWorkQueueDurabilityTransaction transaction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Determines whether a durable worker entry still exists in the persistence store.
    /// </summary>
    /// <param name="workerId">The worker identifier to check.</param>
    /// <param name="cancellationToken">A token that cancels the existence check.</param>
    /// <returns>A task that returns <see langword="true"/> when the durable worker entry still exists.</returns>
    Task<bool> DurableWorkerExists(
        WorkerId workerId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    /// <summary>
    /// Returns the durable worker entries that still exist from a supplied worker-id set.
    /// </summary>
    /// <remarks>
    /// Persistence providers should override this method with one batched lookup. The default implementation preserves
    /// compatibility for existing providers by delegating to <see cref="DurableWorkerExists"/>.
    /// </remarks>
    /// <param name="workerIds">The worker ids to check.</param>
    /// <param name="cancellationToken">A token that cancels the lookup.</param>
    /// <returns>The subset of supplied worker ids whose durable entries still exist.</returns>
    async Task<IReadOnlySet<WorkerId>> DurableWorkersExist(
        IReadOnlyCollection<WorkerId> workerIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workerIds);

        const int maximumConcurrency = 16;
        var existing = new ConcurrentDictionary<WorkerId, byte>();
        await Parallel.ForEachAsync(
            workerIds.Distinct(),
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = maximumConcurrency,
            },
            async (workerId, itemCancellationToken) =>
            {
                if (await this.DurableWorkerExists(workerId, itemCancellationToken))
                {
                    existing.TryAdd(workerId, 0);
                }
            });

        return existing.Keys.ToHashSet();
    }

    /// <summary>
    /// Initializes workflow persistence support for a system and its registered workflow definitions.
    /// </summary>
    /// <param name="context">The system and workflow definition context to initialize.</param>
    /// <param name="cancellationToken">A token that cancels the initialization operation.</param>
    Task InitializeWorkflows(
        WorkflowPersistenceInitializationContext context,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// Begins a workflow persistence transaction for one system.
    /// </summary>
    /// <param name="request">The transaction request describing the target system.</param>
    /// <param name="cancellationToken">A token that cancels the begin operation.</param>
    /// <returns>The workflow persistence transaction.</returns>
    Task<IWorkflowPersistenceTransaction> BeginWorkflowTransaction(
        WorkflowPersistenceTransactionRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromException<IWorkflowPersistenceTransaction>(
            new InvalidOperationException("This persistence store does not support workflow persistence transactions."));

    /// <summary>
    /// Reads durable workflow runs for startup or receipt reconciliation.
    /// </summary>
    /// <param name="request">The read request describing the target system.</param>
    /// <param name="cancellationToken">A token that cancels the read operation.</param>
    /// <returns>The durable workflow runs that should be materialized.</returns>
    IAsyncEnumerable<WorkflowRunPersistenceRecord> ListWorkflowRuns(
        WorkflowPersistenceReadRequest request,
        CancellationToken cancellationToken = default)
        => EmptyWorkflowRuns();

    /// <summary>
    /// Persists the latest snapshot for one workflow run.
    /// </summary>
    /// <param name="run">The workflow run snapshot to persist.</param>
    /// <param name="cancellationToken">A token that cancels the write operation.</param>
    Task UpsertWorkflowRun(
        WorkflowRunPersistenceRecord run,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// Persists the latest snapshot for one workflow run inside an existing workflow persistence transaction.
    /// </summary>
    /// <param name="run">The workflow run snapshot to persist.</param>
    /// <param name="transaction">The workflow persistence transaction to participate in.</param>
    /// <param name="cancellationToken">A token that cancels the write operation.</param>
    Task UpsertWorkflowRun(
        WorkflowRunPersistenceRecord run,
        IWorkflowPersistenceTransaction transaction,
        CancellationToken cancellationToken = default)
        => this.UpsertWorkflowRun(run, cancellationToken);

    /// <summary>
    /// Deletes a durable workflow run after it has reached a final state.
    /// </summary>
    /// <param name="request">The delete request for the run.</param>
    /// <param name="cancellationToken">A token that cancels the delete operation.</param>
    Task DeleteWorkflowRun(
        WorkflowPersistenceDeleteRequest request,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// Deletes a durable workflow run inside an existing workflow persistence transaction.
    /// </summary>
    /// <param name="request">The delete request for the run.</param>
    /// <param name="transaction">The workflow persistence transaction to participate in.</param>
    /// <param name="cancellationToken">A token that cancels the delete operation.</param>
    Task DeleteWorkflowRun(
        WorkflowPersistenceDeleteRequest request,
        IWorkflowPersistenceTransaction transaction,
        CancellationToken cancellationToken = default)
        => this.DeleteWorkflowRun(request, cancellationToken);

    private static async IAsyncEnumerable<WorkflowRunPersistenceRecord> EmptyWorkflowRuns()
    {
        await Task.CompletedTask;
        yield break;
    }

    private static async IAsyncEnumerable<WorkQueueDurabilityFailedEntry> EmptyFailedEntries()
    {
        await Task.CompletedTask;
        yield break;
    }
}

/// <summary>
/// Provides system and definition context for persistence-store initialization.
/// </summary>
/// <param name="WorkSystemId">The identifier of the system being initialized.</param>
/// <param name="WorkSystemName">The configured system name, when one exists.</param>
/// <param name="Definitions">The registered definitions known at initialization time.</param>
public sealed record WorkQueueDurabilityInitializationContext(
    WorkSystemId WorkSystemId,
    string? WorkSystemName,
    IReadOnlyList<WorkDefinition> Definitions);

/// <summary>
/// Provides system and workflow-definition context for workflow-persistence initialization.
/// </summary>
/// <param name="WorkSystemName">The configured system name.</param>
/// <param name="Definitions">The registered workflow definitions known at initialization time.</param>
public sealed record WorkflowPersistenceInitializationContext(
    string WorkSystemName,
    IReadOnlyList<WorkflowDefinition> Definitions)
{
    /// <summary>
    /// Gets the workflow persistence scope for this system.
    /// </summary>
    public string PersistenceScope => this.WorkSystemName;
}

/// <summary>
/// Represents a request to begin a workflow persistence transaction for one system.
/// </summary>
/// <param name="WorkSystemName">The configured system name.</param>
public sealed record WorkflowPersistenceTransactionRequest(
    string WorkSystemName)
{
    /// <summary>
    /// Gets the workflow persistence scope for this system.
    /// </summary>
    public string PersistenceScope => this.WorkSystemName;
}

/// <summary>
/// Represents one durable enqueue request.
/// </summary>
/// <param name="WorkSystemId">The identifier of the target system.</param>
/// <param name="WorkSystemName">The configured system name, when one exists.</param>
/// <param name="WorkerId">The worker identifier being enqueued.</param>
/// <param name="Definition">The definition that produced the worker.</param>
/// <param name="Input">The retained input payload, when one exists.</param>
/// <param name="Options">The effective worker options for the worker.</param>
/// <param name="Configuration">The effective work configuration for the worker.</param>
/// <param name="RequestContext">The caller context recorded for the worker.</param>
/// <param name="CreatedAt">The time the worker was created.</param>
/// <param name="Idempotency">The durable idempotency reservation, when one exists.</param>
/// <param name="Transaction">The durability transaction to participate in, when one exists.</param>
public sealed record WorkQueueDurabilityEnqueueRequest(
    WorkSystemId WorkSystemId,
    string? WorkSystemName,
    WorkerId WorkerId,
    WorkDefinition Definition,
    WorkInput? Input,
    WorkerOptions Options,
    WorkConfiguration Configuration,
    WorkRequestContext RequestContext,
    DateTimeOffset CreatedAt,
    WorkQueueDurabilityIdempotency? Idempotency,
    IWorkQueueDurabilityTransaction? Transaction)
{
    /// <summary>
    /// Gets the origin metadata extracted from <see cref="RequestContext"/>.
    /// </summary>
    public WorkOrigin Origin => this.RequestContext.Origin;

    /// <summary>
    /// Gets the system-assigned workflow provenance that the provider must retain, when one exists.
    /// </summary>
    public WorkflowProvenance? WorkflowProvenance { get; init; }
}

/// <summary>
/// Represents the durable idempotency reservation associated with a worker.
/// </summary>
/// <param name="SubjectId">The subject identifier reserved for idempotent queueing.</param>
public sealed record WorkQueueDurabilityIdempotency(
    WorkSubjectId SubjectId);

/// <summary>
/// Represents one durable idempotency persistence request.
/// </summary>
/// <param name="WorkSystemId">The identifier of the target system.</param>
/// <param name="WorkSystemName">The configured system name, when one exists.</param>
/// <param name="WorkerId">The worker identifier reserving idempotency.</param>
/// <param name="Definition">The definition that produced the worker.</param>
/// <param name="SubjectId">The subject identifier reserved for idempotent queueing.</param>
/// <param name="RequestContext">The caller context recorded for the worker.</param>
/// <param name="CreatedAt">The time the worker was created.</param>
/// <param name="Transaction">The durability transaction to participate in, when one exists.</param>
public sealed record WorkIdempotencyPersistenceRequest(
    WorkSystemId WorkSystemId,
    string? WorkSystemName,
    WorkerId WorkerId,
    WorkDefinition Definition,
    WorkSubjectId SubjectId,
    WorkRequestContext RequestContext,
    DateTimeOffset CreatedAt,
    IWorkQueueDurabilityTransaction? Transaction)
{
    /// <summary>
    /// Gets the origin metadata extracted from <see cref="RequestContext"/>.
    /// </summary>
    public WorkOrigin Origin => this.RequestContext.Origin;
}

/// <summary>
/// Represents a request to claim ready durable queue entries.
/// </summary>
/// <param name="WorkSystemName">The configured system name, or <see langword="null"/> for the default unnamed system.</param>
/// <param name="OwnerId">The owner identity that will hold the leases.</param>
/// <param name="BatchSize">The maximum number of entries to claim.</param>
/// <param name="LeaseDuration">The lease duration to assign to claimed entries.</param>
public sealed record WorkQueueDurabilityClaimRequest(
    string? WorkSystemName,
    string OwnerId,
    int BatchSize,
    TimeSpan LeaseDuration);

/// <summary>
/// Represents one claimed durable queue entry ready for execution.
/// </summary>
/// <param name="Lease">The claimed lease associated with the entry.</param>
/// <param name="DefinitionName">The registered definition name to execute.</param>
/// <param name="Input">The retained input payload, when one exists.</param>
/// <param name="Options">The effective worker options for the worker.</param>
/// <param name="Configuration">The effective work configuration for the worker.</param>
/// <param name="RequestContext">The caller context recorded for the worker.</param>
/// <param name="CreatedAt">The time the worker was created.</param>
public sealed record WorkQueueDurabilityEntry(
    WorkQueueDurabilityLease Lease,
    string DefinitionName,
    WorkInput? Input,
    WorkerOptions Options,
    WorkConfiguration Configuration,
    WorkRequestContext RequestContext,
    DateTimeOffset CreatedAt)
{
    /// <summary>Recovery state read with the claim. Generation zero indicates an empty record. Null requests a separate load.</summary>
    public WorkRecovery? Recovery { get; init; }

    /// <summary>
    /// On the final entry, indicates that the store verified there was no more visible ready
    /// work for this system. A short batch alone does not establish this. The default keeps
    /// draining until an empty claim. Notifications and fallback polling remain active.
    /// </summary>
    public bool ReadyQueueDrained { get; init; }

    /// <summary>
    /// True only when the store can prove this entry has never been claimed.
    /// Otherwise a workflow child may need to check for a previously committed receipt.
    /// </summary>
    public bool IsFirstClaim { get; init; }

    /// <summary>
    /// Gets the origin metadata extracted from <see cref="RequestContext"/>.
    /// </summary>
    public WorkOrigin Origin => this.RequestContext.Origin;

    /// <summary>
    /// Gets the retained system-assigned workflow provenance, when one exists.
    /// </summary>
    public WorkflowProvenance? WorkflowProvenance { get; init; }
}

/// <summary>
/// Represents one claimed retained failure restored for operator control.
/// </summary>
/// <param name="Lease">The claimed lease associated with the retained failure.</param>
/// <param name="DefinitionName">The registered definition name associated with the worker.</param>
/// <param name="Input">The retained input payload, when one exists.</param>
/// <param name="Options">The effective worker options for the worker.</param>
/// <param name="Configuration">The effective work configuration for the worker.</param>
/// <param name="RequestContext">The caller context recorded for the worker.</param>
/// <param name="CreatedAt">The time the worker was created.</param>
/// <param name="FailedAt">The time the worker entered the failed state.</param>
/// <param name="Messages">The retained failure messages.</param>
public sealed record WorkQueueDurabilityFailedEntry(
    WorkQueueDurabilityLease Lease,
    string DefinitionName,
    WorkInput? Input,
    WorkerOptions Options,
    WorkConfiguration Configuration,
    WorkRequestContext RequestContext,
    DateTimeOffset CreatedAt,
    DateTimeOffset FailedAt,
    IReadOnlyList<WorkMessage> Messages)
{
    /// <summary>
    /// Gets the origin metadata extracted from <see cref="RequestContext"/>.
    /// </summary>
    public WorkOrigin Origin => this.RequestContext.Origin;

    /// <summary>
    /// Gets the retained system-assigned workflow provenance, when one exists.
    /// </summary>
    public WorkflowProvenance? WorkflowProvenance { get; init; }
}

/// <summary>
/// Represents the ownership lease for a durable queue entry.
/// </summary>
/// <param name="WorkerId">The identifier of the leased worker.</param>
/// <param name="OwnerId">The owner that currently holds the lease.</param>
/// <param name="LeaseId">The store-defined lease identifier.</param>
public sealed record WorkQueueDurabilityLease(
    WorkerId WorkerId,
    string OwnerId,
    string LeaseId);

/// <summary>
/// Identifies a durable queue entry that should be cleaned up.
/// </summary>
/// <param name="WorkerId">The identifier of the worker to clean up.</param>
/// <param name="Lease">The lease that must still be owned to clean up the entry, when one exists.</param>
public sealed record WorkQueueDurabilityCleanupRequest(
    WorkerId WorkerId,
    WorkQueueDurabilityLease? Lease);

/// <summary>
/// Identifies a failed durable entry and the state required to restore it after process restart.
/// </summary>
/// <param name="WorkerId">The identifier of the failed worker.</param>
/// <param name="Lease">The lease that must still be owned, when one exists.</param>
/// <param name="FailedAt">The time the worker entered the failed state.</param>
/// <param name="Messages">The failure messages retained for operator inspection.</param>
public sealed record WorkQueueDurabilityFailureRequest(
    WorkerId WorkerId,
    WorkQueueDurabilityLease? Lease,
    DateTimeOffset FailedAt,
    IReadOnlyList<WorkMessage> Messages);

/// <summary>
/// Represents one durable workflow-run snapshot.
/// </summary>
/// <param name="WorkSystemName">The configured system name, when one exists.</param>
/// <param name="RunId">The workflow run identifier.</param>
/// <param name="DefinitionVersion">The workflow definition version used for the run.</param>
/// <param name="DefinitionName">The workflow definition name.</param>
/// <param name="Input">The input supplied when the workflow run was started, when one exists.</param>
/// <param name="RequestContext">The caller context recorded for the workflow run.</param>
/// <param name="Status">The current workflow run status.</param>
/// <param name="Steps">The persisted workflow step snapshots.</param>
/// <param name="CreatedAt">The time the workflow run was created.</param>
/// <param name="StartedAt">The time the workflow run started executing, when one exists.</param>
/// <param name="CompletedAt">The time the workflow run reached a final state, when one exists.</param>
/// <param name="Messages">The current workflow run messages.</param>
/// <param name="ChildReceipts">The retained child completion receipts captured for the workflow run.</param>
/// <param name="PendingControlRequestContext">The caller context for a pending workflow control action, when one exists.</param>
public sealed record WorkflowRunPersistenceRecord(
    string? WorkSystemName,
    WorkflowRunId RunId,
    WorkflowDefinitionVersion DefinitionVersion,
    string DefinitionName,
    WorkInput? Input,
    WorkRequestContext RequestContext,
    WorkflowRunStatus Status,
    IReadOnlyList<WorkflowStepPersistenceRecord> Steps,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<WorkMessage> Messages,
    IReadOnlyList<WorkflowChildReceipt> ChildReceipts,
    string DefinitionFingerprint = "",
    string? PendingControlAction = null,
    WorkRequestContext? PendingControlRequestContext = null)
{
    /// <summary>
    /// Gets the persisted run revision, or the revision expected by an upsert.
    /// Zero requires a new row. Null leaves version checks to the provider.
    /// A conditional store advances the revision by one on each committed write.
    /// </summary>
    public long? RunRevision { get; init; }

    /// <summary>
    /// Gets the leases to verify in the same transaction as newly observed child receipts.
    /// These write preconditions are not part of the saved workflow.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<WorkQueueDurabilityLease> ReceiptLeases { get; init; } = [];

    /// <summary>
    /// Gets the origin metadata extracted from <see cref="RequestContext"/>.
    /// </summary>
    public WorkOrigin Origin => this.RequestContext.Origin;

    /// <summary>
    /// Gets the workflow persistence scope for this system.
    /// </summary>
    public string PersistenceScope => this.WorkSystemName
        ?? throw new InvalidOperationException("Durable workflow persistence requires a named Workable system.");
}

/// <summary>
/// Represents one persisted workflow-step snapshot.
/// </summary>
/// <param name="Name">The stable workflow-local step name.</param>
/// <param name="Kind">The workflow step kind.</param>
/// <param name="Status">The current workflow-step status.</param>
/// <param name="WorkerIds">The child worker ids associated with the step.</param>
/// <param name="StartedAt">The time the step started, when one exists.</param>
/// <param name="CompletedAt">The time the step completed, when one exists.</param>
/// <param name="Messages">The current step messages.</param>
public sealed record WorkflowStepPersistenceRecord(
    string Name,
    WorkflowStepKind Kind,
    WorkflowStepRunStatus Status,
    IReadOnlyList<WorkerId> WorkerIds,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<WorkMessage> Messages);

/// <summary>
/// Represents a request to read durable workflow runs for one system.
/// </summary>
/// <param name="WorkSystemName">The configured system name.</param>
public sealed record WorkflowPersistenceReadRequest(
    string WorkSystemName)
{
    /// <summary>
    /// Gets the workflow persistence scope for this system.
    /// </summary>
    public string PersistenceScope => this.WorkSystemName;

    /// <summary>Gets the specific run to read during reconciliation, or null for the whole system.</summary>
    public WorkflowRunId? RunId { get; init; }

    /// <summary>Gets the transaction for a scoped dispatch or child completion read.</summary>
    public IWorkflowPersistenceTransaction? Transaction { get; init; }
}

/// <summary>
/// Identifies one durable workflow run that should be deleted.
/// </summary>
/// <param name="RunId">The identifier of the workflow run to delete.</param>
public sealed record WorkflowPersistenceDeleteRequest(
    WorkflowRunId RunId)
{
    /// <summary>Gets the revision required for a conditional delete, if supplied.</summary>
    public long? RunRevision { get; init; }
}

/// <summary>Indicates a stale workflow revision or lost child lease during a durable workflow write.</summary>
public sealed class WorkflowPersistenceConflictException(WorkflowRunId runId)
    : InvalidOperationException($"The revision or child lease for workflow run '{runId.Value:D}' is no longer current.")
{
    // Only the receipt writer can identify a dispatch covered by a committed parent cancellation.
    internal WorkerId? CanceledChild { get; init; }
}

/// <summary>
/// Thrown when the underlying persistence store cannot be reached or used.
/// </summary>
/// <param name="message">The exception message.</param>
/// <param name="innerException">The underlying store-specific failure.</param>
public sealed class WorkPersistenceStoreUnavailableException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);

/// <summary>
/// Thrown when a durable queue write conflicts with an existing unique or idempotent record.
/// </summary>
/// <param name="message">The exception message.</param>
public sealed class WorkQueueDurabilityDuplicateException(string message) : Exception(message);

/// <summary>
/// Thrown when one or more durable queue leases are no longer owned by the caller.
/// </summary>
public sealed class WorkQueueDurabilityLeaseLostException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="WorkQueueDurabilityLeaseLostException"/> class for a single lost lease.
    /// </summary>
    /// <param name="lease">The lease that was lost.</param>
    public WorkQueueDurabilityLeaseLostException(WorkQueueDurabilityLease lease)
        : this([lease])
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkQueueDurabilityLeaseLostException"/> class for multiple lost leases.
    /// </summary>
    /// <param name="leases">The leases that were lost.</param>
    public WorkQueueDurabilityLeaseLostException(IReadOnlyList<WorkQueueDurabilityLease> leases)
        : base(CreateMessage(leases))
    {
        this.Leases = leases;
    }

    /// <summary>
    /// Gets the leases that were no longer owned by the caller.
    /// </summary>
    public IReadOnlyList<WorkQueueDurabilityLease> Leases { get; }

    private static string CreateMessage(IReadOnlyList<WorkQueueDurabilityLease> leases)
        => leases.Count switch
        {
            0 => "Durable queue lease ownership was lost.",
            1 => $"Durable queue lease ownership was lost for worker '{leases[0].WorkerId}'.",
            _ => $"Durable queue lease ownership was lost for {leases.Count} workers.",
        };
}
