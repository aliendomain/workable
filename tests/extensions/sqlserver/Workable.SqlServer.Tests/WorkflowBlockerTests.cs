using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Theory]
    [InlineData(WorkAction.Approve, "abc", false, false, false)]
    [InlineData(WorkAction.Resolve, "bac", true, false, false)]
    [InlineData(WorkAction.Approve, "cab", true, false, false)]
    [InlineData(WorkAction.Resolve, "cba", false, false, false)]
    [InlineData(WorkAction.Approve, "abc", false, true, false)]
    [InlineData(WorkAction.Resolve, "cab", true, true, false)]
    [InlineData(WorkAction.Approve, "bac", false, false, true)]
    [InlineData(WorkAction.Resolve, "abc", true, false, true)]
    public async Task RecoverIndependentBranchWhileItsSiblingRemainsBlocked(
        WorkAction decision, string order, bool expandRight, bool rejectResume, bool cancel)
    {
        const string name = "graphs";
        var graph = new WorkflowBlockers(true, expandRight, decision);
        ServiceProvider Host() => new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, graph.Register)
            .BuildServiceProvider();

        await using var first = Host();
        var original = first.GetRequiredService<IWorkSystemRegistry>().Default;
        var store = first.GetRequiredService<IWorkPersistenceStore>();
        await original.Start();
        var started = await first.GetRequiredService<IWorkflowCommandDispatcher>().Start(
            name, WorkflowBlockers.Name, WorkflowBlockers.Maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        Assert.True(started.IsSuccess, started.ErrorMessage);
        var run = started.RunId!.Value;
        await graph.Capture(original);
        await graph.Check(original, run, store);
        var pending = graph.Original["c"];
        await using var db = await this.OpenConnection();
        if (rejectResume)
        {
            await Execute(db, "ALTER TABLE workable.WorkflowRuns ADD CONSTRAINT RejectResume CHECK (Status <> N'Running');");
        }

        // Resolve one whole branch before handoff. Leave the other branch blocked.
        var split = order.StartsWith('c') ? 1 : 2;
        foreach (var key in order[..split])
        {
            await graph.Repair(original, key.ToString());
            if (!rejectResume)
            {
                await graph.Check(original, run, store);
            }
        }

        await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 3 - split,
            "Only unresolved blockers should retain queue rows.");
        if (rejectResume)
        {
            var rejection = await Assert.ThrowsAsync<SqlException>(() => ExecuteWorkflowAction(original, run, "Start"));
            Assert.Contains("RejectResume", rejection.Message);
            Assert.Equal("Blocked", WorkflowStatus(original, run));
        }

        await original.Stop();
        var saved = await ReadRun();
        Assert.Equal(WorkflowRunStatus.Blocked, saved.Status);
        Assert.Equal(split + (rejectResume ? 0 : 1), saved.ChildReceipts.Count);
        Assert.Empty(saved.Steps.Single(step => step.Name == "finish").WorkerIds);
        if (rejectResume)
        {
            await Execute(db, "ALTER TABLE workable.WorkflowRuns DROP CONSTRAINT RejectResume;");
        }
        await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");

        await using var second = Host();
        var replacement = second.GetRequiredService<IWorkSystemRegistry>().Default;
        store = second.GetRequiredService<IWorkPersistenceStore>();
        await replacement.Start();
        foreach (var key in order[split..])
        {
            var worker = graph.Original[key.ToString()];
            await WaitForWorkerState(replacement, worker.Id, worker.State);
        }
        await graph.Check(replacement, run, store);
        foreach (var receipt in saved.ChildReceipts)
        {
            Assert.Null(await replacement.Query.Worker(receipt.WorkerId));
        }

        if (cancel)
        {
            Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(replacement, run, "Cancel")));
            var reviewer = await replacement.CreateSession(Reviewer("checker"));
            Assert.False((await reviewer.Workers.Execute(pending.Version, new WorkerActionRequest(decision, "release"))).IsAccepted);
            Assert.Equal(WorkerState.Canceled, (await replacement.Query.Worker(pending.Id))!.State);
            Assert.Equal("Canceled", WorkflowStatus(replacement, run));
            var final = await ReadRun();
            Assert.Equal(WorkflowRunStatus.Canceled, final.Status);
            Assert.Empty(final.Steps.Single(step => step.Name == "finish").WorkerIds);
            Assert.Empty(final.Steps.Single(step => step.Name == "right-output").WorkerIds);
            Assert.Contains(final.ChildReceipts, r => r.WorkerId == pending.Id && r.State == WorkerState.Canceled);
        }
        else
        {
            foreach (var key in order[split..])
            {
                await graph.Repair(replacement, key.ToString());
                await graph.Check(replacement, run, store);
            }
            Assert.False(WorkflowActionAccepted(await ExecuteWorkflowAction(replacement, run, "Cancel")));
        }

        var history = await replacement.Workers.ApprovalHistory(pending.Id);
        if (decision == WorkAction.Approve)
        {
            var audit = Assert.Single(history);
            Assert.Equal(cancel ? "Withdrawn" : "Approve", audit.Decision);
            Assert.Equal(pending.Suspension!.Id, audit.Request.Id);
        }
        else
        {
            Assert.Empty(history);
        }
        await replacement.Stop();
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        await replacement.Start();
        Assert.Null(WorkflowStatus(replacement, run));
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
        await replacement.Stop();

        async Task<WorkflowRunPersistenceRecord> ReadRun()
        {
            var rows = new List<WorkflowRunPersistenceRecord>();
            await foreach (var row in store.ListWorkflowRuns(new(name)))
            {
                rows.Add(row);
            }
            var rowForRun = Assert.Single(rows);
            Assert.Equal(run, rowForRun.RunId);
            return rowForRun;
        }
    }
}
