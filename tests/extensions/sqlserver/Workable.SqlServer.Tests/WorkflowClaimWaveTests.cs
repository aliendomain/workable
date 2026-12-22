using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    [InlineData(96, false)]
    public Task WorkflowClaimWaveReachesEveryExecutor(int width, bool separate)
        => this.RunClaimWave(width, separate, 0);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(8, 2)]
    public Task CompletedRemoteReceiptsCanDisappearBeforeThePostCleanupRead(int width, int purge)
        => this.RunClaimWave(width, separate: true, purge);

    private async Task RunClaimWave(int width, bool separate, int purge)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        var calls = new ConcurrentQueue<(WorkerId Id, long At)>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Register(IWorkSystemBuilder b)
        {
            b.RequireAuthorization(false);
            var work = WorkDefinition.Create("send");
            b.AddWork(work, async (context, _, token) =>
            {
                calls.Enqueue((context.WorkerId, Stopwatch.GetTimestamp()));
                if (calls.Count == width) entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return WorkExecutionResult.Success();
            }, c => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(3)));
            b.AddWorkflow(WorkflowDefinition.Create("wave", coordination: WorkflowCoordinationConfiguration.Durable), w =>
            {
                for (var n = 0; n < (separate ? 1 : width); n++)
                    w.DispatchWork($"send-{n}", work, WorkInput.FromValue(n));
                w.Join("done");
            });
        }

        await using var source = this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddWorkableSystem("races", Register).BuildServiceProvider();
        await using var peer = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("races", Register).BuildServiceProvider();
        // The parent owner can purge a completed run as soon as its last remote worker is gone.
        // Capture its actual SQL receipts immediately before retention removes the row.
        var purged = new ConcurrentDictionary<WorkflowRunId, WorkflowRunPersistenceRecord>();
        Store(source).BeforePurge = async id =>
        {
            await foreach (var row in Store(source).ListWorkflowRuns(new("races") { RunId = id }, default))
                purged[id] = row;
        };
        var finalWrites = new ConcurrentDictionary<WorkflowRunId, TaskCompletionSource>();
        if (purge > 0)
        {
            // Hold the final acknowledgment so retention cannot run until all
            // queue deletions commit. Then release only the selected parents.
            Store(source).WorkflowWriteBoundary = (row, committed) =>
                committed && row.Status == WorkflowRunStatus.Completed
                    ? finalWrites.GetOrAdd(row.RunId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                    : Task.CompletedTask;
        }
        Store(source).YieldNextClaim = true;
        var owner = SystemOf(source);
        var reader = SystemOf(peer);
        await reader.Start();
        await owner.Start();
        try
        {
            var commands = source.GetRequiredService<IWorkflowCommandDispatcher>();
            var measure = purge == 0 && MeasureUpgradeClaims;
            for (var sample = measure ? -1 : 0; sample < (measure ? 5 : 1); sample++)
            {
                calls.Clear();
                entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var ids = new HashSet<WorkflowRunId>();
                for (var i = 0; i < (separate ? width : 1); i++)
                {
                    var run = await commands.Start("races", "wave", WorkflowBlockers.Maker,
                        new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
                    ids.Add(run.RunId!.Value);
                }
                await TestEventually.Until(async () =>
                    await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE LeaseId IS NULL;") == width);
                await TestEventually.Until(async () =>
                {
                    var joins = 0;
                    await foreach (var row in Store(source).ListWorkflowRuns(new("races"), default))
                        if (ids.Contains(row.RunId) && row.Steps.Last().Status == WorkflowStepRunStatus.Running) joins++;
                    return joins == ids.Count;
                });
                var start = Stopwatch.GetTimestamp();
                reader.Queue.NotifyDurableWorkAvailable();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var first = Stopwatch.GetElapsedTime(start, calls.Min(c => c.At));
                var last = Stopwatch.GetElapsedTime(start, calls.Max(c => c.At));
                Assert.Equal(width, calls.Select(c => c.Id).Distinct().Count());
                release.TrySetResult();
                try
                {
                    await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0,
                        "Expected every claimed child to finish cleanup.", timeout: TimeSpan.FromSeconds(20));
                }
                catch
                {
                    await foreach (var saved in Store(source).ListWorkflowRuns(new("races"), default))
                        if (ids.Contains(saved.RunId)) this.output.WriteLine($"run {saved.Status} receipts {saved.ChildReceipts.Count}");
                    this.output.WriteLine($"left={await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;")}");
                    throw;
                }
                var elapsed = Stopwatch.GetElapsedTime(start);
                if (purge > 0)
                {
                    await TestEventually.Until(() => finalWrites.Count == width);
                    Assert.Empty(purged);
                    foreach (var id in ids.Take(purge)) finalWrites[id].TrySetResult();
                    await TestEventually.Until(async () => await Scalar<int>(db,
                        "SELECT COUNT(*) FROM workable.WorkflowRuns;") == width - purge);
                    Assert.Equal(purge, purged.Count);
                    var visible = 0;
                    await foreach (var row in Store(source).ListWorkflowRuns(new("races"), default))
                        visible += row.ChildReceipts.Count;
                    Assert.Equal(width - purge, visible);
                    Assert.All(purged.Values, row => Assert.Equal(WorkflowRunStatus.Completed, row.Status));
                }
                var receipts = new List<WorkerId>();
                await TestEventually.Until(async () =>
                {
                    receipts.Clear();
                    var runs = new Dictionary<WorkflowRunId, WorkflowRunPersistenceRecord>();
                    await foreach (var saved in Store(source).ListWorkflowRuns(new("races"), default))
                        runs[saved.RunId] = saved;
                    var visibleRuns = ids.Select(id => runs.GetValueOrDefault(id) ?? purged.GetValueOrDefault(id))
                        .OfType<WorkflowRunPersistenceRecord>();
                    receipts.AddRange(visibleRuns.SelectMany(row => row.ChildReceipts)
                        .Where(c => c.State == WorkerState.Completed)
                        .Select(c => c.WorkerId));
                    return receipts.Count >= width;
                }, "Expected one completed receipt per claimed child.");
                var verified = Stopwatch.GetElapsedTime(start);
                Assert.Equal(width, calls.Count);
                Assert.Equal(calls.Select(c => c.Id).OrderBy(id => id.Value), receipts.OrderBy(id => id.Value));
                if (sample >= 0)
                    this.output.WriteLine($"wave {width} separate={separate} first={first.TotalMilliseconds:F2} last={last.TotalMilliseconds:F2} cleanup={elapsed.TotalMilliseconds:F2} verified={verified.TotalMilliseconds:F2} purged={ids.Count(purged.ContainsKey)}");
            }
        }
        finally
        {
            Store(source).WorkflowWriteBoundary = null;
            foreach (var gate in finalWrites.Values) gate.TrySetResult();
            release.TrySetResult();
            await reader.Stop();
            await owner.Stop();
        }
    }
}
