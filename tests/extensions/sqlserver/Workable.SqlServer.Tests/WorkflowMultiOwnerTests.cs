using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Theory]
    [InlineData("left")]
    [InlineData("right")]
    public async Task RunningJoinFollowsSiblingCleanupOnAnotherOwner(string first)
    {
        var gates = new Dictionary<string, ScheduleGate> { ["left"] = new(), ["right"] = new() };
        var calls = new ConcurrentQueue<(string Name, WorkerId Worker)>();
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused).AddWorkableSystem("races", b =>
        {
            b.RequireAuthorization(false);
            var item = WorkDefinition.Create("item");
            b.AddWork(item, async (context, input, token) =>
            {
                var name = input!.ToValue<string>()!;
                calls.Enqueue((name, context.WorkerId));
                if (gates.TryGetValue(name, out var gate)) await gate.Hold(token);
                return WorkExecutionResult.Success();
            }, c => c.QueueDurably());
            b.AddWorkflow(WorkflowDefinition.Create("active", coordination: WorkflowCoordinationConfiguration.Durable),
                plan => plan.DispatchWork("left", item, WorkInput.FromValue("left"))
                    .DispatchWork("right", item, WorkInput.FromValue("right"))
                    .Join("both").DispatchWork("send", item, WorkInput.FromValue("send")));
        }).BuildServiceProvider();
        await using var db = await this.OpenConnection();
        await using var seed = Host();
        Store(seed).YieldNextClaim = true;
        var original = SystemOf(seed);
        await original.Start();
        var started = await seed.GetRequiredService<IWorkflowCommandDispatcher>().Start(
            "races", "active", WorkflowBlockers.Maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        var run = started.RunId!.Value;
        await TestEventually.Until(async () =>
            (await ScheduleRow(Store(seed))).Steps.Single(s => s.Name == "both").WorkerIds.Count == 2);
        await original.Stop();
        var initial = await ScheduleRow(Store(seed));
        Assert.Equal(WorkflowRunStatus.Running, initial.Status);
        Assert.Empty(calls);

        await using var one = Host();
        await using var two = Host();
        var hosts = new[] { one, two };
        try
        {
            foreach (var host in hosts)
            {
                Store(host).ClaimOne = Store(host).YieldToSecondHost = true;
                await SystemOf(host).Start();
            }
            await Task.WhenAll(gates.Values.Select(g => g.Entered));
            var last = first == "left" ? "right" : "left";
            var lastId = Assert.Single(initial.Steps.Single(s => s.Name == last).WorkerIds);
            var finishing = await SystemOf(one).Query.Worker(lastId) is null ? two : one;
            Store(finishing).YieldToSecondHost = Store(finishing).YieldNextClaim = false;
            gates[first].Release();
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 1);
            await TestEventually.Until(async () =>
                (await ScheduleRow(Store(one))).Steps.Single(s => s.Name == "both").WorkerIds.Count == 1,
                "The first owner did not checkpoint the remaining join worker.");
            var partial = await ScheduleRow(Store(one));
            Assert.Equal(first, Assert.Single(partial.ChildReceipts).StepName);
            Assert.Empty(partial.Steps.Single(s => s.Name == "send").WorkerIds);
            gates[last].Release();
            await TestEventually.Until(async () => (await ScheduleRow(Store(one))).Status != WorkflowRunStatus.Running ||
                WorkflowStatus(SystemOf(finishing), run) is null, "The running join stalled.");
            var final = await ScheduleRow(Store(one));
            Assert.Equal(WorkflowRunStatus.Completed, final.Status);
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(3, calls.Count);
            Assert.Equal(3, final.ChildReceipts.Count);
            Assert.Equal("Completed", WorkflowStatus(SystemOf(finishing), run));
            foreach (var (name, id) in calls)
                Assert.Equal(id, Assert.Single(final.Steps.Single(s => s.Name == name).WorkerIds));
        }
        finally
        {
            foreach (var gate in gates.Values) gate.Release();
            foreach (var host in hosts) await SystemOf(host).Stop();
        }
    }

    private static async Task StopStartedSystems(IEnumerable<IWorkSystem> systems)
    {
        foreach (var system in systems.Where(s => s.State == WorkSystemState.Started))
            await system.Stop();
    }

    private static IWorkSystem SystemOf(ServiceProvider provider) => provider.GetRequiredService<IWorkSystemRegistry>().Default;

    private static FaultingSqlLifecycleStore Store(ServiceProvider provider) =>
        Assert.IsType<FaultingSqlLifecycleStore>(provider.GetRequiredService<IWorkPersistenceStore>());

    public enum OwnerSchedule { Live, LostAcknowledgment, LateAcknowledgment, RecoverJoin, CancelDuringExpansion, ReplaceLease }

    public static IEnumerable<object[]> OwnerSchedules() =>
        from schedule in Enum.GetValues<OwnerSchedule>()
        from first in new[] { 0, 1 }
        select new object[] { schedule, first };

    [Theory]
    [MemberData(nameof(OwnerSchedules))]
    public async Task GeneratedSiblingOwnersPreserveProgress(OwnerSchedule schedule, int first)
    {
        var calls = new ConcurrentQueue<(string Input, WorkerId Id)>();
        void Register(IWorkSystemBuilder builder)
        {
            builder.RequireAuthorization(false);
            var batch = WorkDefinition.Create("batch");
            var item = WorkDefinition.Create("item");
            var send = WorkDefinition.Create("send");
            builder.AddWork(batch, (context, _, _) =>
            {
                calls.Enqueue(("batch", context.WorkerId));
                return Task.FromResult(WorkExecutionResult.Success(WorkOutput.FromValue(new[] { "a", "b" })));
            }, c => c.QueueDurably());
            builder.AddWork(item, (context, input, _) =>
            {
                var key = input!.ToValue<string>()!;
                calls.Enqueue((key, context.WorkerId));
                return Task.FromResult(WorkExecutionResult.Success(WorkOutput.FromValue(new[] { "send-" + key })));
            }, c => c.QueueDurably().RequireApproval());
            builder.AddWork(send, (context, input, _) =>
            {
                calls.Enqueue((input!.ToValue<string>()!, context.WorkerId));
                return Task.FromResult(WorkExecutionResult.Success());
            }, c => c.QueueDurably());
            builder.AddWorkflow(WorkflowDefinition.Create("split", coordination: WorkflowCoordinationConfiguration.Durable),
                plan =>
                {
                    var source = plan.DispatchWork<string[]>("batch", batch);
                    var outputs = plan.DispatchEach("items", source, item, x => x).Outputs<string[]>();
                    plan.Join("ready").DispatchEach("send", outputs, send, x => x);
                });
        }

        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", Register).BuildServiceProvider();
        await using var db = await this.OpenConnection();
        Task<int> QueueCount() => Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;");
        await using var seed = Host();
        var original = SystemOf(seed);
        await original.Start();
        var started = await seed.GetRequiredService<IWorkflowCommandDispatcher>().Start(
            "races", "split", WorkflowBlockers.Maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        var run = started.RunId!.Value;
        await TestEventually.Until(() => WorkflowStatus(original, run) == "Blocked");
        var ids = WorkflowStepWorkerIds(original, run, "items").ToArray();
        Assert.Equal(2, ids.Length);
        foreach (var id in ids) await WaitForWorkerState(original, id, WorkerState.Suspended);
        await TestEventually.Until(async () => (await ScheduleRow(Store(seed))).Status == WorkflowRunStatus.Blocked);
        await original.Stop();
        await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
        Assert.Equal(2, await QueueCount());

        await using var left = Host();
        await using var right = Host();
        await using var replacement = Host();
        var hosts = new[] { SystemOf(left), SystemOf(right) };
        var stores = new[] { Store(left), Store(right) };
        var writes = new[] { new ScheduleGate(), new ScheduleGate() };
        var second = 1 - first;
        var before = await ScheduleRow(stores[0]);
        Assert.Equal(WorkflowRunStatus.Blocked, before.Status);
        var owners = new int[2];
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expansion = new ScheduleGate();
        var lastReceipt = new ScheduleGate();
        var finishing = hosts[second];
        try
        {
            for (var i = 0; i < 2; i++)
            {
                stores[i].ClaimOne = stores[i].YieldToSecondHost = true;
                await hosts[i].Start();
                await TestEventually.Until(async () => await hosts[i].Query.Worker(ids[0]) is not null ||
                    await hosts[i].Query.Worker(ids[1]) is not null);
                var child = await hosts[i].Query.Worker(ids[0]) ?? (await hosts[i].Query.Worker(ids[1]))!;
                Assert.Equal(WorkerState.Suspended, child.State);
                var index = Array.IndexOf(ids, child.Id);
                owners[index] = i;
                stores[i].WorkflowWriteBoundary = async (row, saved) =>
                {
                    if (!row.ReceiptLeases.Any(l => l.WorkerId == child.Id)) return;
                    if (!saved) await writes[index].Hold();
                    else if (index == first && committed.TrySetResult())
                    {
                        if (schedule == OwnerSchedule.LateAcknowledgment) await lastReceipt.Hold();
                        if (schedule is OwnerSchedule.LostAcknowledgment or OwnerSchedule.LateAcknowledgment)
                            throw new TimeoutException("Lost sibling receipt acknowledgment");
                    }
                    else if (index == second && schedule == OwnerSchedule.RecoverJoin)
                        await lastReceipt.Hold();
                };
                var session = await hosts[i].CreateSession(Reviewer("checker"));
                Assert.True((await session.Workers.Execute(child.Version, new WorkerActionRequest(WorkAction.Approve, "ok"))).IsAccepted);
            }

            await Task.WhenAll(writes.Select(gate => gate.Entered));
            Assert.NotEqual(owners[0], owners[1]);
            Assert.Equal(before.RunRevision, (await ScheduleRow(stores[0])).RunRevision);
            Assert.Equal(2, await QueueCount());
            Assert.Equal(3, calls.Count);
            var loser = hosts[owners[first]];
            finishing = hosts[owners[second]];
            var lastStore = stores[owners[second]];
            if (schedule == OwnerSchedule.ReplaceLease)
            {
                await Execute(db, $"UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET()) WHERE WorkerId = '{ids[second].Value:D}';");
                Store(replacement).WorkflowWriteBoundary = (row, saved) =>
                    !saved && row.ReceiptLeases.Any(l => l.WorkerId == ids[second]) ? lastReceipt.Hold() : Task.CompletedTask;
                await SystemOf(replacement).Start();
                await lastReceipt.Entered;
            }
            else
            {
                lastStore.ClaimOne = lastStore.YieldToSecondHost = lastStore.YieldNextClaim = false;
            }
            if (schedule == OwnerSchedule.CancelDuringExpansion) lastStore.BeforeDispatch = () => expansion.Hold();
            writes[first].Release();
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var partial = await ScheduleRow(lastStore);
            Assert.Equal(WorkflowRunStatus.Blocked, partial.Status);
            Assert.Equal(ids[first], Assert.Single(partial.ChildReceipts, r => r.StepName == "items").WorkerId);
            Assert.Empty(partial.Steps.Single(s => s.Name == "send").WorkerIds);
            if (schedule == OwnerSchedule.LostAcknowledgment)
            {
                await TestEventually.Until(async () => await QueueCount() == 1);
                Assert.Equal(partial.RunRevision, (await ScheduleRow(lastStore)).RunRevision);
                Assert.Equal("Blocked", WorkflowStatus(loser, run));
            }
            writes[second].Release();
            if (schedule == OwnerSchedule.ReplaceLease)
            {
                await TestEventually.Until(() => WorkflowStatus(finishing, run) is null);
                Assert.Equal(partial.RunRevision, (await ScheduleRow(lastStore)).RunRevision);
                finishing = SystemOf(replacement);
                lastReceipt.Release();
            }
            if (schedule == OwnerSchedule.RecoverJoin)
            {
                await lastReceipt.Entered;
                var stop = finishing.Stop();
                await WorkflowShutdownProbe.WaitForDrain(finishing, stop);
                lastReceipt.Release();
                await stop;
                await loser.Stop();
                var blocked = await ScheduleRow(lastStore);
                Assert.Equal(WorkflowRunStatus.Blocked, blocked.Status);
                Assert.Equal(3, blocked.ChildReceipts.Count);
                Assert.Equal(0, await QueueCount());
                finishing = SystemOf(replacement);
                await finishing.Start();
            }
            if (schedule == OwnerSchedule.CancelDuringExpansion)
            {
                await expansion.Entered;
                var running = await ScheduleRow(lastStore);
                Assert.Equal(WorkflowRunStatus.Running, running.Status);
                Assert.Empty(running.Steps.Single(s => s.Name == "send").WorkerIds);
                await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => ExecuteWorkflowAction(loser, run, "Cancel"));
                Assert.Null(WorkflowStatus(loser, run));
                Assert.Equal(running.RunRevision, (await ScheduleRow(lastStore)).RunRevision);
                expansion.Release();
            }
            await TestEventually.Until(() => WorkflowStatus(finishing, run) is null or "Completed");
            var final = await ScheduleRow(lastStore);
            Assert.Equal(WorkflowRunStatus.Completed, final.Status);
            Assert.Equal("Completed", WorkflowStatus(finishing, run));
            if (schedule == OwnerSchedule.LateAcknowledgment)
            {
                await TestEventually.Until(async () => await QueueCount() == 1);
                lastReceipt.Release();
            }
            await TestEventually.Until(async () => await QueueCount() == 0);
            if (schedule == OwnerSchedule.LateAcknowledgment)
            {
                Assert.Null(WorkflowStatus(loser, run));
                Assert.Equal(final.RunRevision, (await ScheduleRow(lastStore)).RunRevision);
            }
            final = await ScheduleRow(lastStore);
            var sends = final.Steps.Single(s => s.Name == "send").WorkerIds;
            Assert.Equal(2, sends.Count);
            Assert.Equal(5, final.ChildReceipts.Count);
            Assert.Equal(ids, final.Steps.Single(s => s.Name == "items").WorkerIds);
            foreach (var i in new[] { 0, 1 })
            {
                var key = i == 0 ? "a" : "b";
                var attempts = calls.Where(c => c.Input == key).ToArray();
                Assert.Equal(schedule == OwnerSchedule.ReplaceLease && i == second ? 2 : 1, attempts.Length);
                Assert.All(attempts, call => Assert.Equal(ids[i], call.Id));
                Assert.Equal(sends[i], Assert.Single(calls, c => c.Input == "send-" + key).Id);
                Assert.Equal("Approve", Assert.Single(await finishing.Workers.ApprovalHistory(ids[i])).Decision);
            }
            Assert.Equal(schedule == OwnerSchedule.ReplaceLease ? 6 : 5, calls.Count);
        }
        finally
        {
            foreach (var gate in writes) gate.Release();
            lastReceipt.Release();
            expansion.Release();
            await StopStartedSystems(hosts.Append(SystemOf(replacement)));
        }
    }
}
