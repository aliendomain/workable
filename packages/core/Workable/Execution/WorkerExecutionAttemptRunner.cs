namespace Workable;

internal sealed class WorkerExecutionAttemptRunner(
    WorkerExecutionInvoker invoker,
    WorkerExecutionExceptionHandler exceptionHandler)
{
    public async Task<WorkerExecutionAttempt> Execute(
        WorkerRecord worker,
        int retryAttempts,
        CancellationToken cancellationToken)
    {
        var invocationTask = invoker.Execute(worker, cancellationToken);
        var execution = invocationTask.IsCompletedSuccessfully
            ? ExecutionCapture.Completed(invocationTask.Result)
            : await CaptureIncompleteExecution(invocationTask).ConfigureAwait(false);
        if (worker.ResolveWorkflowCompletion is { } resolve &&
            (execution.Exception is null || WorkerLifecycleExceptions.IsNonCritical(execution.Exception)))
        {
            worker.ResolveWorkflowCompletion = null;
            var committed = await resolve();
            if (committed is not null)
            {
                worker.HasCommittedWorkflowReceipt = true;
                return WorkerExecutionAttempt.Completed(committed);
            }

            worker.AbandonWorkflowCompletion();
            if (execution.InvocationResult is { Result.HasErrors: false })
            {
                return WorkerExecutionAttempt.Completed(WorkExecutionResult.Failure(
                    [WorkMessage.Error("workable.workflow.transaction_rolled_back",
                        "The executor returned success without committing its workflow child result.")]));
            }
        }

        if (execution.InvocationResult is { } invocation)
        {
            return invocation.RequestedFailureIsTransient
                ? WorkerExecutionAttempt.DeclarativeTransientFailed(invocation.Result)
                : WorkerExecutionAttempt.Completed(invocation.Result);
        }

        // The executor has unwound its business transaction. A remote parent
        // that already canceled this exact child wins over exception retry.
        if (execution.WasCanceled ||
            execution.Exception is WorkflowPersistenceConflictException conflict && conflict.CanceledChild == worker.Id)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var exception = execution.Exception ?? new InvalidOperationException("Worker execution failed without an exception.");
        if (exception is WorkQueueDurabilityLeaseLostException lost && worker.OwnsLifecycleLease(lost))
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(lost);
        }

        var classification = exceptionHandler.Classify(worker, exception);
        return WorkerExecutionAttempt.ExceptionFailed(
            WorkerExecutionExceptionHandler.CreateExceptionFailureMessage(exception, classification, retryAttempts),
            exception,
            classification);
    }

    public void LogRetrying(WorkerRecord worker, WorkerExecutionAttempt attempt, int retryAttempt, int retryCount, TimeSpan delay)
        => exceptionHandler.LogRetrying(worker, attempt.RequiredException, retryAttempt, retryCount, delay);

    public void LogFinalException(WorkerRecord worker, WorkerExecutionAttempt attempt, int retryAttempts)
        => exceptionHandler.LogFinalException(worker, attempt.RequiredException, attempt.RequiredExceptionClassification, retryAttempts);

    private static async Task<ExecutionCapture> CaptureIncompleteExecution(Task<WorkerExecutionInvocationResult> execution)
    {
        await Task.WhenAny(execution).ConfigureAwait(false);

        if (execution.IsCompletedSuccessfully)
        {
            return ExecutionCapture.Completed(execution.Result);
        }

        if (execution.IsCanceled)
        {
            return ExecutionCapture.Canceled();
        }

        return ExecutionCapture.Failed(GetExecutionException(execution));
    }

    private static Exception GetExecutionException(Task execution)
    {
        var exception = execution.Exception!;
        return exception.InnerExceptions.Count == 1
            ? exception.InnerException!
            : exception;
    }

    private readonly record struct ExecutionCapture(
        WorkerExecutionInvocationResult? InvocationResult,
        bool WasCanceled,
        Exception? Exception)
    {
        public static ExecutionCapture Completed(WorkerExecutionInvocationResult result)
            => new(result, WasCanceled: false, Exception: null);

        public static ExecutionCapture Canceled()
            => new(InvocationResult: null, WasCanceled: true, Exception: null);

        public static ExecutionCapture Failed(Exception exception)
            => new(InvocationResult: null, WasCanceled: false, exception);
    }
}
