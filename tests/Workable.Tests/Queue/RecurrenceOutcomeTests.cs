using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class DurableQueueTests
{
    public static TheoryData<string> RecurrenceHistories
        => new(WorkerSequences.RecurrenceWaits(3));

    [Fact]
    public void StopCorpusCoversBothOutcomesAcrossHandoffAndSuccessResets()
    {
        var histories = WorkerSequences.RecurrenceWaits(3).ToHashSet();
        foreach (var prefix in new[] { "", "S", "SR" })
        {
            foreach (var suffix in new[] { "F", "S", "FR", "SR", "FS", "FSR", "FRS", "FRSR" })
                Assert.Contains(prefix + suffix, histories);
        }
        Assert.DoesNotContain("FRF", histories); // A second failure opens the circuit before a wait.
    }

    [Theory]
    [MemberData(nameof(RecurrenceHistories))]
    public async Task DisablingRecurrencePreservesTheLastSettledOutcome(string history)
    {
        // F/S settle an iteration, R transfers the waiting worker to a new lifetime.
        var outcomes = history.Replace("R", "");
        var clock = new DeadlineClock();
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            var index = Interlocked.Increment(ref calls) - 1;
            return Task.FromResult(outcomes[index] == 'F'
                ? WorkExecutionResult.Failure([WorkMessage.Error("iteration", "Failed")])
                : WorkExecutionResult.Success());
        }, c => c.UseRecurrence(WorkRecurrenceConfiguration.Every(TimeSpan.FromSeconds(10)) with
        {
            ContinueAfterFailure = true, CircuitBreakerFailureThreshold = 2,
        }));
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.DeadlineClock = clock;
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle"));
        var model = new WorkerModel().Step(Command.QueueRecurring).Next;
        var timers = 0;
        foreach (var action in history)
        {
            if (action == 'R')
            {
                await system.Stop();
                store.Requeue(id);
                await system.Start();
            }
            else
            {
                if (model.State == WorkerState.Waiting)
                {
                    var waiting = RequiredWorker(await system.Query.Worker(id));
                    Assert.True((await system.Workers.Execute(waiting.Version, WorkAction.Push)).IsAccepted);
                    model = model.Step(Command.Push).Next;
                }
                model = model.Step(action == 'F' ? Command.Fail : Command.Succeed).Next;
            }
            await clock.WaitForTimer(++timers);
            await system.WaitForWorkerState(id, WorkerState.Waiting);
            Assert.Equal(model.Calls, calls);
            Assert.Equal(model.Failures, store.Recovery[id].Failures);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(10), store.Recovery[id].DueAt);
        }

        model = model.Step(Command.DisableRecurrence).Next;
        var failed = model.State == WorkerState.Failed;
        await using var failures = system.Events.Subscribe(new WorkEventFilter(EventType: "worker.failed"));
        await using var completions = system.Events.Subscribe(new WorkEventFilter(EventType: "worker.completed"));
        var before = RequiredWorker(await system.Query.Worker(id));
        var outcome = await system.Workers.Reconfigure(before.Version,
            new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled));
        Assert.True(outcome.IsAccepted);
        if (history.EndsWith('R'))
        {
            Assert.Equal(model.State, outcome.Worker!.State);
            var saved = store.Recovery[id];
            Assert.Equal(model.State, saved.State);
            Assert.Null(saved.DueAt);
            Assert.Equal(model.Iteration, saved.Iteration);
            Assert.Equal(outcome.Worker.Revision, saved.Revision);
        }
        await system.WaitForWorkerState(id, model.State!.Value);
        if (failed)
        {
            await store.WaitForRetainedFailedWorker(id, TimeSpan.FromSeconds(3));
            Assert.DoesNotContain(id, store.DeletedFinalWorkers);
        }
        else
        {
            await store.WaitForDeletedFinalWorker(id, TimeSpan.FromSeconds(3));
            Assert.DoesNotContain(id, store.RetainedFailedWorkers);
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        var final = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(model.State, final.State);
        Assert.Null(final.NextRunAt);
        Assert.Equal(model.Iteration, final.LastIterationSequence);
        Assert.Equal(model.Calls, calls);
        Assert.Equal(failed ? 1 : 0, ((IWorkEventSubscriptionDiagnostics)failures).GetDiagnosticsSnapshot().AcceptedEventCount);
        Assert.Equal(failed ? 0 : 1, ((IWorkEventSubscriptionDiagnostics)completions).GetDiagnosticsSnapshot().AcceptedEventCount);
    }
}
