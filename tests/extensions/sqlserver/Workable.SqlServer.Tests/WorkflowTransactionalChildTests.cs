using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Fact]
    public async Task AppendingSiblingReceiptRequiresTheReadRevisionAndTheCallersCommit()
    {
        const string system = "receipts";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .BuildServiceProvider();
        var store = Assert.IsAssignableFrom<IWorkflowReceiptAppender>(provider.GetRequiredService<IWorkPersistenceStore>());
        var run = CreateWorkflowRun(system, "fanout");
        var first = Assert.Single(run.ChildReceipts);
        var sibling = first with
        {
            WorkerId = WorkerId.New(),
            Output = WorkOutput.FromValue(new string('x', 5000) + "\"\\✓"),
            Messages = [WorkMessage.Info("second", "second child")],
        };
        var step = Assert.Single(run.Steps) with
        {
            Kind = WorkflowStepKind.DispatchEach,
            WorkerIds = [first.WorkerId, sibling.WorkerId],
        };
        await store.UpsertWorkflowRun(run with { Steps = [step] });

        async Task<WorkflowRunPersistenceRecord> Read()
        {
            var rows = new List<WorkflowRunPersistenceRecord>();
            await foreach (var item in store.ListWorkflowRuns(new(system))) rows.Add(item);
            return Assert.Single(rows);
        }

        var before = await Read();
        await using (var rollback = await store.BeginWorkflowTransaction(new(system)))
            await store.AppendReceipt(before, sibling, rollback, default);
        var rolledBack = await Read();
        Assert.Equal(before.RunRevision, rolledBack.RunRevision);
        Assert.Equal(first.WorkerId, Assert.Single(rolledBack.ChildReceipts).WorkerId);

        await using (var commit = await store.BeginWorkflowTransaction(new(system)))
        {
            await store.AppendReceipt(before, sibling, commit, default);
            await commit.Commit();
        }

        await using (var stale = await store.BeginWorkflowTransaction(new(system)))
            await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(
                () => store.AppendReceipt(before, sibling, stale, default));
        var after = await Read();
        Assert.Equal(before.RunRevision + 1, after.RunRevision);
        Assert.Equal(step.WorkerIds, Assert.Single(after.Steps).WorkerIds);
        Assert.Equal(step.WorkerIds, after.ChildReceipts.Select(r => r.WorkerId));
        Assert.Equal(sibling.Output, after.ChildReceipts[1].Output);
        Assert.Equal("second", Assert.Single(after.ChildReceipts[1].Messages).Code);
    }

    private static void TransactionGraph(IWorkSystemBuilder builder, string connectionString,
        Func<bool, Task>? boundary = null, bool output = false, string host = "child",
        Func<string, Task>? beforeCompletion = null, bool siblings = false,
        TaskCompletionSource<WorkQueueDurabilityLeaseLostException>? lost = null,
        Func<IWorkExecutionContext, SqlConnection, SqlTransaction, WorkExecutionResult, CancellationToken, Task<WorkExecutionResult>>? finish = null,
        bool transactional = true)
    {
        builder.RequireAuthorization(false);
        var charge = WorkDefinition.Create("charge");
        var send = WorkDefinition.Create("send");
        builder.AddWork(charge, async (context, input, token) =>
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT dbo.Executions VALUES (@id, @step, @host)";
            AddParameter(command, "@id", context.WorkerId.Value);
            var step = input?.ToValue<string>() ?? "charge";
            AddParameter(command, "@step", step);
            AddParameter(command, "@host", host);
            await command.ExecuteNonQueryAsync(token);
            if (beforeCompletion is not null) await beforeCompletion(step);
            var result = output
                ? WorkExecutionResult.Success(WorkOutput.FromValue(new[] { "invoice", "receipt" }), [WorkMessage.Info("paid", "settled")])
                : WorkExecutionResult.Success();
            if (finish is not null) return await finish(context, connection, transaction, result, token);
            if (!transactional)
            {
                await transaction.CommitAsync(token);
                return result;
            }
            try
            {
                if (output)
                    await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, result, token);
                else
                    await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, token);
            }
            catch (WorkQueueDurabilityLeaseLostException error) when (lost is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                lost.TrySetResult(error);
                throw;
            }
            if (boundary is not null) await boundary(false);
            await transaction.CommitAsync(token);
            if (boundary is not null) await boundary(true);
            return result;
        }, c =>
        {
            // A READPAST claim can skip a locked row. Allow another poll
            // within the observation window, including on a remote host.
            c.QueueDurably(fallbackPollingInterval: TimeSpan.FromSeconds(1));
            if (transactional) c.CompleteDurably();
            else c.ConfigureRetention(TimeSpan.FromMilliseconds(250));
            if (finish is not null) c.RetryTransientFailures(1, TimeSpan.FromMilliseconds(10), TimeSpan.Zero);
        });
        builder.AddWork(send, async (context, input, token) =>
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(token);
            await Execute(connection, "INSERT dbo.Executions VALUES (@id, @step, @host)",
                new SqlParameter("@id", context.WorkerId.Value),
                new SqlParameter("@step", input!.ToValue<string>()), new SqlParameter("@host", host));
            return WorkExecutionResult.Success();
        }, c => c.QueueDurably());
        builder.AddWorkflow(WorkflowDefinition.Create("transaction", coordination: WorkflowCoordinationConfiguration.Durable),
            plan =>
            {
                if (siblings)
                {
                    plan.DispatchWork("left", charge, WorkInput.FromValue("left"))
                        .DispatchWork("right", charge, WorkInput.FromValue("right"))
                        .Join("paid").DispatchWork("send", send, WorkInput.FromValue("invoice"));
                    return;
                }
                var batch = plan.DispatchWork<string[]>("charge", charge);
                plan.Join("paid");
                if (output) plan.DispatchEach("send", batch, send, x => x);
                else plan.DispatchWork("send", send, WorkInput.FromValue("invoice"));
            });
    }

    public static IEnumerable<object[]> TransactionOrders() =>
        from restored in new[] { false, true }
        from first in new[] { "left", "right", "both" }
        select new object[] { restored, first };

    [Theory]
    [MemberData(nameof(TransactionOrders))]
    public async Task GeneratedTransactionalSiblingsKeepBothCommits(bool restored, string first)
    {
        var gates = new Dictionary<string, ScheduleGate> { ["left"] = new(), ["right"] = new() };
        ServiceProvider Host(string name) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, host: name,
                beforeCompletion: step => gates[step].Hold(), siblings: true)).BuildServiceProvider();
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        await using var parent = Host("parent");
        await using var a = Host("a");
        await using var b = Host("b");
        var owners = new[] { a, b };
        try
        {
            Store(parent).YieldNextClaim = true;
            foreach (var owner in owners)
            {
                Store(owner).ClaimOne = Store(owner).YieldToSecondHost = Store(owner).YieldNextClaim = true;
                if (!restored) await SystemOf(owner).Start();
            }
            await SystemOf(parent).Start();
            await parent.GetRequiredService<IWorkflowCommandDispatcher>().Start(
                "races", "transaction", WorkflowBlockers.Maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            var initial = await TestEventually.UntilNotNull(async () =>
            {
                var row = await ScheduleRow(Store(parent));
                return row.Steps.Single(s => s.Name == "paid").WorkerIds.Count == 2 ? row : null;
            }, "Both transactions must be pending at the join.");
            if (restored) await SystemOf(parent).Stop();

            foreach (var owner in owners)
            {
                Store(owner).YieldNextClaim = false;
                if (restored) await SystemOf(owner).Start();
                else SystemOf(owner).Queue.NotifyDurableWorkAvailable();
            }
            await Task.WhenAll(gates.Values.Select(g => g.Entered));
            Assert.Empty((await ScheduleRow(Store(parent))).ChildReceipts);
            if (first != "both")
            {
                gates[first].Release();
                await TestEventually.Until(async () => (await ScheduleRow(Store(parent))).ChildReceipts.Count == 1);
                var partial = await ScheduleRow(Store(parent));
                Assert.Equal(first, Assert.Single(partial.ChildReceipts).StepName);
                Assert.Empty(partial.Steps.Single(s => s.Name == "send").WorkerIds);
                Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
                if (restored)
                    await TestEventually.Until(async () => (await ScheduleRow(Store(parent))).Steps.Single(s => s.Name == "paid").WorkerIds.Count == 1);
            }

            foreach (var host in restored ? owners : new[] { parent })
            {
                Store(host).YieldToSecondHost = Store(host).YieldNextClaim = false;
                SystemOf(host).Queue.NotifyDurableWorkAvailable();
            }
            foreach (var gate in gates.Values) gate.Release();
            var final = await TestEventually.UntilNotNull(async () =>
            {
                var row = await ScheduleRow(Store(parent));
                return row.Status == WorkflowRunStatus.Completed ? row : null;
            }, "Two transaction commits must release the join.");
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(3, final.ChildReceipts.Count);
            Assert.Equal(3, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            Assert.Equal(2, await Scalar<int>(db, "SELECT COUNT(DISTINCT Host) FROM dbo.Executions WHERE Step <> 'invoice';"));
            foreach (var step in new[] { "left", "right", "send" })
            {
                var id = Assert.Single(final.Steps.Single(s => s.Name == step).WorkerIds);
                if (step != "send") Assert.Equal(id, Assert.Single(initial.Steps.Single(s => s.Name == step).WorkerIds));
                Assert.Equal(id, Assert.Single(final.ChildReceipts, r => r.StepName == step).WorkerId);
                var key = step == "send" ? "invoice" : step;
                Assert.Equal(id.Value, await Scalar<Guid>(db, $"SELECT WorkerId FROM dbo.Executions WHERE Step = '{key}';"));
            }
        }
        finally
        {
            foreach (var gate in gates.Values) gate.Release();
            await StopStartedSystems(new[] { a, b, parent }.Select(SystemOf));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransactionalWorkflowLeaseReplacementRollsBackStaleBusinessWrite(bool output)
    {
        await using var db = await this.OpenConnection();
        // Intentionally allow duplicate worker IDs. Only the lease check protects the business write.
        await Execute(db, "CREATE TABLE dbo.Executions (WorkerId uniqueidentifier, Step varchar(20), Host varchar(20));");
        var staged = new ScheduleGate();
        var lost = new TaskCompletionSource<WorkQueueDurabilityLeaseLostException>(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceProvider Host(string name) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: output, host: name,
                beforeCompletion: name == "stale" ? _ => staged.Hold() : null, lost: lost)).BuildServiceProvider();
        await using var parent = Host("parent");
        await using var stale = Host("stale");
        await using var peer = Host("peer");
        Store(parent).YieldNextClaim = Store(peer).YieldNextClaim = true;
        Store(stale).YieldToSecondHost = true;
        await SystemOf(peer).Start();
        await SystemOf(stale).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            SystemOf(stale).Queue.NotifyDurableWorkAvailable();
            await staged.Entered;
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await TestEventually.Until(async () => (await ScheduleRow(Store(parent))).ChildReceipts.Any(r => r.WorkerId == id));
            staged.Release();
            Assert.Equal(id, Assert.Single((await lost.Task.WaitAsync(TimeSpan.FromSeconds(10))).Leases).WorkerId);
            Store(parent).YieldNextClaim = false;
            SystemOf(parent).Queue.NotifyDurableWorkAvailable();
            await AssertChargeCompleted(parent, db, id, output);
            Assert.Equal("peer", await Scalar<string>(db, "SELECT Host FROM dbo.Executions WHERE Step = 'charge';"));
        }
        finally
        {
            staged.Release();
            foreach (var host in new[] { stale, peer, parent }) await SystemOf(host).Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransactionalWorkflowReceiptRejectionRollsBackAndAllowsRetry(bool output)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        ServiceProvider Host(string name) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: output, host: name))
            .BuildServiceProvider();
        await using var parent = Host("parent");
        await using var peer = Host("peer");
        Store(parent).YieldNextClaim = Store(peer).YieldNextClaim = true;
        await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            var prior = await ScheduleRow(Store(parent));
            await Execute(db, """
                ALTER TABLE workable.WorkflowRuns ADD CONSTRAINT RejectChildReceipt
                CHECK (ChildReceiptsJson IS NULL OR ChildReceiptsJson = N'[]');
                """);
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await WaitForWorkerState(SystemOf(peer), id, WorkerState.Failed);
            await TestEventually.Until(async () => await Scalar<int>(db,
                "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition = 'Failed';") == 1);
            var failed = await ScheduleRow(Store(parent));
            Assert.Equal(prior.RunRevision, failed.RunRevision);
            Assert.Empty(failed.ChildReceipts);
            Assert.Empty(failed.Steps.Single(s => s.Name == "send").WorkerIds);
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            Assert.Equal(id.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM workable.WorkQueueEntries;"));

            await Execute(db, "ALTER TABLE workable.WorkflowRuns DROP CONSTRAINT RejectChildReceipt;");
            Store(parent).YieldNextClaim = false;
            var worker = (await SystemOf(peer).Query.Worker(id))!;
            Assert.True((await SystemOf(peer).Workers.Execute(worker.Version, WorkAction.Start)).IsAccepted);
            await AssertChargeCompleted(parent, db, id, output);
        }
        finally
        {
            await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }

    private const string ExecutionLedger =
        "CREATE TABLE dbo.Executions (WorkerId uniqueidentifier NOT NULL, Step varchar(20), Host varchar(20));";

    private static async Task<WorkerId> StartCharge(ServiceProvider parent)
    {
        var started = await parent.GetRequiredService<IWorkflowCommandDispatcher>().Start(
            "races", "transaction", WorkflowBlockers.Maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        var row = await TestEventually.UntilNotNull(async () =>
        {
            var saved = await ScheduleRow(Store(parent));
            return saved.Steps.Single(s => s.Name == "paid").Status == WorkflowStepRunStatus.Running ? saved : null;
        }, "The parent did not reach the join.");
        Assert.Equal(started.RunId, row.RunId);
        Assert.Empty(row.ChildReceipts);
        Assert.Empty(row.Steps.Single(s => s.Name == "send").WorkerIds);
        return Assert.Single(row.Steps.Single(s => s.Name == "charge").WorkerIds);
    }

    private static async Task AssertChargeCompleted(ServiceProvider owner, SqlConnection db, WorkerId charge, bool output)
    {
        WorkflowRunPersistenceRecord final;
        try
        {
            final = await TestEventually.UntilNotNull(async () =>
            {
                var saved = await ScheduleRow(Store(owner));
                return saved.Status == WorkflowRunStatus.Completed ? saved : null;
            }, "The parent did not advance from the committed charge.");
        }
        catch (Xunit.Sdk.TrueException)
        {
            var saved = await ScheduleRow(Store(owner));
            var live = WorkflowStatus(SystemOf(owner), saved.RunId) ?? "absent";
            var rows = await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;");
            var steps = string.Join(", ", saved.Steps.Select(s => $"{s.Name}={s.Status}"));
            throw new Xunit.Sdk.XunitException($"Charge did not advance. Live={live}, stored={saved.Status}, " +
                $"revision={saved.RunRevision}, receipts={saved.ChildReceipts.Count}, rows={rows}, {steps}.");
        }
        await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
        await AssertChargeResult(final, db, charge, output);
    }

    private static async Task AssertChargeResult(WorkflowRunPersistenceRecord final, SqlConnection db, WorkerId charge, bool output)
    {
        Assert.Equal(charge, Assert.Single(final.Steps.Single(s => s.Name == "charge").WorkerIds));
        Assert.Equal(charge.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM dbo.Executions WHERE Step = 'charge';"));
        var sends = final.Steps.Single(s => s.Name == "send").WorkerIds;
        var expected = output ? new[] { "invoice", "receipt" } : new[] { "invoice" };
        Assert.Equal(expected.Length, sends.Count);
        for (var i = 0; i < sends.Count; i++)
            Assert.Equal(sends[i].Value, await Scalar<Guid>(db, $"SELECT WorkerId FROM dbo.Executions WHERE Step = '{expected[i]}';"));
        Assert.Equal(expected.Length + 1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
        Assert.Equal(expected.Length + 1, final.ChildReceipts.Count);
        if (output)
        {
            var receipt = Assert.Single(final.ChildReceipts, r => r.WorkerId == charge);
            Assert.Equal(expected, receipt.Output!.ToValue<string[]>());
            Assert.Equal("paid", Assert.Single(receipt.Messages).Code);
        }
        Assert.All(final.Steps, s => Assert.Equal(WorkflowStepRunStatus.Completed, s.Status));
        Assert.All(final.ChildReceipts, r => Assert.Equal(WorkerState.Completed, r.State));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TransactionalWorkflowCrashPreservesOnlyCommittedBusinessWork(bool committed, bool output)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: output, host: "replacement"))
            .BuildServiceProvider();
        await using var parent = Host();
        Store(parent).YieldNextClaim = true;
        await SystemOf(parent).Start();
        var id = await StartCharge(parent);
        await SystemOf(parent).Stop();
        await this.CrashAt((committed, output) switch
        {
            (true, true) => CrashPoint.AfterResultCommit,
            (false, true) => CrashPoint.BeforeResultCommit,
            (true, false) => CrashPoint.AfterBusinessCommit,
            _ => CrashPoint.BeforeBusinessCommit,
        });
        var saved = await ScheduleRow(Store(parent));
        Assert.Equal(committed ? 1 : 0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
        Assert.Equal(committed ? 0 : 1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        Assert.Equal(committed ? 1 : 0, saved.ChildReceipts.Count);
        if (committed) Assert.Equal(id, Assert.Single(saved.ChildReceipts).WorkerId);
        Assert.Empty(saved.Steps.Single(s => s.Name == "send").WorkerIds);

        await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
        await using var recovery = Host();
        await SystemOf(recovery).Start();
        try
        {
            await AssertChargeCompleted(recovery, db, id, output);
            Assert.Equal(committed ? "child" : "replacement", await Scalar<string>(db, "SELECT Host FROM dbo.Executions WHERE Step = 'charge';"));
        }
        finally
        {
            await SystemOf(recovery).Stop();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TransactionalWorkflowChildCommitsBeforeReturningToExecutor(bool remote, bool output)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var before = new ScheduleGate();
        var after = new ScheduleGate();
        ServiceProvider Host(string name) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString,
                committed => (committed ? after : before).Hold(), output, name)).BuildServiceProvider();
        await using var parent = Host("parent");
        await using var peer = Host("peer");
        Store(parent).YieldNextClaim = true;
        if (remote)
        {
            Store(peer).YieldToSecondHost = true;
            await SystemOf(peer).Start();
        }
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            var workerHost = remote ? peer : parent;
            Store(workerHost).YieldNextClaim = false;
            SystemOf(workerHost).Queue.NotifyDurableWorkAvailable();
            await before.Entered;
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WITH (READPAST, READCOMMITTEDLOCK);"));
            before.Release();
            await after.Entered;
            Assert.Equal(remote ? "peer" : "parent", await Scalar<string>(db, "SELECT Host FROM dbo.Executions WHERE Step = 'charge';"));
            var saved = await ScheduleRow(Store(parent));
            Assert.Contains(saved.ChildReceipts, r => r.WorkerId == id && r.State == WorkerState.Completed);
            // The parent can finish from SQL while the peer is still inside the executor.
            if (!remote) after.Release();
            Store(parent).YieldNextClaim = false;
            SystemOf(parent).Queue.NotifyDurableWorkAvailable();
            await AssertChargeCompleted(parent, db, id, output);
            if (remote)
            {
                Assert.Equal(WorkerState.Running, (await SystemOf(peer).Query.Worker(id))!.State);
                Assert.Null(WorkflowStatus(SystemOf(peer), saved.RunId));
                var completed = await ScheduleRow(Store(parent));
                after.Release();
                await WaitForWorkerState(SystemOf(peer), id, WorkerState.Completed);
                Assert.Equal(completed.RunRevision, (await ScheduleRow(Store(parent))).RunRevision);
            }
        }
        finally
        {
            before.Release();
            after.Release();
            if (remote) await SystemOf(peer).Stop();
            await SystemOf(parent).Stop();
        }
    }
}
