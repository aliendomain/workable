namespace Workable;

internal sealed class WorkerIterationTransitionCoordinator(WorkerEventPublisher workerEvents)
{
    public void RecordWorkerStarted(WorkerRecord worker)
    {
        workerEvents.Started(worker);
        workerEvents.IterationStarted(worker);
    }

    public bool TryBeginRetryIteration(WorkerRecord worker, CancellationToken executionToken)
    {
        if (!worker.TryBeginRetryIteration(executionToken))
        {
            return false;
        }

        workerEvents.IterationStarted(worker);
        return true;
    }

    public bool TryBeginNextRecurringIteration(WorkerRecord worker, CancellationToken executionToken)
    {
        if (!worker.TryBeginNextRecurringIteration(executionToken))
        {
            return false;
        }

        workerEvents.IterationStarted(worker);
        return true;
    }
}
