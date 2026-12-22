namespace Workable;

internal sealed class RecurringWorkerExecutionStrategy(
    WorkerExecutionAttemptRunner attemptRunner,
    WorkerExecutionCompletionRecorder completionRecorder,
    WorkerEventPublisher workerEvents,
    WorkerIterationTransitionCoordinator iterationTransitions) : RetryCapableWorkerExecutionStrategy(
        attemptRunner,
        completionRecorder,
        workerEvents,
        iterationTransitions)
{
    protected override async Task<WorkCompletion> ExecuteCore(WorkerRecord worker, CancellationToken cancellationToken)
    {
        var consecutiveFailures = worker.Recovery.Failures;

        while (true)
        {
            var recurrence = worker.GetConfiguration().Recurrence;
            if (!recurrence.IsEnabled)
            {
                return this.StopRecurrence(worker, cancellationToken);
            }

            var attemptLoop = await this.ExecuteAttemptLoop(worker, cancellationToken);
            if (attemptLoop.Completion is not null)
            {
                return attemptLoop.Completion;
            }

            var result = ToFinalResult(attemptLoop.RequiredAttempt);
            if (worker.Recovery.Suspension is not null)
            {
                return this.CompletionRecorder.Complete(worker, result);
            }

            consecutiveFailures = result.HasErrors ? consecutiveFailures + 1 : 0;
            var shouldContinue = ShouldContinue(recurrence, result.HasErrors, consecutiveFailures, out var circuitOpened);
            var due = worker.DeadlineClock.GetUtcNow() + recurrence.Interval;
            if (shouldContinue)
            {
                await worker.PersistProgress(WorkerState.Waiting, 0, consecutiveFailures, cancellationToken, due);
            }

            var status = worker.CompleteRecurringIteration(result, shouldContinue, due);

            // A pause or cancellation can win while the executor is returning its result.
            // Only announce the transition the record actually made.
            if (status is WorkCompletionStatus.Paused or WorkCompletionStatus.Canceled || !shouldContinue)
            {
                if (status == WorkCompletionStatus.Failed && circuitOpened && recurrence.RaiseCircuitBreakerOpenedEvent)
                {
                    this.WorkerEvents.RecurrenceCircuitOpened(worker);
                }

                this.WorkerEvents.CompletionRecorded(worker, status);
                return worker.ToCompletion(status);
            }

            if (result.HasErrors)
            {
                this.WorkerEvents.IterationFailed(worker);
            }
            else
            {
                this.WorkerEvents.IterationCompleted(worker);
            }

            this.WorkerEvents.Waiting(worker);
            recurrence = worker.GetConfiguration().Recurrence;
            if (!recurrence.IsEnabled)
            {
                return this.StopRecurrence(worker, cancellationToken);
            }

            await worker.WaitForRecurrenceInterval(recurrence.Interval, cancellationToken);

            recurrence = worker.GetConfiguration().Recurrence;
            if (!recurrence.IsEnabled)
            {
                return this.StopRecurrence(worker, cancellationToken);
            }

            if (!this.IterationTransitions.TryBeginNextRecurringIteration(worker, cancellationToken))
            {
                return worker.ToCompletion(WorkerStateMachine.CompletionStatusFor(worker.State));
            }
        }
    }

    private WorkCompletion StopRecurrence(WorkerRecord worker, CancellationToken executionToken)
    {
        var status = worker.CompleteStoppedRecurrence(executionToken);
        if (status != WorkCompletionStatus.Invalid)
        {
            this.WorkerEvents.CompletionRecorded(worker, status);
        }
        return worker.ToCompletion(status);
    }

    private static bool ShouldContinue(
        WorkRecurrenceConfiguration recurrence,
        bool hasErrors,
        int consecutiveFailures,
        out bool circuitOpened)
    {
        circuitOpened = false;
        if (!hasErrors)
        {
            return true;
        }

        if (!recurrence.ContinueAfterFailure)
        {
            return false;
        }

        circuitOpened = consecutiveFailures >= recurrence.CircuitBreakerFailureThreshold;
        return !circuitOpened;
    }
}
