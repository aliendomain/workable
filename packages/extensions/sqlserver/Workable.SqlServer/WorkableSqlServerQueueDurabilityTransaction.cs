using System.Data.Common;

namespace Workable.SqlServer;

public sealed record WorkableSqlServerQueueDurabilityTransaction(
    DbConnection Connection,
    DbTransaction Transaction) : IWorkflowChildCompletionTransaction
{
    /// <summary>Gets the successful child result to include with transactional completion.</summary>
    public WorkExecutionResult? Result { get; init; }

    IWorkflowPersistenceTransaction IWorkflowChildCompletionTransaction.WorkflowTransaction =>
        new WorkableSqlServerWorkflowPersistenceTransaction(this.Connection, this.Transaction);
}
