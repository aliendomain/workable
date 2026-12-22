using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    public enum RecoveryOrder { Resolve, ReadOffline, ReplacementsFirst, ReplacementClaimed, OriginalReclaims, Expired }

    public static IEnumerable<object[]> TransportOrders() =>
        from dropReply in new[] { false, true }
        from order in Enum.GetValues<RecoveryOrder>()
        where !dropReply || order is RecoveryOrder.Resolve or RecoveryOrder.ReadOffline or RecoveryOrder.ReplacementsFirst
        select new object[] { dropReply, order };

    [Theory]
    [MemberData(nameof(TransportOrders))]
    public async Task WorkflowCommitConnectionLoss(bool dropReply, RecoveryOrder order)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        await using var wire = new SqlTestTransport(this.ConnectionString);
        await using (var check = new SqlConnection(wire.ConnectionString))
        {
            await check.OpenAsync();
            Assert.Equal(this.databaseName, await Scalar<string>(check, "SELECT DB_NAME();"));
        }
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ScheduleGate();
        var calls = 0;
        async Task<WorkExecutionResult> Finish(IWorkExecutionContext context, SqlConnection connection,
            SqlTransaction transaction, WorkExecutionResult result, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, result, token);
            if (calls != 1)
            {
                await transaction.CommitAsync(token);
                return result;
            }
            wire.DropNext(dropReply);
            try
            {
                await transaction.CommitAsync(token);
            }
            catch (Exception error)
            {
                failed.TrySetResult(error);
                await gate.Hold();
                throw;
            }
            return result;
        }

        await using var parent = this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true, host: "parent"))
            .BuildServiceProvider();
        await using var persistence = new SqlTestTransport(this.ConnectionString);
        await using var peer = this.ScheduleStore(WorkerState.Paused, persistence.ConnectionString)
            .AddWorkableSystem("races", b => TransactionGraph(b, wire.ConnectionString, output: true, host: "peer", finish: Finish))
            .BuildServiceProvider();
        Store(parent).YieldNextClaim = Store(peer).YieldNextClaim = Store(peer).YieldToSecondHost = true;
        await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            if (order is RecoveryOrder.ReadOffline or RecoveryOrder.ReplacementsFirst or RecoveryOrder.ReplacementClaimed)
                await SystemOf(parent).Stop();
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            Assert.Equal(dropReply, await wire.Cut);
            Assert.IsType<SqlException>(await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(dropReply ? 1 : 0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            var row = await ScheduleRow(Store(parent));
            Assert.Equal(dropReply ? 1 : 0, row.ChildReceipts.Count(r => r.WorkerId == id));
            Assert.Equal(dropReply ? 0 : 1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE WorkerId = @id;",
                new SqlParameter("@id", id.Value)));
            if (order != RecoveryOrder.Resolve)
            {
                if (order is RecoveryOrder.ReadOffline or RecoveryOrder.OriginalReclaims)
                {
                    Store(peer).BeforeWorkflowRead = request =>
                    {
                        if (request.RunId == row.RunId && request.Transaction is null) persistence.Offline = true;
                    };
                    gate.Release();
                    await WaitForWorkerState(SystemOf(peer), id, WorkerState.Interrupted);
                    Assert.True(persistence.Rejected > 0);
                    Store(peer).BeforeWorkflowRead = null;
                    persistence.Offline = false;
                }
                if (order is RecoveryOrder.OriginalReclaims or RecoveryOrder.Expired)
                {
                    await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
                    if (order == RecoveryOrder.Expired)
                    {
                        gate.Release();
                        await WaitForWorkerState(SystemOf(peer), id, WorkerState.Interrupted);
                        Assert.Equal(1, calls);
                        Assert.Empty((await ScheduleRow(Store(parent))).ChildReceipts);
                    }
                    var interrupted = (await SystemOf(peer).Query.Worker(id))!;
                    Store(peer).YieldNextClaim = false;
                    SystemOf(peer).Queue.NotifyDurableWorkAvailable();
                    await TestEventually.Until(() => Store(peer).YieldNextClaim, "The original host never reclaimed the lease.");
                    await TestEventually.Until(() => Volatile.Read(ref calls) == 2, "The renewed worker never executed.");
                    await WaitForWorkerState(SystemOf(peer), id, WorkerState.Completed);
                    var recovered = (await SystemOf(peer).Query.Worker(id))!;
                    Assert.True(recovered.Revision > interrupted.Revision);
                    Assert.Equal(WorkActionStatus.Conflict,
                        (await SystemOf(peer).Workers.Execute(interrupted.Version, WorkAction.Purge)).Status);
                    Store(parent).YieldNextClaim = false;
                    SystemOf(parent).Queue.NotifyDurableWorkAvailable();
                    await AssertChargeCompleted(parent, db, id, output: true);
                    Assert.Equal(2, calls);
                    return;
                }
                async Task ResolveWhileReclaimed()
                {
                    Assert.Empty((await ScheduleRow(Store(parent))).ChildReceipts);
                    gate.Release();
                    await WaitForWorkerState(SystemOf(peer), id, WorkerState.Interrupted);
                    Assert.Equal(1, calls);
                }
                // When a replacement owns the run but another host owns all
                // its children, normal retention can delete the completed run
                // immediately. Inspect SQL and release the stale owner first.
                async Task VerifySettled()
                {
                    var settled = await ScheduleRow(Store(parent));
                    gate.Release();
                    var expected = order == RecoveryOrder.ReplacementsFirst && dropReply
                        ? WorkerState.Completed : WorkerState.Interrupted;
                    await WaitForWorkerState(SystemOf(peer), id, expected);
                    Assert.Equal(1, calls);
                    Assert.Equal(settled.RunRevision, (await ScheduleRow(Store(parent))).RunRevision);
                    await AssertChargeCompleted(parent, db, id, output: true);
                }
                await this.RaceReplacementHosts(db, id, dropReply, row,
                    order == RecoveryOrder.ReplacementClaimed ? ResolveWhileReclaimed : null, VerifySettled);
                return;
            }
            gate.Release();
            await WaitForWorkerState(SystemOf(peer), id, dropReply ? WorkerState.Completed : WorkerState.Failed);
            Assert.Equal(1, calls);
            if (!dropReply)
            {
                var worker = (await SystemOf(peer).Query.Worker(id))!;
                Assert.True((await SystemOf(peer).Workers.Execute(worker.Version, WorkAction.Start)).IsAccepted);
            }
            Store(parent).YieldNextClaim = false;
            SystemOf(parent).Queue.NotifyDurableWorkAvailable();
            await AssertChargeCompleted(parent, db, id, output: true);
            Assert.Equal(dropReply ? 1 : 2, calls);
        }
        finally
        {
            gate.Release();
            persistence.Offline = false;
            await SystemOf(peer).Stop();
            if (SystemOf(parent).State == WorkSystemState.Started) await SystemOf(parent).Stop();
        }
    }

    private async Task RaceReplacementHosts(SqlConnection db, WorkerId id, bool committed,
        WorkflowRunPersistenceRecord pending, Func<Task>? duringReplacement, Func<Task> verifySettled)
    {
        var executing = new ScheduleGate();
        var attempts = 0;
        Task BeforeCharge(string step)
        {
            Interlocked.Increment(ref attempts);
            return duringReplacement is null ? Task.CompletedTask : executing.Hold();
        }
        await using var recoveryWire = new SqlTestTransport(this.ConnectionString);
        ServiceProvider Host(string name, string? connection = null) => this.ScheduleStore(WorkerState.Paused, connection)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true, host: name,
                beforeCompletion: BeforeCharge))
            .BuildServiceProvider();
        await using var a = Host("a", recoveryWire.ConnectionString);
        await using var b = Host("b");

        // Fail only the first workflow restore after initialization succeeded.
        Store(a).BeforeWorkflowRead = request => recoveryWire.Offline = request.RunId is null;
        var failure = await Assert.ThrowsAsync<WorkPersistenceStoreUnavailableException>(() => SystemOf(a).Start());
        Assert.IsType<SqlException>(failure.InnerException);
        Assert.True(recoveryWire.Rejected > 0);
        Assert.Equal(WorkSystemState.Stopped, SystemOf(a).State);
        Assert.Null(WorkflowStatus(SystemOf(a), pending.RunId));
        Assert.Equal(pending.RunRevision, (await ScheduleRow(Store(b))).RunRevision);
        Assert.Equal(committed ? 1 : 0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
        Store(a).BeforeWorkflowRead = null;
        recoveryWire.Offline = false;

        var hosts = new[] { a, b };
        var purge = new ScheduleGate();
        var loaded = new[] { new ScheduleGate(), new ScheduleGate() };
        var claiming = new[] { new ScheduleGate(), new ScheduleGate() };
        var revisions = new long?[2];
        for (var i = 0; i < hosts.Length; ++i)
        {
            var index = i;
            var store = Store(hosts[i]);
            store.BeforePurge = id => id == pending.RunId ? purge.Hold() : Task.CompletedTask;
            store.OnRestore = row =>
            {
                revisions[index] = row.RunRevision;
                store.OnRestore = null;
                return loaded[index].Hold();
            };
            store.BeforeClaimReady = () =>
            {
                store.BeforeClaimReady = null;
                return claiming[index].Hold();
            };
        }

        var start = Task.WhenAll(hosts.Select(host => SystemOf(host).Start()));
        try
        {
            await Task.WhenAll(loaded.Select(g => g.Entered));
            Assert.All(revisions, version => Assert.Equal(pending.RunRevision, version));
            foreach (var gate in loaded) gate.Release();
            await Task.WhenAll(claiming.Select(g => g.Entered));
            if (!committed)
            {
                Assert.Equal(id.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM workable.WorkQueueEntries;"));
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            }
            foreach (var gate in claiming) gate.Release();
            await start;
            if (duringReplacement is not null)
            {
                await executing.Entered;
                await duringReplacement();
                executing.Release();
            }
            await AssertChargeCompleted(b, db, id, output: true);
            Assert.Equal(committed ? 0 : 1, attempts);
            var chargedBy = await Scalar<string>(db, "SELECT Host FROM dbo.Executions WHERE Step = 'charge';");
            if (committed) Assert.Equal("peer", chargedBy);
            else Assert.Contains(chargedBy, new[] { "a", "b" });
            await verifySettled();
        }
        finally
        {
            purge.Release();
            executing.Release();
            foreach (var gate in loaded.Concat(claiming)) gate.Release();
            await Task.WhenAll(hosts.Select(host => SystemOf(host).Stop()));
        }
    }
}
