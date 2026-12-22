using System.Collections.Frozen;

namespace Workable;

internal sealed record WorkflowRunSnapshot(
    WorkflowRunId Id,
    string DefinitionName,
    WorkflowRunStatus Status,
    WorkInput? Input,
    IReadOnlyList<WorkflowStepRunSnapshot> Steps,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<WorkMessage> Messages,
    IReadOnlyList<WorkflowChildReceipt> ChildReceipts)
{
    public WorkflowDefinitionId DefinitionId { get; init; }

    // Operator views retain these children on their dispatch step, but omit
    // them from outstanding work and join dependencies.
    public IReadOnlySet<WorkerId> SkippedChildren { get; init; } = FrozenSet<WorkerId>.Empty;
}

internal sealed record WorkflowStepRunSnapshot(
    string Name,
    WorkflowStepKind Kind,
    WorkflowStepRunStatus Status,
    IReadOnlyList<WorkerId> WorkerIds,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<WorkMessage> Messages)
{
    public string? BranchName { get; init; }
}
