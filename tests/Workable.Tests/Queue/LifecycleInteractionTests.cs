using Microsoft.Extensions.DependencyInjection;

namespace Workable.Tests;

public sealed partial class DurableQueueTests
{
    [Fact]
    public async Task CompletionRejectsCancellationWhileFinalDeleteIsPending()
    {
        var store = new InMemoryDurableQueueStore { BlockDeleteFinal = true };
        var calls = 0;
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var system = LifecycleSystem(store, async (_, _, token) =>
        {
            Interlocked.Increment(ref calls);
            running.TrySetResult();
            await release.Task.WaitAsync(token);
            return WorkExecutionResult.Success();
        }, c => c.EnableCheckpoints());
        await system.Start();
        try
        {
            var handle = await system.Queue.Enqueue("lifecycle");
            await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var before = RequiredWorker(await system.Query.Worker(RequiredWorkerId(handle)));
            release.TrySetResult();
            await store.WaitForDeleteFinalStarted(TimeSpan.FromSeconds(5));
            var cancel = await system.Workers.Execute(before.Version, WorkAction.Cancel);
            Assert.False(cancel.IsAccepted);
            Assert.Equal(WorkCompletionStatus.Completed, (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Status);
            Assert.Equal(WorkerState.Completed, RequiredWorker(await system.Query.Worker(before.Id)).State);
            store.ReleaseDeleteFinal.TrySetResult();
            await store.WaitForDeletedFinalWorker(before.Id, TimeSpan.FromSeconds(5));
            Assert.Equal(1, calls);
        }
        finally
        {
            release.TrySetResult();
            store.ReleaseDeleteFinal.TrySetResult();
        }
    }

    [Theory]
    [InlineData(WorkStartPolicy.StartAndReturnAfterAccepted)]
    [InlineData(WorkStartPolicy.StartAndReturnAfterStarted)]
    [InlineData(WorkStartPolicy.StartAndReturnAfterCompleted)]
    public async Task DurableEnqueueReturnsAtAcceptanceAndWaitersCancelIndependently(WorkStartPolicy policy)
    {
        var store = new InMemoryDurableQueueStore { HoldClaims = true };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var system = LifecycleSystem(store, async (_, _, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return WorkExecutionResult.Success();
        }, config => config.UseStart(new WorkStartConfiguration { Policy = policy }));
        await system.Start();
        var timeout = TimeSpan.FromSeconds(5);
        var handle = await system.Queue.Enqueue("lifecycle").WaitAsync(timeout);
        Assert.True(handle.QueueOutcome.IsAccepted);
        Assert.Null(await system.Query.Worker(RequiredWorkerId(handle)));
        using var caller = new CancellationTokenSource();
        var canceled = handle.WaitForCompletion(caller.Token);
        var other = handle.WaitForCompletion();
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(timeout));
        store.HoldClaims = false;
        system.Queue.NotifyDurableWorkAvailable();
        try
        {
            await entered.Task.WaitAsync(timeout);
            Assert.False(other.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.True((await other.WaitAsync(timeout)).IsCompletedSuccessfully);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(WorkerState.Pausing, false)]
    [InlineData(WorkerState.Pausing, true)]
    [InlineData(WorkerState.Paused, false)]
    [InlineData(WorkerState.Paused, true)]
    public async Task LifecycleInteractionPauseReconcilesIntentAndCleanup(WorkerState target, bool committed)
    {
        var fault = new WriteFault(target, committed);
        var store = new InMemoryDurableQueueStore { OnLifecycleWrite = fault.Observe };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var system = LifecycleSystem(store, async (_, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }

            return WorkExecutionResult.Success();
        }, _ => { });
        await system.Start();
        var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var id = RequiredWorkerId(handle);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var running = RequiredWorker(await system.Query.Worker(id));
        Assert.True((await system.Workers.Execute(running.Version, WorkAction.Pause)).IsAccepted);
        Assert.Equal(WorkCompletionStatus.Paused, (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Status);
        var intent = Assert.Single(fault.Writes, write => write.State == WorkerState.Pausing);
        var paused = Assert.Single(fault.Writes, write => write.State == WorkerState.Paused);
        Assert.Equal(intent.Generation + 1, paused.Generation);
        Assert.Equal(fault.FailedWrite!.WriteId, (target == WorkerState.Pausing ? intent : paused).WriteId);
        Assert.Equal(paused, store.Recovery[id]);
        Assert.Equal(1, calls);
        Assert.True((await system.Workers.Execute(RequiredWorker(await system.Query.Worker(id)).Version, WorkAction.Start)).IsAccepted);
        await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(3));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task LifecycleInteractionDisablingRestoredRecurrenceFinalizesWithoutAnotherCall()
    {
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.RecurEvery(TimeSpan.FromHours(1)));
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Waiting);
        await system.Stop();
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, WorkerState.Waiting);
        var restored = RequiredWorker(await system.Query.Worker(id));
        var disabled = await system.Workers.Reconfigure(restored.Version,
            new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled));
        Assert.True(disabled.IsAccepted);
        await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(3));
        await system.WaitForWorkerState(id, WorkerState.Completed);
        var final = RequiredWorker(await system.Query.Worker(id));
        Assert.Null(final.NextRunAt);
        Assert.Equal(1, final.LastIterationSequence);
        Assert.False((await system.Workers.Execute(final.Version, WorkAction.Push)).IsAccepted);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LifecycleInteractionRestoredManualRetryContinuesWithoutStartingNewWork(bool limited, bool missingDeadline)
    {
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        await using var system = LifecycleSystem(store, (context, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                context.Fail("transient", "retry once", transient: true);
            }

            return Task.FromResult(WorkExecutionResult.Success());
        }, config =>
        {
            config.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1)).DoNotStart().RetryTransientFailures(1, TimeSpan.FromSeconds(10), TimeSpan.Zero);
            if (limited)
            {
                config.LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                    limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
            }
        });
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Queued);
        Assert.True((await system.Workers.Execute(RequiredWorker(await system.Query.Worker(id)).Version, WorkAction.Start)).IsAccepted);
        await system.WaitForWorkerState(id, WorkerState.Retrying);
        await system.Stop();
        var saved = store.Recovery[id];
        Assert.Equal(1, saved.Retry);
        store.CapacityAvailable = !limited;
        store.Recovery[id] = saved with { DueAt = missingDeadline ? null : DateTimeOffset.UtcNow.AddSeconds(-1) };
        store.Requeue(id);
        await system.Start();
        if (limited)
        {
            await store.ReservationDenied.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, calls);
            Assert.Equal(1, store.Recovery[id].Retry);
            store.CapacityAvailable = true;
        }

        var fresh = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(fresh, WorkerState.Queued);
        await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(3));
        await system.WaitForWorkerState(id, WorkerState.Completed);
        Assert.Equal(2, RequiredWorker(await system.Query.Worker(id)).LastIterationSequence);
        Assert.Equal(2, calls);
        Assert.Equal(WorkerState.Queued, RequiredWorker(await system.Query.Worker(fresh)).State);
    }

    [Theory]
    [InlineData(WorkerState.Pausing, WorkerState.Paused)]
    [InlineData(WorkerState.Completed, WorkerState.Completed)]
    [InlineData(WorkerState.Waiting, WorkerState.Completed)]
    public async Task LifecycleInteractionCommittedIntentSurvivesHandoffBeforeCleanup(WorkerState saved, WorkerState expected)
    {
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.DoNotStart());
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Queued);
        await system.Stop();
        store.Recovery[id] = new WorkRecovery(Generation: 1, State: saved, Iteration: 1,
            Configuration: saved == WorkerState.Waiting
                ? new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled)
                : null);
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, expected);
        if (expected == WorkerState.Paused)
        {
            Assert.Equal(WorkerState.Paused, store.Recovery[id].State);
            Assert.DoesNotContain(id, store.DeletedFinalWorkers);
            var paused = RequiredWorker(await system.Query.Worker(id));
            Assert.True((await system.Workers.Execute(paused.Version, WorkAction.Start)).IsAccepted);
        }

        await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(3));
        Assert.Equal(expected == WorkerState.Paused ? 1 : 0, calls);
    }

    [Fact]
    public async Task LifecycleInteractionRestoredCancellationReleasesAdmissionCapacity()
    {
        var store = new InMemoryDurableQueueStore();
        await using var system = new ServiceCollection()
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddWorkableSystem(builder =>
            {
                builder.UseCapacity(new WorkSystemCapacityConfiguration { MaximumWorkers = 1 });
                builder.AddWork(WorkDefinition.Create("manual"),
                    (_, _, _) => throw new InvalidOperationException("Manual work must not run."),
                    config => config.QueueDurably().DoNotStart().ConfigureRetention(maximumFinalWorkers: 1));
            })
            .BuildServiceProvider().GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("manual"));
        await system.WaitForWorkerState(id, WorkerState.Queued);
        await system.Stop();
        // The previous owner committed cancellation but did not delete the queue row.
        store.Recovery[id] = new WorkRecovery(Generation: 1, State: WorkerState.Canceled);
        store.Requeue(id);
        await system.Start();
        await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(3));
        var next = await system.Queue.Enqueue("manual");
        Assert.True(next.QueueOutcome.IsAccepted);
        await system.WaitForWorkerState(RequiredWorkerId(next), WorkerState.Queued);
        Assert.Equal(WorkerState.Canceled, RequiredWorker(await system.Query.Worker(id)).State);
        Assert.False((await system.Queue.Enqueue("manual")).QueueOutcome.IsAccepted);
        var queued = RequiredWorker(await system.Query.Worker(RequiredWorkerId(next)));
        Assert.True((await system.Workers.Execute(queued.Version, WorkAction.Cancel)).IsAccepted);
        await TestEventually.Until(async () => await system.Query.Worker(id) is null,
            "Restored cancellations must participate in final-worker retention.");
        Assert.Equal(WorkerState.Canceled, RequiredWorker(await system.Query.Worker(queued.Id)).State);
    }
}
