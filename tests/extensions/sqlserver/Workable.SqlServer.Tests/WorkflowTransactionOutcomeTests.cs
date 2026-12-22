using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    public enum CompletionBoundary { BeforeCompletion, Staged, Committed }

    public static IEnumerable<object[]> CompletionActions() =>
        from action in new[] { WorkAction.Pause, WorkAction.Cancel }
        from boundary in Enum.GetValues<CompletionBoundary>()
        select new object[] { action, boundary };

    [Fact]
    public async Task RetriedChildCommitsWhileTheParentIsSettlingItsBlockedJoin()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var block = new ScheduleGate();
        var attempts = 0;
        async Task<WorkExecutionResult> Finish(IWorkExecutionContext context, SqlConnection connection,
            SqlTransaction transaction, WorkExecutionResult result, CancellationToken token)
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                await transaction.RollbackAsync(token);
                return WorkExecutionResult.Failure([WorkMessage.Error("retry", "retry")]);
            }
            await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, result, token);
            await transaction.CommitAsync(token);
            return result;
        }

        await using var parent = this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true, finish: Finish))
            .BuildServiceProvider();
        var store = Store(parent);
        var system = SystemOf(parent);
        store.YieldNextClaim = true;
        await system.Start();
        try
        {
            var id = await StartCharge(parent);
            var blockedWrites = 0;
            store.WorkflowWriteBoundary = (row, saved) =>
                !saved && row.Status == WorkflowRunStatus.Blocked && Interlocked.Increment(ref blockedWrites) == 2
                    ? block.Hold() : Task.CompletedTask;
            store.YieldNextClaim = false;
            system.Queue.NotifyDurableWorkAvailable();
            await block.Entered;
            await WaitForWorkerState(system, id, WorkerState.Failed);
            Assert.Equal(WorkflowRunStatus.Blocked, (await ScheduleRow(store)).Status);
            Assert.True((await system.Workers.Execute((await system.Query.Worker(id))!.Version, WorkAction.Start)).IsAccepted);
            await TestEventually.Until(async () => (await ScheduleRow(store)).ChildReceipts.Any(r => r.WorkerId == id),
                "The restarted child did not commit.");
            block.Release();
            await AssertChargeCompleted(parent, db, id, output: true);
            Assert.Equal(2, attempts);
        }
        finally
        {
            block.Release();
            await system.Stop();
        }
    }

    [Theory]
    [MemberData(nameof(CompletionActions))]
    public async Task TransactionalChildAndWorkerActionHaveOneWinner(WorkAction action, CompletionBoundary boundary)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var gate = new ScheduleGate();
        var attempts = 0;
        async Task<WorkExecutionResult> Finish(IWorkExecutionContext context, SqlConnection connection,
            SqlTransaction transaction, WorkExecutionResult result, CancellationToken token)
        {
            var first = Interlocked.Increment(ref attempts) == 1;
            if (first && boundary == CompletionBoundary.BeforeCompletion) await gate.Hold();
            // Even an executor that ignores its stop token cannot complete after
            // the worker accepted cancellation or pause.
            await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, result, CancellationToken.None);
            if (first && boundary == CompletionBoundary.Staged) await gate.Hold();
            await transaction.CommitAsync(CancellationToken.None);
            if (first && boundary == CompletionBoundary.Committed) await gate.Hold();
            return result;
        }

        await using var parent = this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true, finish: Finish))
            .BuildServiceProvider();
        Store(parent).YieldNextClaim = true;
        var system = SystemOf(parent);
        await system.Start();
        try
        {
            var id = await StartCharge(parent);
            Store(parent).YieldNextClaim = false;
            system.Queue.NotifyDurableWorkAvailable();
            await gate.Entered;
            var worker = (await system.Query.Worker(id))!;
            var response = await system.Workers.Execute(worker.Version, action).WaitAsync(TimeSpan.FromSeconds(5));
            if (boundary == CompletionBoundary.BeforeCompletion)
            {
                Assert.True(response.IsAccepted);
                gate.Release();
                await WaitForWorkerState(system, id, action == WorkAction.Cancel ? WorkerState.Canceled : WorkerState.Paused);
                Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
                if (action == WorkAction.Cancel)
                {
                    await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
                    var canceled = await ScheduleRow(Store(parent));
                    Assert.Equal(WorkerState.Canceled, Assert.Single(canceled.ChildReceipts).State);
                    Assert.Empty(canceled.Steps.Single(s => s.Name == "send").WorkerIds);
                    Assert.Equal(1, attempts);
                    return;
                }

                Assert.Empty((await ScheduleRow(Store(parent))).ChildReceipts);
                Assert.True((await system.Workers.Execute((await system.Query.Worker(id))!.Version, WorkAction.Start)).IsAccepted);
            }
            else
            {
                Assert.Equal(WorkActionStatus.Conflict, response.Status);
                Assert.Equal(WorkerState.Running, (await system.Query.Worker(id))!.State);
                gate.Release();
            }

            await AssertChargeCompleted(parent, db, id, output: true);
            Assert.Equal(boundary == CompletionBoundary.BeforeCompletion ? 2 : 1, attempts);
        }
        finally
        {
            gate.Release();
            await system.Stop();
        }
    }

    [Theory]
    [InlineData("Start", false)]
    [InlineData("Cancel", false)]
    [InlineData("Cancel", true)]
    public async Task ControlPausedParentDuringRemoteCompletion(string action, bool commitDuringCancel)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var before = new ScheduleGate();
        var verified = new ScheduleGate();
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString,
                output: true, beforeCompletion: _ => before.Hold())).BuildServiceProvider();
        await using var parent = Host();
        await using var peer = Host();
        Store(peer).YieldToSecondHost = Store(peer).YieldNextClaim = Store(parent).YieldNextClaim = true;
        await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            var run = (await ScheduleRow(Store(parent))).RunId;
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await before.Entered;
            Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(SystemOf(parent), run, "Pause")));
            await TestEventually.Until(async () => (await ScheduleRow(Store(parent))).Status == WorkflowRunStatus.Paused);
            WorkflowRunPersistenceRecord? canceled = null;
            Store(parent).WorkflowWriteBoundary = (row, saved) =>
            {
                if (saved && row.Status == WorkflowRunStatus.Canceled) canceled = row;
                // Cancellation first checks ownership with a paused checkpoint.
                return commitDuringCancel && saved && row.Status == WorkflowRunStatus.Paused
                    ? verified.Hold() : Task.CompletedTask;
            };
            var pending = commitDuringCancel ? ExecuteWorkflowAction(SystemOf(parent), run, action) : null;
            if (commitDuringCancel) await verified.Entered;
            before.Release();
            await WaitForWorkerState(SystemOf(peer), id, WorkerState.Completed);
            var paused = await ScheduleRow(Store(parent));
            Assert.Equal(WorkflowRunStatus.Paused, paused.Status);
            Assert.Equal(id, Assert.Single(paused.ChildReceipts).WorkerId);
            Assert.Empty(paused.Steps.Single(s => s.Name == "send").WorkerIds);
            Store(parent).YieldNextClaim = false;
            verified.Release();
            Assert.True(WorkflowActionAccepted(await (pending ?? ExecuteWorkflowAction(SystemOf(parent), run, action))));
            if (action == "Start")
            {
                await AssertChargeCompleted(parent, db, id, output: true);
            }
            else
            {
                Assert.NotNull(canceled);
                Assert.Equal(id, Assert.Single(canceled.ChildReceipts).WorkerId);
                Assert.Empty(canceled.Steps.Single(s => s.Name == "send").WorkerIds);
                Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
                Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
                Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
                Assert.Null(WorkflowStatus(SystemOf(parent), run));
            }
        }
        finally
        {
            before.Release();
            verified.Release();
            await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }

    [Theory]
    [InlineData("Pause")]
    [InlineData("Cancel")]
    public async Task WorkflowControlDuringRemoteTransactionKeepsCommittedCharge(string action)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var staged = new ScheduleGate();
        var canceled = new ScheduleGate();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString,
                committed => committed ? Task.CompletedTask : staged.Hold(), output: true)).BuildServiceProvider();
        await using var parent = Host();
        await using var peer = Host();
        Store(peer).YieldToSecondHost = Store(peer).YieldNextClaim = Store(parent).YieldNextClaim = true;
        await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            var run = (await ScheduleRow(Store(parent))).RunId;
            Store(parent).WorkflowWriteBoundary = (row, saved) =>
            {
                if (!saved && row.PendingControlAction == action) requested.TrySetResult();
                // Cancellation is eligible for immediate purge once the remote child
                // deletes the last queue entry. Inspect the committed row before purge.
                return saved && row.Status == WorkflowRunStatus.Canceled ? canceled.Hold() : Task.CompletedTask;
            };
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await staged.Entered;
            var control = ExecuteWorkflowAction(SystemOf(parent), run, action);
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(control.IsCompleted);
            staged.Release();
            Assert.True(WorkflowActionAccepted(await control));
            var expected = action == "Pause" ? WorkflowRunStatus.Paused : WorkflowRunStatus.Canceled;
            if (expected == WorkflowRunStatus.Canceled) await canceled.Entered;
            else await TestEventually.Until(async () => (await ScheduleRow(Store(parent))).Status == expected);
            var saved = await ScheduleRow(Store(parent));
            Assert.Equal(id, Assert.Single(saved.ChildReceipts).WorkerId);
            Assert.Empty(saved.Steps.Single(s => s.Name == "send").WorkerIds);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
            if (expected == WorkflowRunStatus.Paused)
            {
                Store(parent).YieldNextClaim = false;
                Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(SystemOf(parent), run, "Start")));
                await AssertChargeCompleted(parent, db, id, output: true);
            }
            else
            {
                Assert.Equal(WorkflowRunStatus.Canceled, saved.Status);
                canceled.Release();
                await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkflowRuns;") == 0);
                Assert.Null(WorkflowStatus(SystemOf(parent), run));
            }
        }
        finally
        {
            canceled.Release();
            staged.Release();
            await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnavailableWorkflowReadbackFencesTheUncertainWorker(bool committed)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var calls = 0;
        FaultingSqlLifecycleStore? peerStore = null;
        async Task<WorkExecutionResult> LoseReply(IWorkExecutionContext context, SqlConnection connection,
            SqlTransaction transaction, WorkExecutionResult result, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, result, token);
            if (committed) await transaction.CommitAsync(token);
            else await transaction.RollbackAsync(token);
            peerStore!.RejectReceiptReadback = true;
            context.Fail("ambiguous", "Retry requested without a confirmed outcome.", transient: true);
            return result;
        }
        await using var parent = this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true, host: "parent"))
            .BuildServiceProvider();
        await using var peer = this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true, host: "peer", finish: LoseReply))
            .BuildServiceProvider();
        Store(parent).YieldNextClaim = true;
        peerStore = Store(peer);
        peerStore.YieldNextClaim = peerStore.YieldToSecondHost = true;
        await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await WaitForWorkerState(SystemOf(peer), id, WorkerState.Interrupted);
            Assert.Equal(1, calls);
            Assert.Equal(committed ? 1 : 0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            if (!committed)
            {
                Assert.Empty((await ScheduleRow(Store(parent))).ChildReceipts);
                Assert.Equal(id.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM workable.WorkQueueEntries;"));
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            }
            Store(parent).YieldNextClaim = false;
            SystemOf(parent).Queue.NotifyDurableWorkAvailable();
            await AssertChargeCompleted(parent, db, id, output: true);
            Assert.Equal(committed ? "peer" : "parent", await Scalar<string>(db, "SELECT Host FROM dbo.Executions WHERE Step = 'charge';"));
        }
        finally
        {
            await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }

    public enum TransactionOutcome
    {
        MissingResult, EmptyResult, CommitTimeout, RollbackTimeout, CommitFailure, CommitCanceled,
        CommitRetry, RollbackRetry, ChangedOutput, RollbackSuccess,
    }

    public static IEnumerable<object[]> TransactionOutcomes() =>
        from outcome in Enum.GetValues<TransactionOutcome>()
        from remote in new[] { false, true }
        select new object[] { outcome, remote };

    [Theory]
    [MemberData(nameof(TransactionOutcomes))]
    public async Task GeneratedWorkflowTransactionOutcomes(TransactionOutcome outcome, bool remote)
    {
        await using var db = await this.OpenConnection();
        // No unique key. A retry of a committed business operation must be observable.
        await Execute(db, "CREATE TABLE dbo.Executions (WorkerId uniqueidentifier, Step varchar(20), Host varchar(20));");
        var attempts = 0;
        var rollbacks = 0;
        async Task<WorkExecutionResult> Finish(IWorkExecutionContext context, SqlConnection connection,
            SqlTransaction transaction, WorkExecutionResult result, CancellationToken token)
        {
            var first = Interlocked.Increment(ref attempts) == 1;
            if (first && outcome is TransactionOutcome.MissingResult or TransactionOutcome.EmptyResult)
            {
                try
                {
                    if (outcome == TransactionOutcome.MissingResult)
                        await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, token);
                    else
                        await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, WorkExecutionResult.Success(), token);
                }
                catch (InvalidOperationException error) when (error.Message.Contains("DispatchEach", StringComparison.Ordinal))
                {
                    await using var probe = connection.CreateCommand();
                    probe.Transaction = transaction;
                    probe.CommandText = "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE WorkerId = @id;";
                    AddParameter(probe, "@id", context.WorkerId.Value);
                    Assert.Equal(1, (int)(await probe.ExecuteScalarAsync(token))!);
                    await transaction.RollbackAsync(CancellationToken.None);
                    Interlocked.Increment(ref rollbacks);
                    throw;
                }
                throw new InvalidOperationException("Completion unexpectedly accepted a missing payload.");
            }

            await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, result, token);
            if (first && outcome is TransactionOutcome.RollbackTimeout or TransactionOutcome.RollbackRetry or TransactionOutcome.RollbackSuccess)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                Interlocked.Increment(ref rollbacks);
            }
            else
            {
                await transaction.CommitAsync(token);
            }
            if (!first) return result;
            switch (outcome)
            {
                case TransactionOutcome.CommitTimeout:
                case TransactionOutcome.RollbackTimeout:
                    throw new TimeoutException("No commit acknowledgment.");
                case TransactionOutcome.CommitCanceled:
                    throw new OperationCanceledException();
                case TransactionOutcome.CommitFailure:
                    return WorkExecutionResult.Failure([WorkMessage.Error("late", "Failed after commit.")]);
                case TransactionOutcome.CommitRetry:
                case TransactionOutcome.RollbackRetry:
                    context.Fail("retry", "Retry requested after completion.", transient: true);
                    break;
                case TransactionOutcome.ChangedOutput:
                    return WorkExecutionResult.Success(WorkOutput.FromValue(new[] { "wrong" }));
            }
            return result;
        }

        ServiceProvider Host(string name) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: true, host: name, finish: Finish))
            .BuildServiceProvider();
        await using var parent = Host("parent");
        await using var peer = Host("peer");
        Store(parent).YieldNextClaim = true;
        if (remote) await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            var host = remote ? peer : parent;
            var owner = SystemOf(host);
            var expectedRollback = outcome is TransactionOutcome.MissingResult or TransactionOutcome.EmptyResult or
                TransactionOutcome.RollbackTimeout or TransactionOutcome.RollbackSuccess or TransactionOutcome.RollbackRetry;
            Store(host).YieldNextClaim = false;
            owner.Queue.NotifyDurableWorkAvailable();
            if (expectedRollback && outcome != TransactionOutcome.RollbackRetry)
            {
                await WaitForWorkerState(owner, id, WorkerState.Failed);
                await TestEventually.Until(async () => await Scalar<int>(db,
                    "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition = 'Failed';") == 1);
                Assert.Equal(1, rollbacks);
                Assert.Empty((await ScheduleRow(Store(parent))).ChildReceipts);
                Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
                var worker = (await owner.Query.Worker(id))!;
                Assert.True((await owner.Workers.Execute(worker.Version, WorkAction.Start)).IsAccepted);
            }
            await TestEventually.Until(async () => (await owner.Query.Worker(id))?.State is
                WorkerState.Completed or WorkerState.Failed or WorkerState.Canceled or WorkerState.Interrupted);
            var final = (await owner.Query.Worker(id))!;
            Assert.Equal(WorkerState.Completed, final.State);
            Assert.Equal(new[] { "invoice", "receipt" }, final.Output!.ToValue<string[]>());
            Assert.Equal("paid", Assert.Single(final.Messages).Code);
            Assert.Equal(expectedRollback ? 2 : 1, attempts);
            Assert.Equal(expectedRollback ? 1 : 0, rollbacks);
            Store(parent).YieldNextClaim = false;
            SystemOf(parent).Queue.NotifyDurableWorkAvailable();
            await AssertChargeCompleted(parent, db, id, output: true);
        }
        finally
        {
            if (remote) await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }
}
