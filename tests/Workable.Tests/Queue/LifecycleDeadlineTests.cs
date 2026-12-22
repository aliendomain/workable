using Microsoft.Extensions.Time.Testing;

namespace Workable.Tests;

public sealed partial class DurableQueueTests
{
    private sealed class DeadlineClock : FakeTimeProvider
    {
        private int timers;
        public DeadlineClock() : base(DateTimeOffset.UtcNow) { }
        public int Timers => Volatile.Read(ref this.timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref this.timers);
            return timer;
        }

        public Task WaitForTimer(int count)
            => TestEventually.Until(() => this.Timers >= count, "Expected an armed deadline.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausingARestoredRetryClearsBackoffBeforeManualRestart(bool restorePaused)
    {
        var store = new InMemoryDurableQueueStore();
        var clock = new DeadlineClock();
        var delay = TimeSpan.FromSeconds(10);
        var calls = 0;
        await using var system = LifecycleSystem(store, (context, _, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 2)
            {
                context.Fail("retry", "transient", transient: true);
            }
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.RecurEvery(delay).RetryTransientFailures(1, delay, TimeSpan.Zero));
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.DeadlineClock = clock;
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle"));
        await clock.WaitForTimer(1);
        await system.Stop();
        store.Requeue(id);
        await system.Start();
        await clock.WaitForTimer(2);
        var before = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(1, before.RetryAttempt);
        var disable = await system.Workers.Reconfigure(before.Version,
            new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled));
        Assert.True(disable.IsAccepted);
        Assert.Equal(before.NextRunAt, store.Recovery[id].DueAt);
        Assert.Equal(1, store.Recovery[id].Retry);
        var pause = await system.Workers.Execute(disable.Worker!.Version, WorkAction.Pause);
        Assert.True(pause.IsAccepted);
        Assert.Null(pause.Worker!.RetryAttempt);
        Assert.Equal(0, store.Recovery[id].Retry);
        Assert.Null(store.Recovery[id].DueAt);
        if (restorePaused)
        {
            await system.Stop();
            // Older builds could persist the abandoned retry number with the pause.
            store.Recovery[id] = store.Recovery[id] with { Retry = 1 };
            store.Requeue(id);
            await system.Start();
            await system.WaitForWorkerState(id, WorkerState.Paused);
        }

        clock.Advance(delay);
        var paused = RequiredWorker(await system.Query.Worker(id));
        Assert.Null(paused.RetryAttempt);
        Assert.Null(paused.NextRunAt);
        Assert.Equal(1, calls);
        var start = await system.Workers.Execute(paused.Version, WorkAction.Start);
        Assert.True(start.IsAccepted);
        Assert.Equal(1, start.Worker!.CurrentIteration!.AttemptCount);
        await clock.WaitForTimer(3);
        Assert.Equal(2, calls);
        Assert.Equal(1, store.Recovery[id].Retry);
        Assert.Equal(clock.GetUtcNow() + delay, store.Recovery[id].DueAt);
        clock.Advance(delay);
        await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(5));
        Assert.Equal(3, calls);
        Assert.Equal(WorkerState.Completed, RequiredWorker(await system.Query.Worker(id)).State);
    }

    public static IEnumerable<object[]> DelayControls()
    {
        foreach (var restored in new[] { false, true })
        foreach (var retry in new[] { false, true })
        foreach (var action in new[] { WorkAction.Push, WorkAction.Pause, WorkAction.Cancel })
        foreach (var elapsed in new[] { false, true })
            yield return [restored, retry, action, elapsed];
    }

    [Theory]
    [MemberData(nameof(DelayControls))]
    public async Task DeadlineAndControlHaveOneWinner(bool restored, bool retry, WorkAction action, bool elapsed)
    {
        var clock = new DeadlineClock();
        var store = new InMemoryDurableQueueStore();
        var delay = TimeSpan.FromSeconds(10);
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var system = LifecycleSystem(store, async (context, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                if (retry)
                {
                    context.Fail("retry", "transient", transient: true);
                }
            }
            else
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return WorkExecutionResult.Success();
        }, c =>
        {
            if (retry)
            {
                c.RetryTransientFailures(1, delay, TimeSpan.Zero);
            }
            else
            {
                c.RecurEvery(delay);
            }
        });
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.DeadlineClock = clock;
        await system.Start();
        var handle = await system.Queue.Enqueue("lifecycle");
        var id = RequiredWorkerId(handle);
        var delayed = retry ? WorkerState.Retrying : WorkerState.Waiting;
        await clock.WaitForTimer(1);
        if (restored)
        {
            await system.Stop();
            store.Requeue(id);
            await system.Start();
            await clock.WaitForTimer(2);
        }
        await system.WaitForWorkerState(id, delayed);
        var before = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(clock.GetUtcNow() + delay, before.NextRunAt);
        Assert.Equal(retry ? 1 : 0, store.Recovery[id].Retry);
        try
        {
            if (elapsed)
            {
                clock.Advance(delay);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var outcome = await system.Workers.Execute(before.Version, action);
            // Recovered dispatch advances the revision through Push. Live iteration
            // progress leaves the control revision unchanged.
            if (elapsed && (restored || action == WorkAction.Push))
            {
                Assert.False(outcome.IsAccepted);
            }
            else
            {
                Assert.True(outcome.IsAccepted);
            }
            if (!elapsed && action == WorkAction.Push)
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (!elapsed)
            {
                clock.Advance(delay + delay);
            }
            var held = outcome.IsAccepted && action != WorkAction.Push;
            if (held)
            {
                var expected = action == WorkAction.Pause ? WorkerState.Paused : WorkerState.Canceled;
                await system.WaitForWorkerState(id, expected);
                if (!restored)
                {
                    var completion = await WaitForCompletion(handle, TimeSpan.FromSeconds(5));
                    Assert.Equal(expected, completion.Worker!.State);
                }
                var current = RequiredWorker(await system.Query.Worker(id));
                Assert.Null(current.NextRunAt);
                Assert.Null(current.RetryAttempt);
                Assert.Equal(0, store.Recovery[id].Retry);
                Assert.Equal(expected, store.Recovery[id].State);
                Assert.Null(store.Recovery[id].DueAt);
                Assert.Equal(elapsed ? 2 : 1, calls);
                if (expected == WorkerState.Paused)
                {
                    Assert.True((await system.Workers.Execute(current.Version, WorkAction.Cancel)).IsAccepted);
                }
            }
            else
            {
                Assert.Equal(2, calls);
                var current = RequiredWorker(await system.Query.Worker(id));
                Assert.Equal(WorkerState.Running, current.State);
                Assert.Null(current.NextRunAt);
                Assert.Equal(retry ? 1 : (int?)null, current.RetryAttempt);
                Assert.Equal(retry ? 1 : 0, store.Recovery[id].Retry);
                Assert.True((await system.Workers.Execute(current.Version, WorkAction.Cancel)).IsAccepted);
            }
            await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(5));
            Assert.Equal(elapsed || action == WorkAction.Push ? 2 : 1, calls);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CircuitCountsExhaustedOccurrencesAcrossBackoff(bool restore, bool reset)
    {
        var clock = new DeadlineClock();
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        var delay = TimeSpan.FromSeconds(10);
        await using var system = LifecycleSystem(store, (context, _, _) =>
        {
            if (Interlocked.Increment(ref calls) != 3 || !reset)
            {
                context.Fail("retry", "transient", transient: true);
            }
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.RetryTransientFailures(1, delay, TimeSpan.Zero)
            .UseRecurrence(WorkRecurrenceConfiguration.Every(delay) with
            {
                ContinueAfterFailure = true, CircuitBreakerFailureThreshold = 2, RaiseCircuitBreakerOpenedEvent = true,
            }));
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.DeadlineClock = clock;
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle"));
        // Each pair is (retry number, consecutive exhausted occurrences) at a durable delay.
        (int Retry, int Failures)[] boundaries = reset
            ? [(1, 0), (0, 1), (0, 0), (1, 0), (0, 1), (1, 1)]
            : [(1, 0), (0, 1), (1, 1)];
        var expected = boundaries.Length + 1;
        for (var attempt = 1; attempt < expected; attempt++)
        {
            await clock.WaitForTimer(attempt);
            var saved = store.Recovery[id];
            Assert.Equal(attempt, calls);
            Assert.Equal(attempt, saved.Iteration);
            Assert.Equal(boundaries[attempt - 1], (saved.Retry, saved.Failures));
            Assert.Equal(clock.GetUtcNow() + delay, saved.DueAt);
            if (attempt < expected - 1)
            {
                clock.Advance(delay);
            }
        }
        if (restore)
        {
            await system.Stop();
            store.Requeue(id);
            await system.Start();
            await clock.WaitForTimer(expected);
            await system.WaitForWorkerState(id, WorkerState.Retrying);
        }
        await using var events = system.Events.Subscribe(new WorkEventFilter(EventType: "worker.recurrence.circuit_opened"));
        await using var reader = events.Read().GetAsyncEnumerator();
        clock.Advance(delay);
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("worker.recurrence.circuit_opened", reader.Current.EventType);
        await system.WaitForWorkerState(id, WorkerState.Failed);
        clock.Advance(delay + delay);
        var final = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(expected, calls);
        Assert.Equal(expected, final.LastIterationSequence);
        Assert.Equal(1, Assert.IsAssignableFrom<IWorkEventSubscriptionDiagnostics>(events).GetDiagnosticsSnapshot().AcceptedEventCount);
        Assert.Null(final.NextRunAt);
        Assert.True((await system.Workers.Execute(final.Version, WorkAction.Cancel)).IsAccepted);
    }

    [Theory]
    [InlineData(false, "restart")]
    [InlineData(true, "restart")]
    [InlineData(false, "disable")]
    [InlineData(true, "disable")]
    [InlineData(false, "expiry")]
    [InlineData(true, "expiry")]
    public async Task DueFailureBatchIsBoundToOneFailureAndCurrentPolicy(bool restore, string winner)
    {
        var clock = new DeadlineClock();
        var store = new InMemoryDurableQueueStore { SupportsFailedWorkerRecovery = true };
        var calls = 0;
        var delay = TimeSpan.FromHours(1);
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            var call = Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error($"failure.{call}", "failed")]));
        }, c => c.AutoCancelFailedWorkersAfter(delay));
        var operations = Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations;
        operations.DeadlineClock = clock;
        await system.Start();
        var handle = await system.Queue.Enqueue("lifecycle");
        var failed = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        if (restore)
        {
            await system.Stop();
            store.FailedEntries.Add(new WorkQueueDurabilityFailedEntry(
                new WorkQueueDurabilityLease(failed.Id, "replacement", Guid.NewGuid().ToString("N")),
                "lifecycle", WorkInput.Empty, failed.Options, failed.Configuration, Identity("maker"),
                failed.CreatedAt, failed.StateChangedAt, failed.Messages));
            await system.Start();
            await system.WaitForWorkerState(failed.Id, WorkerState.Failed);
            failed = RequiredWorker(await system.Query.Worker(failed.Id));
        }

        var batch = new FailedWorkerAutoCancelSchedule(failed.Id, failed.StateSequence, failed.StateChangedAt + delay);
        clock.SetUtcNow(batch.DueAt);
        if (winner == "restart")
        {
            Assert.True((await system.Workers.Execute(failed.Version, WorkAction.Start)).IsAccepted);
            await TestEventually.Until(async () => (await system.Query.Worker(failed.Id))?.Messages.Any(m => m.Code == "failure.2") == true);
            Assert.Equal(0, operations.AutoCancelFailedWorkers([batch]));
        }
        else if (winner == "disable")
        {
            Assert.True((await system.Workers.Reconfigure(failed.Version,
                new WorkerReconfiguration(FailedWorker: WorkFailedWorkerConfiguration.Default))).IsAccepted);
            Assert.Equal(0, operations.AutoCancelFailedWorkers([batch]));
        }
        else
        {
            Assert.Equal(1, operations.AutoCancelFailedWorkers([batch]));
            Assert.False((await system.Workers.Execute(failed.Version, WorkAction.Start)).IsAccepted);
            Assert.Equal(0, operations.AutoCancelFailedWorkers([batch]));
        }
        var expired = winner == "expiry";
        await system.WaitForWorkerState(failed.Id, expired ? WorkerState.Canceled : WorkerState.Failed);
        var result = RequiredWorker(await system.Query.Worker(failed.Id));
        Assert.Equal(expired ? 1 : 0, result.ActionHistory.Count(h => h.Action == WorkAction.Cancel && h.Status == WorkActionStatus.Accepted));
        Assert.Equal(winner == "restart" ? 2 : 1, calls);
        if (!expired)
        {
            Assert.True((await system.Workers.Execute(result.Version, WorkAction.Cancel)).IsAccepted);
        }
        await store.WaitForDeletedFinalWorker(failed.Id, TimeSpan.FromSeconds(5));
        Assert.True((await system.Workers.Execute(RequiredWorker(await system.Query.Worker(failed.Id)).Version, WorkAction.Purge)).IsAccepted);
        Assert.Null(await system.Query.Worker(failed.Id));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task PushAndDisableRecurrenceShareOneRevision(bool restore, bool pushFirst)
    {
        var clock = new DeadlineClock();
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.RecurEvery(TimeSpan.FromHours(1)));
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.DeadlineClock = clock;
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle"));
        await clock.WaitForTimer(1);
        if (restore)
        {
            await system.Stop();
            store.Requeue(id);
            await system.Start();
            await clock.WaitForTimer(2);
        }
        var first = RequiredWorker(await system.Query.Worker(id));
        var disable = new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled);
        if (pushFirst)
        {
            Assert.True((await system.Workers.Execute(first.Version, WorkAction.Push)).IsAccepted);
            Assert.Equal(WorkActionStatus.Conflict, (await system.Workers.Reconfigure(first.Version, disable)).Status);
            await clock.WaitForTimer(restore ? 3 : 2);
        }
        var current = RequiredWorker(await system.Query.Worker(id));
        Assert.True((await system.Workers.Reconfigure(current.Version, disable)).IsAccepted);
        Assert.False((await system.Workers.Execute(current.Version, WorkAction.Push)).IsAccepted);
        await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromHours(2));
        var final = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(WorkerState.Completed, final.State);
        Assert.Null(final.NextRunAt);
        Assert.Equal(pushFirst ? 2 : 1, calls);
    }

    [Theory]
    [InlineData("Approve")]
    [InlineData("Withdrawn")]
    [InlineData("Expired")]
    [InlineData("Uncommitted")]
    public async Task ApprovalDeadlineCannotReverseTheWinningDecision(string winner)
    {
        var clock = new DeadlineClock();
        var calls = 0;
        var faulted = false;
        var store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (_, next, committed) =>
            {
                if (faulted || next.State == WorkerState.Suspended || winner == "Expired" ||
                    committed != (winner != "Uncommitted"))
                {
                    return;
                }
                faulted = true;
                // Cross the deadline while the reviewer still holds the lifecycle lock.
                clock.Advance(TimeSpan.FromHours(2));
                throw new TimeoutException("Review acknowledgement unavailable");
            },
        };
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.DoNotStart().RequireApproval(TimeSpan.FromHours(1)));
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.DeadlineClock = clock;
        await system.Start();
        var maker = await system.CreateSession(Identity("maker"));
        var reviewer = await system.CreateSession(Identity("checker"));
        var handle = await maker.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        await clock.WaitForTimer(1);
        var approve = new WorkerActionRequest(WorkAction.Approve, "checked");
        switch (winner)
        {
            case "Uncommitted":
                await Assert.ThrowsAsync<TimeoutException>(() => reviewer.Workers.Execute(pending.Version, approve));
                break;
            case "Expired":
                clock.Advance(TimeSpan.FromHours(2));
                break;
            case "Approve":
                Assert.True((await reviewer.Workers.Execute(pending.Version, approve)).IsAccepted);
                break;
            default:
                Assert.True((await maker.Workers.Execute(pending.Version, WorkAction.Cancel)).IsAccepted);
                break;
        }
        var expected = winner == "Approve" ? WorkerState.Queued : WorkerState.Canceled;
        await system.WaitForWorkerState(pending.Id, expected);
        var result = RequiredWorker(await system.Query.Worker(pending.Id));
        Assert.Equal(pending.Revision + 1, result.Revision);
        Assert.Equal(expected, store.Recovery[pending.Id].State);
        Assert.Equal(winner != "Expired", faulted);
        Assert.False((await reviewer.Workers.Execute(pending.Version, approve)).IsAccepted);
        var audit = Assert.Single(store.Decisions);
        Assert.Equal(pending.Suspension!.Id, audit.Request.Id);
        Assert.Equal(winner == "Uncommitted" ? "Expired" : winner, audit.Decision);
        Assert.Equal(winner is "Expired" or "Uncommitted", audit.DecidedAt >= pending.Suspension.ExpiresAt);
        Assert.Equal(0, calls);
        if (winner == "Approve")
        {
            Assert.True((await system.Workers.Execute(result.Version, WorkAction.Start)).IsAccepted);
            await system.WaitForWorkerState(result.Id, WorkerState.Completed);
            Assert.Equal(1, calls);
        }
    }
}
