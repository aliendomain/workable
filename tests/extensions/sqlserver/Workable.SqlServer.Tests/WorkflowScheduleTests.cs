using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    private ServiceCollection ScheduleStore(WorkerState target, string? connectionString = null, bool autoDeploy = true)
    {
        var services = new ServiceCollection();
        services.AddWorkableSqlServerDurableQueue(new WorkableSqlServerQueueDurabilityOptions
        {
            ConnectionString = connectionString ?? this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = autoDeploy,
        });
        var factory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)factory(sp), target, afterCommit: true));
        return services;
    }

    private static async Task<WorkflowRunPersistenceRecord> ScheduleRow(IWorkPersistenceStore store)
    {
        var rows = new List<WorkflowRunPersistenceRecord>();
        await foreach (var row in store.ListWorkflowRuns(new("races"))) rows.Add(row);
        return Assert.Single(rows);
    }

    public static IEnumerable<object[]> ReviewSchedules() =>
        from review in new[] { WorkAction.Approve, WorkAction.Reject }
        from cancelFirst in new[] { false, true }
        select new object[] { review, cancelFirst };

    [Theory]
    [MemberData(nameof(ReviewSchedules))]
    public async Task GeneratedReviewSchedulesSerializeParentCancellation(WorkAction review, bool cancelFirst)
    {
        var gate = new ScheduleGate();
        var calls = 0;
        var target = !cancelFirst && review == WorkAction.Approve ? WorkerState.Queued : WorkerState.Canceled;
        await using var host = this.ScheduleStore(target).AddWorkableSystem("races", builder =>
        {
            builder.RequireAuthorization(false);
            var work = WorkDefinition.Create("review");
            builder.AddWork(work, (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(WorkExecutionResult.Success());
            }, c => c.QueueDurably().DoNotStart().RequireApproval());
            builder.AddWorkflow(WorkflowDefinition.Create("review-run", coordination: WorkflowCoordinationConfiguration.Durable),
                plan => plan.DispatchWork("review", work).Join("wait"));
        }).BuildServiceProvider();
        var store = Assert.IsType<FaultingSqlLifecycleStore>(host.GetRequiredService<IWorkPersistenceStore>());
        store.AfterCommit = () => gate.Hold();
        var system = host.GetRequiredService<IWorkSystemRegistry>().Default;
        var commands = host.GetRequiredService<IWorkflowCommandDispatcher>();
        var maker = WorkflowBlockers.Maker;
        await system.Start();
        var started = await commands.Start("races", "review-run", maker,
            new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        Assert.True(started.IsSuccess, started.ErrorMessage);
        var run = started.RunId!.Value;
        await TestEventually.Until(() => WorkflowStatus(system, run) == "Blocked");
        var id = Assert.Single(WorkflowStepWorkerIds(system, run, "review"));
        var pending = (await system.Query.Worker(id))!;
        Assert.Equal(WorkerState.Suspended, pending.State);
        var reviewer = await system.CreateSession(Reviewer("checker"));
        var request = new WorkerActionRequest(review, "checked");
        Task<WorkActionOutcome> Decide() => reviewer.Workers.Execute(pending.Version, request);
        Task<WorkflowCommandResult> Cancel() => commands.Execute("races", run, WorkflowRunAction.Cancel, maker);
        Task<WorkActionOutcome> decision;
        Task<WorkflowCommandResult> cancel;
        var winner = cancelFirst ? "Withdrawn" : review.ToString();
        try
        {
            if (cancelFirst)
            {
                cancel = Cancel();
                await gate.Entered;
                decision = Decide();
            }
            else
            {
                decision = Decide();
                await gate.Entered;
                cancel = Cancel();
            }

            Assert.False(decision.IsCompleted);
            Assert.False(cancel.IsCompleted);
            Assert.Equal(WorkflowRunStatus.Blocked, (await ScheduleRow(store)).Status);
            var saved = Assert.Single(await store.ApprovalHistory("races", id, default));
            Assert.Equal(winner, saved.Decision);
            Assert.Equal(pending.Suspension!.Id, saved.Request.Id);
            Assert.Equal(0, calls);
        }
        finally
        {
            gate.Release();
        }
        Assert.Equal(!cancelFirst, (await decision.WaitAsync(TimeSpan.FromSeconds(10))).IsAccepted);
        Assert.True((await cancel.WaitAsync(TimeSpan.FromSeconds(10))).IsSuccess);
        Assert.True(store.ReadBack);
        Assert.False((await Decide()).IsAccepted);
        Assert.Equal(winner, Assert.Single(await system.Workers.ApprovalHistory(id)).Decision);
        Assert.Equal(WorkerState.Canceled, (await system.Query.Worker(id))!.State);
        var final = await ScheduleRow(store);
        Assert.Equal(WorkflowRunStatus.Canceled, final.Status);
        Assert.Equal(WorkerState.Canceled, Assert.Single(final.ChildReceipts).State);
        Assert.Equal(0, calls);
        await system.Stop();
        await using var db = await this.OpenConnection();
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
    }

    public static IEnumerable<object[]> HandoffSchedules() =>
        from explicitJoin in new[] { false, true }
        from committed in new[] { false, true }
        select new object[] { explicitJoin, committed };

    [Theory]
    [MemberData(nameof(HandoffSchedules))]
    public async Task GeneratedHandoffSchedulesKeepLastReceipt(bool explicitJoin, bool committed)
    {
        var gate = new ScheduleGate();
        var sources = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        var outputs = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        void Register(IWorkSystemBuilder builder)
        {
            builder.RequireAuthorization(false);
            var work = WorkDefinition.Create("job");
            builder.AddWork(work, (context, input, _) =>
            {
                if (input!.ToValue<string>() == "source")
                {
                    sources.Enqueue(context.WorkerId);
                    return Task.FromResult(sources.Count == 1
                        ? WorkExecutionResult.Failure([WorkMessage.Error("retry", "retry")])
                        : WorkExecutionResult.Success(WorkOutput.FromValue(new[] { "send" })));
                }
                Assert.Equal("send", input.ToValue<string>());
                outputs.Enqueue(context.WorkerId);
                return Task.FromResult(WorkExecutionResult.Success());
            }, c => c.QueueDurably());
            builder.AddWorkflow(WorkflowDefinition.Create("handoff", coordination: WorkflowCoordinationConfiguration.Durable),
                plan =>
                {
                    var source = plan.DispatchWork<string[]>("source", work, WorkInput.FromValue("source"));
                    if (explicitJoin) plan.Join("ready");
                    plan.DispatchEach("send", source, work, items => items);
                });
        }

        await using var first = this.ScheduleStore(WorkerState.Paused).AddWorkableSystem("races", Register).BuildServiceProvider();
        var store = Assert.IsType<FaultingSqlLifecycleStore>(first.GetRequiredService<IWorkPersistenceStore>());
        store.WorkflowWriteBoundary = (row, saved) => saved == committed &&
            row.Status == WorkflowRunStatus.Blocked && row.ChildReceipts.Count == 1
            ? gate.Hold() : Task.CompletedTask;
        var original = first.GetRequiredService<IWorkSystemRegistry>().Default;
        await original.Start();
        var run = RequiredWorkflowRunId(await StartWorkflow(original, "handoff"));
        await TestEventually.Until(() => WorkflowStatus(original, run) == "Blocked");
        var id = Assert.Single(sources);
        await WaitForWorkerState(original, id, WorkerState.Failed);
        var worker = (await original.Query.Worker(id))!;
        await using var db = await this.OpenConnection();
        Task stop;
        try
        {
            Assert.True((await original.Workers.Execute(worker.Version, WorkAction.Start)).IsAccepted);
            await gate.Entered;
            var during = await ScheduleRow(store);
            Assert.Equal(WorkflowRunStatus.Blocked, during.Status);
            Assert.Equal(committed ? 1 : 0, during.ChildReceipts.Count);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
            Assert.Empty(outputs);
            stop = original.Stop();
            await WorkflowShutdownProbe.WaitForDrain(original, stop);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
            Assert.Empty(outputs);
        }
        finally
        {
            gate.Release();
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        var saved = await ScheduleRow(store);
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        Assert.Equal(run, saved.RunId);
        Assert.Equal(WorkflowRunStatus.Blocked, saved.Status);
        Assert.Equal(id, Assert.Single(saved.ChildReceipts).WorkerId);
        Assert.Empty(saved.Steps.Single(step => step.Name == "send").WorkerIds);
        Assert.Empty(outputs);
        await using var second = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("races", Register).BuildServiceProvider();
        var replacement = second.GetRequiredService<IWorkSystemRegistry>().Default;
        await replacement.Start();
        await TestEventually.Until(() => WorkflowStatus(replacement, run) == "Completed",
            "Expected the replacement to expand the retained source output.");
        await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
        var final = await ScheduleRow(second.GetRequiredService<IWorkPersistenceStore>());
        Assert.Equal(WorkflowRunStatus.Completed, final.Status);
        Assert.Equal(new[] { id, id }, sources.ToArray());
        Assert.Equal(Assert.Single(outputs), Assert.Single(final.Steps.Single(step => step.Name == "send").WorkerIds));
        Assert.Equal(2, final.ChildReceipts.Count);
        Assert.Null(await replacement.Query.Worker(id));
        await replacement.Stop();
        await replacement.Start();
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
        await replacement.Stop();
    }
}
