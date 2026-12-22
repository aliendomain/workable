namespace Workable;

/// <summary>
/// Required for CompleteDurably on a workflow child. The workflow receipt and queue deletion
/// participate in the executor's business transaction.
/// The executor owns the transaction and must roll it back if completion fails.
/// </summary>
public interface IWorkflowChildCompletionTransaction : IWorkQueueDurabilityTransaction
{
    /// <summary>Gets a borrowed view of the same transaction for workflow reads and writes.
    /// The runtime will neither commit nor dispose this view.</summary>
    IWorkflowPersistenceTransaction WorkflowTransaction { get; }

    /// <summary>Gets the successful result to persist before commit. A DispatchEach source must
    /// supply output that resolves to an array for each consumer. Other children may supply null
    /// for an empty success. The committed receipt determines the final result.</summary>
    WorkExecutionResult? Result { get; }
}
