namespace Workable;

/// <summary>
/// Required for durable workflows that dispatch work configured with CompleteDurably.
/// The provider must support scoped, versioned reads on the borrowed workflow transaction.
/// </summary>
public interface ITransactionalWorkflowReceiptStore : IWorkPersistenceStore
{
    /// <summary>
    /// Stage the updated run, including the successful child receipt, in the same transaction
    /// that verified the worker lease and deleted the queue entry. Check the expected revision
    /// and advance it once. Never commit, dispose or substitute a separate transaction here.
    /// </summary>
    Task StageWorkflowChildReceipt(
        WorkflowRunPersistenceRecord run,
        IWorkflowPersistenceTransaction transaction,
        CancellationToken cancellationToken = default);
}

// An append is safe only after reading and validating the exact parent revision
// in the same transaction that fenced and removed the worker's queue row.
internal interface IWorkflowReceiptAppender : ITransactionalWorkflowReceiptStore
{
    Task AppendReceipt(WorkflowRunPersistenceRecord parent, WorkflowChildReceipt receipt,
        IWorkflowPersistenceTransaction transaction, CancellationToken token);
}
