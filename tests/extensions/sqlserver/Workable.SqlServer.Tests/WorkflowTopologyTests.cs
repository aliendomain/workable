using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Theory]
    [InlineData(0, false)] // implicit final wait
    [InlineData(1, false)] // outer join
    [InlineData(3, false)] // local join with work after it
    [InlineData(4, false)] // local join over a nested group
    [InlineData(1, true)]
    [InlineData(3, true)]
    public async Task GeneratedTopologyRestoresOnlyUnfinishedWork(int seed, bool rejectResume)
    {
        const string name = "graphs";
        var graph = new WorkflowTopology(seed);
        this.output.WriteLine(graph.ToString());
        ServiceProvider Host() => new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder => graph.Register(builder, durable: true))
            .BuildServiceProvider();

        await using var first = Host();
        var original = first.GetRequiredService<IWorkSystemRegistry>().Default;
        await original.Start();
        var run = RequiredWorkflowRunId(await StartWorkflow(original, WorkflowTopology.Workflow));

        async Task<WorkflowRunPersistenceRecord> Saved(ServiceProvider host, bool repaired)
        {
            var store = host.GetRequiredService<IWorkPersistenceStore>();
            var prediction = repaired ? graph.Completed : graph.Blocked;
            var status = repaired ? WorkflowRunStatus.Completed : WorkflowRunStatus.Blocked;
            var receipts = prediction.Dispatched.Count - (repaired ? 0 : 1);
            WorkflowRunPersistenceRecord? saved = null;
            await TestEventually.Until(async () =>
            {
                await foreach (var row in store.ListWorkflowRuns(new(name)))
                {
                    saved = row;
                    return row.Status == status && row.ChildReceipts.Count == receipts &&
                        row.Steps.Where(step => prediction.Joined.Contains(step.Name))
                            .All(step => step.Status == WorkflowStepRunStatus.Completed);
                }

                return false;
            }, $"Expected {status} with {receipts} receipts.", timeout: TimeSpan.FromSeconds(15));
            Assert.Equal(run, saved!.RunId);
            Assert.DoesNotContain(saved.Steps, step => step.Status == WorkflowStepRunStatus.Failed);
            Assert.Equal(prediction.Dispatched.Order(), saved.Steps
                .Where(step => step.Kind == WorkflowStepKind.DispatchWork && step.WorkerIds.Count > 0)
                .Select(step => step.Name).Order());
            return saved;
        }

        var before = await Saved(first, repaired: false);
        await graph.Check(original, run, repaired: false);
        var failed = graph.FailedWorker;
        await WaitForWorkerState(original, failed, WorkerState.Failed);
        var version = (await original.Query.Worker(failed))!.Version;
        await using var db = await this.OpenConnection();
        await TestEventually.Until(async () =>
            await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 1,
            "Only the failed child should remain in the queue.");
        await original.Stop();
        await Execute(db, $"UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET()) WHERE WorkerId = '{failed.Value:D}';");

        await using var second = Host();
        var replacement = second.GetRequiredService<IWorkSystemRegistry>().Default;
        await replacement.Start();
        await WaitForWorkerState(replacement, failed, WorkerState.Failed);
        await graph.Check(replacement, run, repaired: false);
        foreach (var receipt in before.ChildReceipts)
        {
            Assert.Null(await replacement.Query.Worker(receipt.WorkerId));
        }

        if (rejectResume)
        {
            // Allow completion receipts, but roll back any attempt to resume the parent.
            await Execute(db, "ALTER TABLE workable.WorkflowRuns ADD CONSTRAINT RejectResume CHECK (Status <> N'Running');");
        }

        Assert.True((await replacement.Workers.Execute(version, WorkAction.Start)).IsAccepted);
        Assert.False((await replacement.Workers.Execute(version, WorkAction.Start)).IsAccepted);
        if (rejectResume)
        {
            await TestEventually.Until(async () =>
                await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0,
                "Expected the retried child to finish and release its reservation.");
            var rejection = await Assert.ThrowsAsync<SqlException>(() => ExecuteWorkflowAction(replacement, run, "Start"));
            Assert.Contains("RejectResume", rejection.Message);
            Assert.Equal("Blocked", WorkflowStatus(replacement, run));
            await replacement.Stop();
            var store = second.GetRequiredService<IWorkPersistenceStore>();
            var runs = new List<WorkflowRunPersistenceRecord>();
            await foreach (var row in store.ListWorkflowRuns(new(name)))
            {
                runs.Add(row);
            }
            var blocked = Assert.Single(runs);
            Assert.Equal(WorkflowRunStatus.Blocked, blocked.Status);
            Assert.Equal(graph.Blocked.Dispatched.Count, blocked.ChildReceipts.Count);
            Assert.Contains(blocked.ChildReceipts, receipt => receipt.WorkerId == failed && receipt.State == WorkerState.Completed);
            Assert.All(blocked.Steps.Where(step => graph.Completed.Dispatched.Contains(step.Name) &&
                !graph.Blocked.Dispatched.Contains(step.Name)), step => Assert.Empty(step.WorkerIds));

            await Execute(db, "ALTER TABLE workable.WorkflowRuns DROP CONSTRAINT RejectResume;");
            await replacement.Start();
        }

        var after = await Saved(second, repaired: true);
        await graph.Check(replacement, run, repaired: true);
        foreach (var step in before.Steps.Where(step => graph.Blocked.Dispatched.Contains(step.Name)))
        {
            Assert.Equal(step.WorkerIds, after.Steps.Single(next => next.Name == step.Name).WorkerIds);
        }

        await replacement.Stop();
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        await replacement.Start();
        Assert.Null(WorkflowStatus(replacement, run));
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
        await replacement.Stop();
    }
}
