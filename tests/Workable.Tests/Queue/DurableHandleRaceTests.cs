namespace Workable.Tests;

public sealed partial class DurableQueueTests
{
    [Fact]
    public async Task PublicationBetweenLookupAndSubscriptionCannotStrandTheWait()
    {
        var coordinator = CreateCoordinator(new InMemoryDurableQueueStore(), (_, _) => Task.CompletedTask);
        var id = WorkerId.New();
        var work = new RegisteredWork(WorkDefinition.Create("manual"), _ => throw new InvalidOperationException(), []);
        var worker = new WorkerRecord(id, work, WorkInput.Empty, WorkerOptions.Default, WorkConfiguration.Default,
            Identity("maker"), WorkerState.Queued, false, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        WorkerRecord? published = null;
        var handle = coordinator.CreateHandle(WorkQueueOutcome.Accepted(id), _ =>
        {
            var snapshot = published;
            if (snapshot is null)
            {
                // The first lookup saw no record. The reader publishes before the caller registers.
                published = worker;
                coordinator.SignalAccepted(worker);
            }
            return snapshot;
        });

        var waiting = handle.WaitForCompletion();
        Assert.False(waiting.IsCompleted);
        Assert.Equal(0, coordinator.Diagnostics.AcceptedWaiterCount);
        Assert.True(worker.RequestPause(worker.Revision).IsAccepted);
        worker.SignalCurrentCompletion();
        var completion = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkCompletionStatus.Paused, completion.Status);
        Assert.Equal(id, completion.Worker!.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAlreadyDeliveredToHandleWinsEvenIfWorkerFinishesBeforeCleanup(bool finishBeforeCleanup)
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
        }, _ => { });
        await system.Start();
        var timeout = TimeSpan.FromSeconds(5);
        var handle = await system.Queue.Enqueue("lifecycle");
        using var caller = new CancellationTokenSource();
        var gate = new HoldFirstContinuation();
        var canceled = gate.Capture(() => handle.WaitForCompletion(caller.Token));
        caller.Cancel();
        var resume = await gate.Posted.Task.WaitAsync(timeout);
        Assert.False(canceled.IsCompleted);
        Assert.Equal(1, system.Diagnostics.Durability.AcceptedWaiterCount);

        // A new caller subscribes while the first caller's cancellation cleanup is pending.
        var survivor = handle.WaitForCompletion();
        store.HoldClaims = false;
        system.Queue.NotifyDurableWorkAvailable();
        try
        {
            await entered.Task.WaitAsync(timeout);
            Assert.Equal(0, system.Diagnostics.Durability.AcceptedWaiterCount);
            using var afterPublication = new CancellationTokenSource();
            var late = handle.WaitForCompletion(afterPublication.Token);
            afterPublication.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late.WaitAsync(timeout));
            Assert.False(survivor.IsCompleted);
            if (finishBeforeCleanup)
            {
                // The inverse ordering also preserves the outcome that won the wait.
                using var lateCancellation = new CancellationTokenSource();
                var completionGate = new HoldFirstContinuation();
                var completedFirst = completionGate.Capture(() => handle.WaitForCompletion(lateCancellation.Token));
                release.TrySetResult();
                Assert.True((await survivor.WaitAsync(timeout)).IsCompletedSuccessfully);
                var finish = await completionGate.Posted.Task.WaitAsync(timeout);
                lateCancellation.Cancel();
                finish();
                Assert.True((await completedFirst.WaitAsync(timeout)).IsCompletedSuccessfully);
            }
            resume();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(timeout));
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        finally
        {
            release.TrySetResult();
        }
        var completion = await survivor.WaitAsync(timeout);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(handle.WorkerId, completion.Worker!.Id);
        Assert.Equal(1, calls);
        Assert.Equal(0, system.Diagnostics.Durability.AcceptedWaiterCount);
    }

    [Fact]
    public async Task LastCanceledWaitUnsubscribesAndLaterCallerCanStillObserveCompletion()
    {
        var store = new InMemoryDurableQueueStore { HoldClaims = true };
        var calls = 0;
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, _ => { });
        await system.Start();
        var handle = await system.Queue.Enqueue("lifecycle");
        var timeout = TimeSpan.FromSeconds(5);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var a = handle.WaitForCompletion(first.Token);
        var b = handle.WaitForCompletion(second.Token);
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.WaitAsync(timeout));
        Assert.Equal(1, system.Diagnostics.Durability.AcceptedWaiterCount);
        second.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.WaitAsync(timeout));
        Assert.Equal(0, system.Diagnostics.Durability.AcceptedWaiterCount);
        Assert.Equal(0, calls);

        using var third = new CancellationTokenSource();
        var renewed = handle.WaitForCompletion(third.Token);
        Assert.Equal(1, system.Diagnostics.Durability.AcceptedWaiterCount);
        store.HoldClaims = false;
        system.Queue.NotifyDurableWorkAvailable();
        Assert.True((await renewed.WaitAsync(timeout)).IsCompletedSuccessfully);
        third.Cancel();
        Assert.True(renewed.IsCompletedSuccessfully);
        Assert.Equal(0, system.Diagnostics.Durability.AcceptedWaiterCount);
        Assert.Equal(1, calls);
    }
}
