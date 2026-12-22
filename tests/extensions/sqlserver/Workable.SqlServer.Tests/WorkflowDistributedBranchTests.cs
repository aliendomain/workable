using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    public enum BranchSchedule { Local, Remote, OpenClaims, Recover, DuringDispatch, Retry, StaleCancel, SplitLeaves, LeaseHandoff }

    public static IEnumerable<object[]> DistributedBranchOrders() =>
        from schedule in Enum.GetValues<BranchSchedule>()
        from first in new[] { "left", "right" }
        select new object[] { schedule, first };

    [Theory]
    [MemberData(nameof(DistributedBranchOrders))]
    public async Task GeneratedDistributedBranchesPreserveProgress(BranchSchedule schedule, string first)
    {
        var last = first == "left" ? "right" : "left";
        var calls = new ConcurrentQueue<(string Input, WorkerId Id, string Host)>();
        var dispatch = new ScheduleGate();
        var leafWrites = new[] { new ScheduleGate(), new ScheduleGate(), new ScheduleGate() };
        var width = schedule == BranchSchedule.SplitLeaves ? 3 : 2;
        ServiceProvider Host(string owner) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", builder =>
            {
                builder.RequireAuthorization(false);
                var source = WorkDefinition.Create("source");
                var publish = WorkDefinition.Create("publish");
                builder.AddWork(source, (context, input, _) =>
                {
                    var key = input!.ToValue<string>()!;
                    calls.Enqueue((key, context.WorkerId, owner));
                    if (schedule == BranchSchedule.Retry && key == last && calls.Count(c => c.Input == key) == 1)
                        return Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error("retry", key)]));
                    return Task.FromResult(WorkExecutionResult.Success(WorkOutput.FromValue(Enumerable.Range(0, key == first ? width : 2).Select(i => key + "-" + i).ToArray())));
                }, c => c.QueueDurably().RequireApproval());
                builder.AddWork(publish, (context, input, _) =>
                {
                    calls.Enqueue((input!.ToValue<string>()!, context.WorkerId, owner));
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably());

                void Branch(IWorkflowBuilder plan, string side)
                {
                    var batch = plan.DispatchWork<string[]>(side + "-input", source, WorkInput.FromValue(side));
                    plan.Join(side + "-ready").DispatchEach(side + "-publish", batch, publish, x => x);
                }
                builder.AddWorkflow(WorkflowDefinition.Create("distributed", coordination: WorkflowCoordinationConfiguration.Durable),
                    plan => plan.RunParallel("parallel", p => p.Branch("left", b => Branch(b, "left"))
                            .Branch("right", b => Branch(b, "right")))
                        .Join("outer").DispatchWork("finish", publish, WorkInput.FromValue("finish")));
            }).BuildServiceProvider();

        await using var db = await this.OpenConnection();
        await using var third = Host("third");
        Store(third).YieldNextClaim = true;
        // This host starts before the parent exists, so it has no cached workflow.
        if (schedule is BranchSchedule.Remote or BranchSchedule.OpenClaims or BranchSchedule.SplitLeaves or BranchSchedule.LeaseHandoff)
            await SystemOf(third).Start();
        await using var seed = Host("seed");
        await using var one = Host("one");
        await using var two = Host("two");
        var owners = new Dictionary<string, ServiceProvider>();
        var ids = new Dictionary<string, WorkerId>();
        Task<WorkflowRunPersistenceRecord> Row() => ScheduleRow(Store(seed));
        static IReadOnlyList<WorkerId> Children(WorkflowRunPersistenceRecord row, string step)
            => row.Steps.Single(s => s.Name == step).WorkerIds;
        static void AllowClaims(ServiceProvider host)
        {
            var store = Store(host);
            store.ClaimOne = store.YieldToSecondHost = false;
            store.YieldNextClaim = false;
            SystemOf(host).Queue.NotifyDurableWorkAvailable();
        }

        async Task Act(string side, WorkAction action)
        {
            var system = SystemOf(owners[side]);
            var worker = (await system.Query.Worker(ids[side]))!;
            var reviewer = await system.CreateSession(Reviewer("checker"));
            var outcome = await reviewer.Workers.Execute(worker.Version,
                new WorkerActionRequest(action, action == WorkAction.Approve ? "approved" : null));
            Assert.True(outcome.IsAccepted);
        }

        try
        {
            await SystemOf(seed).Start();
            var started = await seed.GetRequiredService<IWorkflowCommandDispatcher>().Start(
                "races", "distributed", WorkflowBlockers.Maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            var run = started.RunId!.Value;
            await TestEventually.Until(async () =>
            {
                var row = await Row();
                return row.Status == WorkflowRunStatus.Blocked &&
                    row.Steps.Count(s => s.Name.EndsWith("-input", StringComparison.Ordinal) && s.WorkerIds.Count == 1) == 2;
            });
            var initial = await Row();
            foreach (var side in new[] { first, last })
            {
                ids[side] = Assert.Single(Children(initial, side + "-input"));
                await WaitForWorkerState(SystemOf(seed), ids[side], WorkerState.Suspended);
            }
            await SystemOf(seed).Stop();
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            foreach (var owner in new[] { one, two })
            {
                Store(owner).ClaimOne = Store(owner).YieldToSecondHost = true;
                var system = SystemOf(owner);
                await system.Start();
                await TestEventually.Until(async () => await system.Query.Worker(ids[first]) is not null ||
                    await system.Query.Worker(ids[last]) is not null);
                owners.Add(await system.Query.Worker(ids[first]) is null ? last : first, owner);
            }

            var active = owners[first];
            var peer = owners[last];
            if (schedule == BranchSchedule.DuringDispatch)
                Store(active).BeforeDispatch = () => dispatch.Hold();
            if (schedule == BranchSchedule.Retry)
            {
                await Act(last, WorkAction.Approve);
                await WaitForWorkerState(SystemOf(peer), ids[last], WorkerState.Failed);
            }
            await Act(first, WorkAction.Approve);
            if (schedule == BranchSchedule.DuringDispatch)
            {
                await dispatch.Entered;
                await Act(last, WorkAction.Approve);
                await TestEventually.Until(async () => (await Row()).ChildReceipts.Count == 2, "Lost the peer receipt during dispatch.");
                dispatch.Release();
            }

            var partial = await TestEventually.UntilNotNull(async () =>
            {
                var row = await Row();
                return Children(row, first + "-publish").Count == width ? row : null;
            }, "The first branch did not fan out.");
            var expanded = Children(partial, first + "-publish");
            Assert.Empty(Children(partial, "finish"));
            if (schedule != BranchSchedule.DuringDispatch)
            {
                Assert.Empty(Children(partial, last + "-publish"));
                Assert.Equal(ids[first], Assert.Single(partial.ChildReceipts).WorkerId);
            }
            if (schedule == BranchSchedule.Recover)
            {
                await SystemOf(active).Stop();
                await SystemOf(peer).Stop();
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
                Store(third).YieldNextClaim = false;
                await SystemOf(third).Start();
                active = owners[last] = third;
                await WaitForWorkerState(SystemOf(third), ids[last], WorkerState.Suspended);
            }
            if (schedule == BranchSchedule.StaleCancel)
            {
                await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() =>
                    ExecuteWorkflowAction(SystemOf(peer), run, "Cancel"));
                Assert.Null(WorkflowStatus(SystemOf(peer), run));
                Assert.Equal(WorkerState.Suspended, (await SystemOf(peer).Query.Worker(ids[last]))!.State);
                Assert.Empty(await SystemOf(peer).Workers.ApprovalHistory(ids[last]));
                Assert.Equal(expanded, Children(await Row(), first + "-publish"));
            }

            if (schedule == BranchSchedule.SplitLeaves)
            {
                var claimants = new[] { active, peer, third };
                for (var i = 0; i < claimants.Length; i++)
                {
                    var store = Store(claimants[i]);
                    var gate = leafWrites[i];
                    store.WorkflowWriteBoundary = (row, saved) =>
                        !saved && row.ReceiptLeases.Any(l => expanded.Contains(l.WorkerId)) ? gate.Hold() : Task.CompletedTask;
                    store.ClaimOne = store.YieldToSecondHost = true;
                    store.YieldNextClaim = false;
                    SystemOf(claimants[i]).Queue.NotifyDurableWorkAvailable();
                }
                await Task.WhenAll(leafWrites.Select(g => g.Entered));
                Assert.Equal(3, calls.Where(c => expanded.Contains(c.Id)).Select(c => c.Host).Distinct().Count());
                Assert.Single((await Row()).ChildReceipts);
                foreach (var gate in leafWrites) gate.Release();
            }
            if (schedule is BranchSchedule.Remote or BranchSchedule.OpenClaims) AllowClaims(third);
            if (schedule != BranchSchedule.Remote) AllowClaims(active);
            if (schedule == BranchSchedule.OpenClaims) AllowClaims(peer);
            if (schedule != BranchSchedule.DuringDispatch)
            {
                await TestEventually.Until(async () => (await Row()).ChildReceipts.Count(r => expanded.Contains(r.WorkerId)) == width,
                    "A branch output was cleaned up without a receipt.");
                Assert.Empty(Children(await Row(), "finish"));
                if (schedule == BranchSchedule.LeaseHandoff)
                {
                    Store(active).YieldNextClaim = true;
                    Store(peer).WorkflowWriteBoundary = (row, saved) =>
                        !saved && row.ReceiptLeases.Any(l => l.WorkerId == ids[last]) ? dispatch.Hold() : Task.CompletedTask;
                }
                await Act(last, schedule == BranchSchedule.Retry ? WorkAction.Start : WorkAction.Approve);
                if (schedule == BranchSchedule.LeaseHandoff)
                {
                    await dispatch.Entered;
                    await Execute(db, $"UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET()) WHERE WorkerId = '{ids[last].Value:D}';");
                    Store(third).ClaimOne = Store(third).YieldToSecondHost = true;
                    Store(third).YieldNextClaim = false;
                    SystemOf(third).Queue.NotifyDurableWorkAvailable();
                    await TestEventually.Until(async () => (await Row()).ChildReceipts.Any(r => r.WorkerId == ids[last]));
                    dispatch.Release();
                    await TestEventually.Until(() => WorkflowStatus(SystemOf(peer), run) is null);
                    AllowClaims(active);
                }
            }

            if (schedule == BranchSchedule.Remote)
            {
                // Only the dispatching host receives the local wake-up. Notify the
                // other host at each observed commit instead of waiting for polling.
                foreach (var step in new[] { last + "-publish", "finish" })
                {
                    await TestEventually.Until(async () => Children(await Row(), step).Count > 0, $"Missing {step} dispatch.");
                    SystemOf(third).Queue.NotifyDurableWorkAvailable();
                }
            }
            await TestEventually.Until(async () => (await Row()).Status == WorkflowRunStatus.Completed, "The outer join stalled.");
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            var final = await Row();
            Assert.Equal(WorkflowRunStatus.Completed, final.Status);
            Assert.Equal(expanded, Children(final, first + "-publish"));
            Assert.All(final.Steps, step => Assert.Equal(WorkflowStepRunStatus.Completed, step.Status));
            Assert.Equal(5 + width, final.ChildReceipts.Count);
            Assert.Equal(5 + width, final.ChildReceipts.Select(r => r.WorkerId).Distinct().Count());
            foreach (var side in new[] { first, last })
            {
                var attempts = calls.Where(c => c.Input == side).ToArray();
                Assert.Equal((schedule is BranchSchedule.Retry or BranchSchedule.LeaseHandoff) && side == last ? 2 : 1, attempts.Length);
                if (schedule == BranchSchedule.LeaseHandoff && side == last) Assert.Equal("third", attempts[1].Host);
                Assert.All(attempts, call => Assert.Equal(ids[side], call.Id));
                var children = Children(final, side + "-publish");
                Assert.Equal(side == first ? width : 2, children.Count);
                for (var i = 0; i < children.Count; i++)
                {
                    var call = Assert.Single(calls, c => c.Input == side + "-" + i);
                    Assert.Equal(children[i], call.Id);
                    if (schedule == BranchSchedule.Remote) Assert.Equal("third", call.Host);
                }
                Assert.Equal("Approve", Assert.Single(await SystemOf(active).Workers.ApprovalHistory(ids[side])).Decision);
            }
            Assert.Equal(Assert.Single(Children(final, "finish")), Assert.Single(calls, c => c.Input == "finish").Id);
            Assert.Equal(5 + width + (schedule is BranchSchedule.Retry or BranchSchedule.LeaseHandoff ? 1 : 0), calls.Count);
        }
        finally
        {
            dispatch.Release();
            foreach (var gate in leafWrites) gate.Release();
            foreach (var host in new[] { one, two, third, seed })
                if (SystemOf(host).State == WorkSystemState.Started) await SystemOf(host).Stop();
        }
    }
}
