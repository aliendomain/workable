using Microsoft.Extensions.DependencyInjection;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Fact]
    public async Task PollAgainAfterTheDispatchWakeSkipsALockedChild()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true))
            .BuildServiceProvider();
        await using var parent = Host();
        await using var peer = Host();
        Store(parent).YieldNextClaim = true;
        var store = Store(peer);
        var system = SystemOf(peer);
        store.YieldNextClaim = true;
        await system.Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            var skipped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (var transaction = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync())
            {
                await using var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT WorkerId FROM workable.WorkQueueEntries WITH (ROWLOCK, XLOCK, INDEX(PK_WorkableWorkQueueEntries))
                    WHERE WorkerId = @id;
                    """;
                AddParameter(command, "@id", id.Value);
                Assert.Equal(id.Value, (Guid)(await command.ExecuteScalarAsync())!);
                store.AfterEmptyReadyClaim = () => skipped.TrySetResult();
                store.YieldNextClaim = false;
                system.Queue.NotifyDurableWorkAvailable();
                await skipped.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(await system.Query.Worker(id));
                await transaction.RollbackAsync();
            }

            // No second wake. Fallback polling must discover the original child.
            await TestEventually.Until(async () => (await ScheduleRow(Store(parent))).ChildReceipts.Any(r => r.WorkerId == id),
                "The remote reader did not reclaim the skipped child.");
            Store(parent).YieldNextClaim = false;
            SystemOf(parent).Queue.NotifyDurableWorkAvailable();
            await AssertChargeCompleted(parent, db, id, output: true);
        }
        finally
        {
            await system.Stop();
            await SystemOf(parent).Stop();
        }
    }

    [Fact]
    public async Task ReplacedLeaseCannotPublishOrDeleteTheReplacementQueueRow()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var writing = new ScheduleGate();
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true,
                transactional: false)).BuildServiceProvider();
        await using var parent = Host();
        await using var peer = Host();
        Store(peer).YieldToSecondHost = Store(peer).YieldNextClaim = Store(parent).YieldNextClaim = true;
        await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            Store(peer).WorkflowWriteBoundary = (row, saved) =>
                !saved && row.ReceiptLeases.Any(l => l.WorkerId == id) ? writing.Hold() : Task.CompletedTask;
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await writing.Entered;
            Assert.Equal(WorkerState.Completed, (await SystemOf(peer).Query.Worker(id))?.State);
            // Change only the lease, leaving the parent's revision unchanged.
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseId = 'replacement';");
            writing.Release();

            await TestEventually.Until(async () => await SystemOf(peer).Query.Worker(id) is null,
                "The stale peer still tracks the completed child.");
            var parentRow = await ScheduleRow(Store(parent));
            Assert.Empty(parentRow.ChildReceipts);
            Assert.Empty(parentRow.Steps.Single(s => s.Name == "send").WorkerIds);
            Assert.Equal(id.Value, await Scalar<Guid>(db,
                "SELECT WorkerId FROM workable.WorkQueueEntries WHERE LeaseId = 'replacement';"));
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
        }
        finally
        {
            writing.Release();
            await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public async Task RemoteReceiptSurvivesPauseOrPublicationFailure(bool transactional, int failures)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var child = new ScheduleGate();
        var pause = new ScheduleGate();
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true,
                beforeCompletion: _ => child.Hold(), transactional: transactional)).BuildServiceProvider();
        await using var parent = Host();
        await using var peer = Host();
        Store(peer).YieldToSecondHost = Store(peer).YieldNextClaim = Store(parent).YieldNextClaim = true;
        await SystemOf(peer).Start(); // No local run, even when the peer owns the child.
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            var run = (await ScheduleRow(Store(parent))).RunId;
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await child.Entered;
            var writes = 0;
            if (failures == 0)
            {
                Store(parent).WorkflowWriteBoundary = (row, saved) =>
                    !saved && row.Status == WorkflowRunStatus.Paused ? pause.Hold() : Task.CompletedTask;
                Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(SystemOf(parent), run, "Pause")));
                await pause.Entered;
                Assert.Equal("Pause", (await ScheduleRow(Store(parent))).PendingControlAction);
            }
            else
            {
                Store(peer).WorkflowWriteBoundary = async (row, saved) =>
                {
                    if (saved || !row.ReceiptLeases.Any(l => l.WorkerId == id)) return;
                    if (Interlocked.Increment(ref writes) <= failures)
                    {
                        Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
                        throw new TimeoutException("Receipt write did not reach SQL.");
                    }
                };
            }

            child.Release();
            if (failures == 0)
            {
                await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
                var pending = await ScheduleRow(Store(parent));
                Assert.Equal(id, Assert.Single(pending.ChildReceipts).WorkerId);
                Assert.Equal("Pause", pending.PendingControlAction);
                pause.Release();
                await TestEventually.Until(async () => (await ScheduleRow(Store(parent))).Status == WorkflowRunStatus.Paused);
                Assert.Equal("Paused", WorkflowStatus(SystemOf(parent), run));
                var paused = await ScheduleRow(Store(parent));
                Assert.Equal(WorkflowRunStatus.Paused, paused.Status);
                Assert.Null(paused.PendingControlAction);
                Assert.Empty(paused.Steps.Single(s => s.Name == "send").WorkerIds);
                Store(parent).YieldNextClaim = false;
                Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(SystemOf(parent), run, "Start")));
            }
            else
            {
                await TestEventually.Until(() => Volatile.Read(ref writes) > failures, "The remote receipt was never retried.");
                Store(parent).YieldNextClaim = false;
                SystemOf(parent).Queue.NotifyDurableWorkAvailable();
            }

            await AssertChargeCompleted(parent, db, id, output: true);
            if (failures > 0) Assert.Equal(failures + 1, writes);
        }
        finally
        {
            pause.Release();
            child.Release();
            await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }
}
