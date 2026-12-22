using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    public enum CrashPoint { Approval, Withdrawal, BeforeReceipt, AfterReceipt, BeforeDispatch, AfterDispatch, BeforeBusinessCommit, AfterBusinessCommit, BeforeResultCommit, AfterResultCommit }

    private sealed class ObservedTransaction(IWorkflowPersistenceTransaction inner, Func<bool, Task> boundary)
        : IWorkflowPersistenceTransaction
    {
        public IWorkflowPersistenceTransaction Inner => inner;
        public bool Dispatching { get; set; }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        public async Task Commit(CancellationToken token)
        {
            if (this.Dispatching) await boundary(false);
            await inner.Commit(token);
            if (this.Dispatching) await boundary(true);
        }
    }

    private static void CrashGraph(IWorkSystemBuilder builder, string connectionString, ScheduleGate? executing = null)
    {
        builder.RequireAuthorization(false);
        var source = WorkDefinition.Create("source");
        var send = WorkDefinition.Create("send");
        async Task Record(string step, WorkerId worker)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await Execute(connection, "INSERT dbo.Executions (Step, WorkerId) VALUES (@step,@id)",
                new SqlParameter("@step", step), new SqlParameter("@id", worker.Value));
        }

        builder.AddWork(source, async (context, _, _) =>
        {
            Assert.Equal("approved", context.Resolution?.Response);
            await Record("source", context.WorkerId);
            if (executing is not null) await executing.Hold();
            return WorkExecutionResult.Success(WorkOutput.FromValue(new[] { "invoice" }));
        }, c => c.QueueDurably().RequireApproval());
        builder.AddWork(send, async (context, input, _) =>
        {
            Assert.Equal("invoice", input!.ToValue<string>());
            await Record("send", context.WorkerId);
            return WorkExecutionResult.Success();
        }, c => c.QueueDurably());
        builder.AddWorkflow(WorkflowDefinition.Create("crash", coordination: WorkflowCoordinationConfiguration.Durable),
            plan =>
            {
                var batch = plan.DispatchWork<string[]>("source", source);
                plan.Join("ready").DispatchEach("send", batch, send, x => x);
            });
    }

    // dotnet test uses testhost. Only the child launched below runs this entry point.
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--publication-peer", _, _, "obligation"])
            return await ObligationPeer();
        if (args is ["--publication-peer", var width, var count, var mode])
            return await PublicationPeer(int.Parse(width), int.Parse(count), mode);
        if (args is not ["--workflow-host", var name] || !Enum.TryParse<CrashPoint>(name, out var point)) return 2;
        var connectionString = (await Console.In.ReadLineAsync())!;
        if (point is CrashPoint.BeforeBusinessCommit or CrashPoint.AfterBusinessCommit or CrashPoint.BeforeResultCommit or CrashPoint.AfterResultCommit)
        {
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var child = new ServiceCollection().AddWorkableSqlServerDurableQueue(connectionString, SchemaName)
                .AddWorkableSystem("races", b => TransactionGraph(b, connectionString, async committed =>
                {
                    if (committed != (point is CrashPoint.AfterBusinessCommit or CrashPoint.AfterResultCommit)) return;
                    barrier.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan);
                }, output: point is CrashPoint.BeforeResultCommit or CrashPoint.AfterResultCommit)).BuildServiceProvider();
            await SystemOf(child).Start();
            await barrier.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Console.WriteLine("READY " + point);
            await Console.Out.FlushAsync();
            await Console.In.ReadLineAsync();
            return 3;
        }
        var services = new ServiceCollection().AddWorkableSqlServerDurableQueue(connectionString, SchemaName);
        var factory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        var target = point switch
        {
            CrashPoint.Approval => WorkerState.Queued,
            CrashPoint.Withdrawal => WorkerState.Canceled,
            _ => WorkerState.Paused,
        };
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)factory(sp), target, true));
        using var provider = services.AddWorkableSystem("races", b => CrashGraph(b, connectionString)).BuildServiceProvider();
        var store = (FaultingSqlLifecycleStore)provider.GetRequiredService<IWorkPersistenceStore>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task StopHere()
        {
            reached.TrySetResult();
            return hold.Task;
        }
        store.YieldToSecondHost = true;
        store.AfterCommit = StopHere;
        store.WorkflowWriteBoundary = (row, committed) =>
            row.ChildReceipts.Count == 1 && point == (committed ? CrashPoint.AfterReceipt : CrashPoint.BeforeReceipt)
                ? StopHere() : Task.CompletedTask;
        store.DispatchCommitBoundary = committed =>
            point == (committed ? CrashPoint.AfterDispatch : CrashPoint.BeforeDispatch) ? StopHere() : Task.CompletedTask;

        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var commands = provider.GetRequiredService<IWorkflowCommandDispatcher>();
        var started = await commands.Start("races", "crash", WorkflowBlockers.Maker,
            new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        var run = started.RunId!.Value;
        await TestEventually.Until(() => WorkflowStatus(system, run) == "Blocked");
        var id = Assert.Single(WorkflowStepWorkerIds(system, run, "source"));
        var pending = (await system.Query.Worker(id))!;
        var reviewer = await system.CreateSession(Reviewer("checker"));
        var decision = point == CrashPoint.Withdrawal ? WorkAction.Cancel : WorkAction.Approve;
        var action = reviewer.Workers.Execute(pending.Version, new WorkerActionRequest(decision, "approved"));
        if (await Task.WhenAny(action, reached.Task) == action) Assert.True((await action).IsAccepted);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Console.WriteLine("READY " + pending.Suspension!.Id);
        await Console.Out.FlushAsync();
        // EOF also terminates the helper if the test driver vanishes.
        await Console.In.ReadLineAsync();
        return 3;
    }

    private async Task<string> CrashAt(CrashPoint point)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(WorkableSqlServerPersistenceTests).Assembly.Location, "--workflow-host", point.ToString() },
        };
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteLineAsync(this.ConnectionString);
            await process.StandardInput.FlushAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith("READY ", StringComparison.Ordinal)) return line[6..];
            }
            throw new InvalidOperationException($"Workflow host exited before {point}. {await errors}");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task AlreadyRunningPeerCleansUpReceiptedChildAfterHostCrash()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, "CREATE TABLE dbo.Executions (Step varchar(10), WorkerId uniqueidentifier);");
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => CrashGraph(b, this.ConnectionString)).BuildServiceProvider();
        await using var peer = Host();
        await using var replacement = Host();
        var store = Store(peer);
        store.YieldNextClaim = true;
        await SystemOf(peer).Start();
        try
        {
            await this.CrashAt(CrashPoint.AfterReceipt);
            var saved = await ScheduleRow(store);
            var child = Assert.Single(saved.ChildReceipts).WorkerId;
            Assert.Null(WorkflowStatus(SystemOf(peer), saved.RunId));
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            store.YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            Assert.Equal(saved.RunRevision, (await ScheduleRow(store)).RunRevision);

            await SystemOf(replacement).Start();
            await TestEventually.Until(async () => (await ScheduleRow(store)).Status == WorkflowRunStatus.Completed);
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(child.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM dbo.Executions WHERE Step = 'source';"));
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Step = 'send';"));
            Assert.Equal(2, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
        }
        finally
        {
            if (SystemOf(replacement).State == WorkSystemState.Started) await SystemOf(replacement).Stop();
            await SystemOf(peer).Stop();
        }
    }

    [Theory]
    [InlineData(CrashPoint.Approval)]
    [InlineData(CrashPoint.Withdrawal)]
    [InlineData(CrashPoint.BeforeReceipt)]
    [InlineData(CrashPoint.AfterReceipt)]
    [InlineData(CrashPoint.BeforeDispatch)]
    [InlineData(CrashPoint.AfterDispatch)]
    public async Task RecoverAfterWorkflowHostCrash(CrashPoint point)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, "CREATE TABLE dbo.Executions (Step varchar(10), WorkerId uniqueidentifier);");
        var request = await this.CrashAt(point);
        await using var replacement = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("races", b => CrashGraph(b, this.ConnectionString)).BuildServiceProvider();
        var store = replacement.GetRequiredService<IWorkPersistenceStore>();
        var saved = await ScheduleRow(store);
        var source = Assert.Single(saved.Steps.Single(s => s.Name == "source").WorkerIds);
        var send = saved.Steps.Single(s => s.Name == "send");
        var withdrawn = point == CrashPoint.Withdrawal;
        Assert.Equal(point >= CrashPoint.AfterReceipt ? 1 : 0, saved.ChildReceipts.Count);
        Assert.Equal(point == CrashPoint.AfterDispatch ? 1 : 0, send.WorkerIds.Count);
        Assert.Equal(point >= CrashPoint.BeforeReceipt ? 1 : 0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
        await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
        var system = replacement.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        if (withdrawn)
        {
            await WaitForWorkerState(system, source, WorkerState.Canceled);
            Assert.Equal("Blocked", WorkflowStatus(system, saved.RunId));
            Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(system, saved.RunId, "Cancel")));
        }
        await TestEventually.Until(() => WorkflowStatus(system, saved.RunId) == (withdrawn ? "Canceled" : "Completed"),
            $"Expected recovery after {point}.");
        await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
        var final = await ScheduleRow(store);
        Assert.Equal(withdrawn ? WorkflowRunStatus.Canceled : WorkflowRunStatus.Completed, final.Status);
        var audit = Assert.Single(await system.Workers.ApprovalHistory(source));
        Assert.Equal(request, audit.Request.Id.ToString());
        Assert.Equal(withdrawn ? "Withdrawn" : "Approve", audit.Decision);
        Assert.Equal(withdrawn ? 0 : point == CrashPoint.BeforeReceipt ? 2 : 1,
            await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Step='source';"));
        Assert.Equal(0, await Scalar<int>(db, $"SELECT COUNT(*) FROM dbo.Executions WHERE Step='source' AND WorkerId <> '{source.Value:D}';"));
        Assert.Equal(withdrawn ? 0 : 1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Step='send';"));
        if (!withdrawn)
        {
            var sent = Assert.Single(final.Steps.Single(s => s.Name == "send").WorkerIds);
            if (point == CrashPoint.AfterDispatch) Assert.Equal(Assert.Single(send.WorkerIds), sent);
            Assert.Equal(sent.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM dbo.Executions WHERE Step='send';"));
        }
        await system.Stop();
    }

    [Fact]
    public async Task TransactionallyCompletedWorkflowChildCanPublishAfterDeletingItsQueueRow()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, "CREATE TABLE dbo.Executions (WorkerId uniqueidentifier PRIMARY KEY);");
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("races", builder =>
            {
                builder.RequireAuthorization(false);
                var child = WorkDefinition.Create("publish");
                builder.AddWork(child, async (context, _, token) =>
                {
                    await using var connection = await this.OpenConnection();
                    await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "INSERT dbo.Executions VALUES (@id)";
                    AddParameter(command, "@id", context.WorkerId.Value);
                    await command.ExecuteNonQueryAsync(token);
                    await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, token);
                    await transaction.CommitAsync(token);
                    return WorkExecutionResult.Success();
                }, c => c.QueueDurably().CompleteDurably());
                builder.AddWorkflow(WorkflowDefinition.Create("publish-order", coordination: WorkflowCoordinationConfiguration.Durable),
                    plan => plan.DispatchWork("publish", child));
            }).BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var started = await provider.GetRequiredService<IWorkflowCommandDispatcher>().Start(
            "races", "publish-order", WorkflowBlockers.Maker,
            new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
        await TestEventually.Until(() => WorkflowStatus(system, started.RunId!.Value) == "Completed");
        var saved = await ScheduleRow(provider.GetRequiredService<IWorkPersistenceStore>());
        var receipt = Assert.Single(saved.ChildReceipts);
        Assert.Equal(WorkerState.Completed, receipt.State);
        Assert.Equal(receipt.WorkerId.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM dbo.Executions;"));
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        await system.Stop();
    }

    [Fact]
    public async Task WorkflowRevisionUpgradePreservesRunsAndFencesStaleUpdatesAndDeletes()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var run = CreateWorkflowRun("races", "prior");
        await store.UpsertWorkflowRun(run);
        await Execute(db, """
            ALTER TABLE workable.WorkflowRuns DROP CONSTRAINT DF_WorkableWorkflowRuns_RunRevision;
            ALTER TABLE workable.WorkflowRuns DROP COLUMN RunRevision;
            UPDATE workable.SchemaVersion SET Version = 4 WHERE Component = N'WorkflowPersistence';
            """);
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var original = await ScheduleRow(store);
        Assert.Equal(1, original.RunRevision);
        Assert.Equal(run.RunId, original.RunId);
        Assert.Equal(Assert.Single(run.ChildReceipts).WorkerId, Assert.Single(original.ChildReceipts).WorkerId);
        await store.UpsertWorkflowRun(original with { PendingControlAction = "Cancel" });
        var staleDelete = new WorkflowPersistenceDeleteRequest(run.RunId) { RunRevision = original.RunRevision };
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => store.DeleteWorkflowRun(staleDelete));
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => store.UpsertWorkflowRun(original));
        var current = await ScheduleRow(store);
        Assert.Equal(2, current.RunRevision);
        Assert.Equal("Cancel", current.PendingControlAction);
        await store.DeleteWorkflowRun(staleDelete with { RunRevision = current.RunRevision });
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => store.UpsertWorkflowRun(original));
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
    }

    [Fact]
    public async Task ExpiredWorkflowOwnerCannotPublishReceiptWhileReplacementExecutes()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, "CREATE TABLE dbo.Executions (Step varchar(10), WorkerId uniqueidentifier);");
        await this.CrashAt(CrashPoint.Approval);
        const string expire = "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());";
        await Execute(db, expire);
        await using var first = this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => CrashGraph(b, this.ConnectionString)).BuildServiceProvider();
        var old = first.GetRequiredService<IWorkSystemRegistry>().Default;
        var store = Assert.IsType<FaultingSqlLifecycleStore>(first.GetRequiredService<IWorkPersistenceStore>());
        var publishing = new ScheduleGate();
        var executing = new ScheduleGate();
        store.YieldToSecondHost = true;
        store.WorkflowWriteBoundary = (row, saved) => !saved && row.ChildReceipts.Count == 1
            ? publishing.Hold() : Task.CompletedTask;
        var run = (await ScheduleRow(store)).RunId;
        await using var second = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("races", b => CrashGraph(b, this.ConnectionString, executing)).BuildServiceProvider();
        var current = second.GetRequiredService<IWorkSystemRegistry>().Default;
        try
        {
            await old.Start();
            await publishing.Entered;
            await Execute(db, expire);
            await current.Start();
            await executing.Entered;
            var claimed = await ScheduleRow(store);
            Assert.Empty(claimed.ChildReceipts);
            publishing.Release();
            await TestEventually.Until(async () => WorkflowStatus(old, run) is null ||
                (await ScheduleRow(store)).ChildReceipts.Count > 0);
            var fenced = await ScheduleRow(store);
            Assert.Empty(fenced.ChildReceipts);
            Assert.Equal(claimed.RunRevision, fenced.RunRevision);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        }
        finally
        {
            publishing.Release();
            executing.Release();
        }
        await TestEventually.Until(() => WorkflowStatus(current, run) == "Completed");
        await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
        Assert.Equal(WorkflowRunStatus.Completed, (await ScheduleRow(store)).Status);
        Assert.Equal(2, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Step='source';"));
        Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(DISTINCT WorkerId) FROM dbo.Executions WHERE Step='source';"));
        Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Step='send';"));
        await old.Stop();
        await current.Stop();
    }

    [Fact]
    public async Task CompetingRecoveryCannotReplaceCommittedDispatch()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, "CREATE TABLE dbo.Executions (Step varchar(10), WorkerId uniqueidentifier);");
        await this.CrashAt(CrashPoint.BeforeDispatch);
        await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
        await using var first = this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b => CrashGraph(b, this.ConnectionString)).BuildServiceProvider();
        var slow = first.GetRequiredService<IWorkSystemRegistry>().Default;
        var store = Assert.IsType<FaultingSqlLifecycleStore>(first.GetRequiredService<IWorkPersistenceStore>());
        var gate = new ScheduleGate();
        store.BeforeDispatch = () => gate.Hold();
        store.YieldNextClaim = true;
        var run = (await ScheduleRow(store)).RunId;
        await slow.Start();
        await using var second = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem("races", b => CrashGraph(b, this.ConnectionString)).BuildServiceProvider();
        var fast = second.GetRequiredService<IWorkSystemRegistry>().Default;
        WorkerId sent;
        try
        {
            await gate.Entered;
            await fast.Start();
            await TestEventually.Until(() => WorkflowStatus(fast, run) == "Completed");
            sent = Assert.Single(WorkflowStepWorkerIds(fast, run, "send"));
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
        }
        finally
        {
            gate.Release();
        }
        await TestEventually.Until(() => WorkflowStatus(slow, run) is null);
        var final = await ScheduleRow(store);
        Assert.Equal(WorkflowRunStatus.Completed, final.Status);
        Assert.Equal(sent, Assert.Single(final.Steps.Single(s => s.Name == "send").WorkerIds));
        Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Step='send';"));
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        await slow.Stop();
        await fast.Stop();
    }
}
