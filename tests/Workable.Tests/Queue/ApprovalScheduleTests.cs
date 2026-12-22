using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class DurableQueueTests
{
    [Fact]
    public async Task RemoteCancellationWinsOverInFlightReviewAndASecondManualAttempt()
    {
        var child = new WorkflowProvenance(WorkflowRunId.New(), "workflow", "review");
        var gate = new ScheduleGate();
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new InMemoryDurableQueueStore
        {
            ClaimedChild = child,
            ApprovalWriteBoundary = async (audit, committed) =>
            {
                if (committed || audit.Decision != "Approve") return;
                await gate.Hold();
                throw new WorkflowPersistenceConflictException(child.RunId) { CanceledChild = audit.WorkerId };
            },
        };
        var calls = 0;
        await using var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.RequireApproval());
        Assert.IsType<InMemoryWorkSystem>(system).WorkerOperations.SetWorkflowClaimInspector(
            (_, _, _, _, _, _) => ValueTask.FromResult(canceled.Task.IsCompleted
                ? WorkflowClaimStatus.ParentCanceled : WorkflowClaimStatus.Compatible));
        await system.Start();
        var maker = await system.CreateSession(Identity("maker"));
        var reviewer = await system.CreateSession(Identity("checker"));
        var handle = await maker.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        var request = new WorkerActionRequest(WorkAction.Approve, "checked");
        var review = reviewer.Workers.Execute(pending.Version, request);
        await gate.Entered;
        canceled.SetResult();
        gate.Release();
        Assert.False((await review).IsAccepted);
        Assert.False((await reviewer.Workers.Execute(pending.Version, request)).IsAccepted);
        await TestEventually.Until(async () => (await system.Query.Worker(pending.Id))?.State == WorkerState.Canceled,
            timeout: TimeSpan.FromSeconds(12));
        var audit = Assert.Single(await reviewer.Workers.ApprovalHistory(pending.Id));
        Assert.Equal("Withdrawn", audit.Decision);
        Assert.Equal(pending.Suspension!.Id, audit.Request.Id);
        Assert.Equal(0, calls);
    }

    public static IEnumerable<object[]> ApprovalSchedules() =>
        from review in new[] { WorkAction.Approve, WorkAction.Reject }
        from expiryFirst in new[] { false, true }
        from committed in new[] { false, true }
        select new object[] { review, expiryFirst, committed };

    [Theory]
    [MemberData(nameof(ApprovalSchedules))]
    public async Task GeneratedApprovalSchedulesSettleExactlyOneDecision(
        WorkAction review, bool expiryFirst, bool committed)
    {
        var clock = new DeadlineClock();
        var gate = new ScheduleGate();
        var calls = 0;
        var decision = expiryFirst ? "Expired" : review.ToString();
        var store = new InMemoryDurableQueueStore
        {
            ApprovalWriteBoundary = (audit, saved) => saved == committed && audit.Decision == decision
                ? gate.Hold() : Task.CompletedTask,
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
        var request = new WorkerActionRequest(review, "checked");
        var expected = decision == "Approve" ? WorkerState.Queued : WorkerState.Canceled;
        Task<WorkActionOutcome> action;
        try
        {
            if (expiryFirst)
            {
                clock.Advance(TimeSpan.FromHours(2));
                await gate.Entered;
                action = reviewer.Workers.Execute(pending.Version, request);
            }
            else
            {
                action = reviewer.Workers.Execute(pending.Version, request);
                await gate.Entered;
                clock.Advance(TimeSpan.FromHours(2));
            }

            Assert.False(action.IsCompleted);
            Assert.Equal(0, calls);
            Assert.Equal(WorkerState.Suspended, (await system.Query.Worker(pending.Id))!.State);
            Assert.Equal(committed ? expected : WorkerState.Suspended, store.Recovery[pending.Id].State);
            Assert.Equal(committed ? 1 : 0, store.Decisions.Count);
        }
        finally
        {
            gate.Release();
        }
        Assert.Equal(!expiryFirst, (await action.WaitAsync(TimeSpan.FromSeconds(5))).IsAccepted);
        await system.WaitForWorkerState(pending.Id, expected);
        Assert.False((await reviewer.Workers.Execute(pending.Version, request)).IsAccepted);
        var final = (await system.Query.Worker(pending.Id))!;
        Assert.Equal(pending.Revision + 1, final.Revision);
        Assert.Equal(expected, store.Recovery[pending.Id].State);
        var audit = Assert.Single(store.Decisions);
        Assert.Equal(decision, audit.Decision);
        Assert.Equal(pending.Suspension!.Id, audit.Request.Id);
        Assert.Equal(expiryFirst, audit.DecidedAt >= pending.Suspension.ExpiresAt);
        if (expected == WorkerState.Queued)
        {
            Assert.True((await system.Workers.Execute(final.Version, WorkAction.Start)).IsAccepted);
            await system.WaitForWorkerState(pending.Id, WorkerState.Completed);
        }
        Assert.Equal(expected == WorkerState.Queued ? 1 : 0, calls);
    }
}
