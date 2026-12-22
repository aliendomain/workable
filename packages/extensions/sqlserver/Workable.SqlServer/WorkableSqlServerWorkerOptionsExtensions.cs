using System.Data.Common;

namespace Workable.SqlServer;

public static class WorkableSqlServerWorkerOptionsExtensions
{
    /// <summary>
    /// Stages durable completion. For a workflow child this records an empty success.
    /// DispatchEach sources must use the overload accepting a successful result.
    /// </summary>
    public static Task CompleteDurablyWithSqlServerTransaction(
        this IWorkExecutionContext context,
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);

        return context.CompleteDurably(
            new WorkableSqlServerQueueDurabilityTransaction(connection, transaction),
            cancellationToken);
    }

    /// <summary>
    /// Stages a workflow child's successful output and messages alongside the queue deletion.
    /// Commit the business transaction and return the same result from the executor.
    /// </summary>
    public static Task CompleteDurablyWithSqlServerTransaction(
        this IWorkExecutionContext context,
        DbConnection connection,
        DbTransaction transaction,
        WorkExecutionResult result,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(result);
        if (result.HasErrors)
        {
            throw new ArgumentException("Durable completion requires a successful result.", nameof(result));
        }

        return context.CompleteDurably(
            new WorkableSqlServerQueueDurabilityTransaction(connection, transaction) { Result = result },
            cancellationToken);
    }

    public static WorkerOptions WithSqlServerQueueDurabilityTransaction(
        this WorkerOptions options,
        DbConnection connection,
        DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);

        return options with
        {
            QueueDurabilityTransaction = new WorkableSqlServerQueueDurabilityTransaction(connection, transaction),
        };
    }
}
