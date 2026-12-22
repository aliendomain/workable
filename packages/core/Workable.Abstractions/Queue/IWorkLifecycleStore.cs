namespace Workable;

/// <summary>Recovery data for a leased worker. A null state represents an unstarted entry.</summary>
public sealed record WorkRecovery(
    long Generation = 0,
    long Revision = 0,
    long Sequence = 0,
    WorkerState? State = null,
    DateTimeOffset? DueAt = null,
    int Retry = 0,
    int Failures = 0,
    long Iteration = 0,
    string? Checkpoint = null,
    DateTimeOffset? CheckpointAt = null,
    WorkSuspension? Suspension = null,
    WorkResolution? Resolution = null,
    int Version = 1,
    WorkerReconfiguration? Configuration = null)
{
    /// <summary>Identifies a lifecycle transition across retries. Persist and return unchanged with its generation.</summary>
    public Guid? WriteId { get; init; }
}

/// <summary>Immutable audit record for a resolution. Stored independently of the live queue.</summary>
public sealed record WorkApprovalRecord(
    WorkerId WorkerId, string DefinitionName, WorkSubjectId? Subject, WorkActor Requester,
    string? Justification, WorkLifecycleConfiguration Policy, WorkSuspension Request,
    string Decision, WorkActor Reviewer, string? Reason, DateTimeOffset DecidedAt, string? InputJson)
{
    /// <summary>Null for legacy records and decisions retained forever.</summary>
    public DateTimeOffset? RetainUntil { get; init; }

    /// <summary>The host projection failed. Only authoritative facts were retained.</summary>
    public bool ProjectionFailed { get; init; }
}

// Validation is scoped to one observation of the parent and the submitted leases.
// Callers must obtain a new observation when queued work actually starts.
internal sealed record WorkflowChildClaim(WorkflowRunId RunId, WorkQueueDurabilityLease Lease);

// Compare elapsed time with SQL's remaining lease duration. This includes time
// spent waiting for a reply and avoids comparing clocks on different machines.
internal sealed record WorkflowClaimObservation(WorkflowRunPersistenceRecord Run, long RequestedAt, long RemainingMilliseconds)
{
    internal bool IsCurrent => System.Diagnostics.Stopwatch.GetElapsedTime(this.RequestedAt).TotalMilliseconds < this.RemainingMilliseconds;
}

internal interface IWorkflowClaimStore
{
    Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>> ReadWorkflowClaims(
        string systemName, IReadOnlyList<WorkflowChildClaim> claims, CancellationToken token);
}

// A rejected claim will never execute. Let a provider free its reserved slot
// while the lease still prevents this same reader from reclaiming it in a loop.
internal interface IUnusedWorkReservationStore
{
    Task ReleaseUnusedReservation(WorkQueueDurabilityLease lease, CancellationToken cancellationToken);
}

/// <summary>Optional durable worker storage. Implementations must fence writes with the lease and expected generation.</summary>
public interface IWorkLifecycleStore
{
    /// <summary>Reads the current version under the claim. Reject an expired or replaced lease, including during write reconciliation.</summary>
    Task<WorkRecovery?> Load(WorkQueueDurabilityLease lease, CancellationToken cancellationToken);

    /// <summary>Atomically stores the next version and an optional immutable audit record.</summary>
    Task Save(WorkQueueDurabilityLease lease, WorkRecovery next, WorkApprovalRecord? audit, CancellationToken cancellationToken);

    /// <summary>Lists approval decisions in the specified logical system for a single worker.</summary>
    Task<IReadOnlyList<WorkApprovalRecord>> ApprovalHistory(string? systemName, WorkerId workerId, CancellationToken cancellationToken);

    /// <summary>Delete a bounded batch of expired decisions in one logical system. Return the number deleted.</summary>
    Task<int> DeleteExpiredApprovals(string? systemName, CancellationToken cancellationToken);

    /// <summary>Reacquire persistent execution capacity after a pause or suspension. False means the group is full.</summary>
    Task<bool> TryReserveExecution(WorkQueueDurabilityLease lease, CancellationToken cancellationToken);
}
