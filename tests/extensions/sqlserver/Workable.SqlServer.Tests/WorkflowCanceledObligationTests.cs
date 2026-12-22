using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    private static void ObligationGraph(IWorkSystemBuilder builder, string connection, string kind, ScheduleGate? returning = null)
    {
        builder.RequireAuthorization(false);
        var work = WorkDefinition.Create("obligation");
        builder.AddWork(work, async (context, _, token) =>
        {
            await using var destination = new SqlConnection(connection);
            await destination.OpenAsync(token);
            await Execute(destination, "INSERT dbo.Obligations VALUES (@id, N'outstanding');",
                new SqlParameter("@id", context.WorkerId.Value));
            if (kind is "external" or "resolution")
            {
                await context.Checkpoints.Save("reconcile", token);
                context.Suspend("Check destination before reconciliation", requireApproval: kind == "external");
            }
            if (kind == "retry") context.Fail("retry", "Try again", transient: true);
            if (kind == "failed") return WorkExecutionResult.Failure([WorkMessage.Error("failed", "Review")]);
            if (kind == "returning") await returning!.Hold();
            if (kind == "running") await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return WorkExecutionResult.Success();
        }, c =>
        {
            c.QueueDurably();
            if (kind == "approval") c.RequireApproval().DoNotStart();
            if (kind is "external" or "resolution") c.EnableCheckpoints().EnableSuspensions();
            if (kind == "retry") c.RetryTransientFailures(1, TimeSpan.FromMinutes(30), TimeSpan.Zero, TimeSpan.FromMinutes(30));
        }, auth => auth.AllowOperationsToGroups(["reviewer"], WorkOperationPermissions.Approve | WorkOperationPermissions.Resolve));
        builder.AddWorkflow(WorkflowDefinition.Create("obligations", coordination: WorkflowCoordinationConfiguration.Durable),
            plan => plan.DispatchWork("child", work).Join("wait"));
    }

    [Theory]
    [InlineData("approval", "before")]
    [InlineData("approval", "during")]
    [InlineData("approval", "after")]
    [InlineData("returning", "idle")]
    [InlineData("running", "idle")]
    [InlineData("external", "idle")]
    [InlineData("retry", "idle")]
    [InlineData("failed", "idle")]
    [InlineData("failed", "restart")]
    [InlineData("retry", "push")]
    [InlineData("resolution", "resolve")]
    public async Task RemoteCancellationStopsLiveChildAndFencesReview(string kind, string review)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        await Execute(db, "CREATE TABLE dbo.Obligations (WorkerId uniqueidentifier, Status nvarchar(64));");
        await using var parent = this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddWorkableSystem("races", b => ObligationGraph(b, this.ConnectionString, kind)).BuildServiceProvider();
        var returning = new ScheduleGate();
        await using var peer = this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddSingleton<IWorkAuthorizationGroupProvider, OutageGroups>()
            .AddWorkableSystem("races", b =>
            {
                ObligationGraph(b, this.ConnectionString, kind, returning);
                b.RequireAuthorization();
                b.ConfigureAuthorization(a => a.SystemAdministrators("ops")
                    .AllowControlSystemToGroups("ops").AllowOperateAllWorkToGroups("ops").AllowReadAllWorkToGroups("ops", "read"));
            }).BuildServiceProvider();
        var store = Store(parent);
        store.YieldNextClaim = true;
        var owner = SystemOf(peer);
        var gate = new ScheduleGate();
        await owner.Start();
        await SystemOf(parent).Start();
        try
        {
            var commands = parent.GetRequiredService<IWorkflowCommandDispatcher>();
            var run = await commands.Start("races", "obligations", WorkflowBlockers.Maker,
                new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            Assert.True(run.IsSuccess, run.ErrorMessage);
            await TestEventually.Until(async () => (await ScheduleRow(store)).Steps[0].WorkerIds.Count == 1);
            var id = (await ScheduleRow(store)).Steps[0].WorkerIds.Single();
            var checker = await owner.CreateSession(Reviewer("checker"));
            checker.Queue.NotifyDurableWorkAvailable();
            var reader = await owner.CreateSession(Reviewer("reader"));
            await TestEventually.Until(async () => (await checker.Query.Worker(id))?.State == (kind switch
            {
                "failed" => WorkerState.Failed,
                "retry" => WorkerState.Retrying,
                "running" or "returning" => WorkerState.Running,
                _ => WorkerState.Suspended,
            }));
            if (kind == "running")
                await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Obligations;") == 1);
            if (kind == "returning") await returning.Entered;
            var original = (await checker.Query.Worker(id))!;
            var approve = new WorkerActionRequest(WorkAction.Approve, "checked");
            Task<WorkActionOutcome>? competing = null;
            if (kind == "approval")
            {
                Assert.Equal(WorkActionStatus.Unauthorized, (await reader.Workers.Execute(original.Version, approve)).Status);
                if (review == "during")
                {
                    Store(peer).BeforeApproval = () => gate.Hold();
                    competing = checker.Workers.Execute(original.Version, approve);
                    await gate.Entered;
                }
                if (review == "before") Assert.True((await checker.Workers.Execute(original.Version, approve)).IsAccepted);
            }
            var cancel = await commands.Execute("races", run.RunId!.Value, WorkflowRunAction.Cancel, WorkflowBlockers.Maker);
            Assert.True(cancel.IsSuccess, cancel.ErrorMessage);
            await TestEventually.Until(async () => (await ScheduleRow(store)).Status == WorkflowRunStatus.Canceled);
            gate.Release();
            returning.Release();
            if (review == "after") competing = checker.Workers.Execute(original.Version, approve);
            if (competing is not null) Assert.False((await competing).IsAccepted);
            if (review is "restart" or "push" or "resolve")
            {
                var action = review switch { "restart" => WorkAction.Start, "push" => WorkAction.Push, _ => WorkAction.Resolve };
                var rejected = await checker.Workers.Execute(original.Version, new WorkerActionRequest(action, "checked"));
                Assert.False(rejected.IsAccepted);
            }
            await TestEventually.Until(async () => (await checker.Query.Worker(id))?.State == WorkerState.Canceled,
                "Remote owner must settle the worker.", timeout: TimeSpan.FromSeconds(12));
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            if (original.Suspension is { IsApproval: true } pending)
            {
                Assert.Empty(await reader.Workers.ApprovalHistory(id));
                var audit = Assert.Single(await checker.Workers.ApprovalHistory(id));
                Assert.Equal(review == "before" ? "Approve" : "Withdrawn", audit.Decision);
                Assert.Equal(pending.Id, audit.Request.Id);
            }
            if (kind == "resolution")
            {
                Assert.Empty(await checker.Workers.ApprovalHistory(id));
                Assert.NotNull((await checker.Query.Worker(id))!.CheckpointAt);
            }
            Assert.Equal(kind == "approval" ? 0 : 1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Obligations;"));
        }
        finally
        {
            gate.Release();
            returning.Release();
            await owner.Stop();
            await SystemOf(parent).Stop();
        }
    }

    [Fact]
    public async Task ReclaimWithdrawalAfterCancellationReceiptBeforeQueueCleanup()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddWorkableSystem("races", b => ObligationGraph(b, this.ConnectionString, "approval")).BuildServiceProvider();
        await using var parent = Host();
        await using var peer = Host();
        var system = SystemOf(parent);
        var gate = new ScheduleGate();
        var store = Store(parent);
        store.BeforeFinalDelete = () => gate.Hold();
        await system.Start();
        try
        {
            var commands = parent.GetRequiredService<IWorkflowCommandDispatcher>();
            var run = await commands.Start("races", "obligations", WorkflowBlockers.Maker,
                new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            await TestEventually.Until(() => WorkflowStatus(system, run.RunId!.Value) == "Blocked");
            var cancel = await commands.Execute("races", run.RunId!.Value, WorkflowRunAction.Cancel, WorkflowBlockers.Maker);
            Assert.True(cancel.IsSuccess, cancel.ErrorMessage);
            await gate.Entered;
            var saved = await ScheduleRow(store);
            Assert.Equal(WorkflowRunStatus.Canceled, saved.Status);
            var receipt = Assert.Single(saved.ChildReceipts);
            Assert.Equal(WorkerState.Canceled, receipt.State);
            var prior = Assert.Single(await system.Workers.ApprovalHistory(receipt.WorkerId));
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(second,-1,SYSDATETIMEOFFSET());");
            await SystemOf(peer).Start();
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0,
                "Replacement must finish cleanup while the old owner is still held.", timeout: TimeSpan.FromSeconds(4));
            gate.Release();
            var audit = Assert.Single(await SystemOf(peer).Workers.ApprovalHistory(receipt.WorkerId));
            Assert.Equal("Withdrawn", audit.Decision);
            Assert.Equal(prior.Request.Id, audit.Request.Id);
        }
        finally
        {
            gate.Release();
            if (SystemOf(peer).State == WorkSystemState.Started) await SystemOf(peer).Stop();
            await system.Stop();
        }
    }

    private static async Task<int> ObligationPeer()
    {
        var connection = (await Console.In.ReadLineAsync())!;
        var kind = (await Console.In.ReadLineAsync())!;
        using var host = new ServiceCollection().AddWorkableSqlServerDurableQueue(connection, SchemaName)
            .AddWorkableSystem("races", b => ObligationGraph(b, connection, kind)).BuildServiceProvider();
        var system = SystemOf(host);
        await system.Start();
        Console.WriteLine("ready");
        if (await Console.In.ReadLineAsync() is not { } id) return 1;
        system.Queue.NotifyDurableWorkAvailable();
        var worker = new WorkerId(Guid.Parse(id));
        await TestEventually.Until(async () => (await system.Query.Worker(worker))?.State == (kind switch
        {
            "failed" => WorkerState.Failed,
            "retry" => WorkerState.Retrying,
            _ => WorkerState.Suspended,
        }));
        Console.WriteLine("held");
        await Console.In.ReadLineAsync();
        return 1;
    }

    [Theory]
    [InlineData("external")]
    [InlineData("retry")]
    [InlineData("failed")]
    [InlineData("approval")]
    public async Task CanceledParentSettlesOutstandingChildAfterOwnerDeath(string kind)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        await Execute(db, "CREATE TABLE dbo.Obligations (WorkerId uniqueidentifier, Status nvarchar(64));");
        ServiceProvider Host() => this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddWorkableSystem("races", b => ObligationGraph(b, this.ConnectionString, kind)).BuildServiceProvider();
        await using var parent = Host();
        var store = Store(parent);
        store.YieldNextClaim = true;
        var system = SystemOf(parent);
        await system.Start();
        await using var replacement = Host();
        await using var peer = new PublicationProcess(1, 1, "obligation");
        try
        {
            await peer.Send(this.ConnectionString);
            await peer.Send(kind);
            await peer.Expect("ready");
            var commands = parent.GetRequiredService<IWorkflowCommandDispatcher>();
            var run = await commands.Start("races", "obligations", WorkflowBlockers.Maker,
                new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            Assert.True(run.IsSuccess, run.ErrorMessage);
            await TestEventually.Until(async () => (await ScheduleRow(store)).Steps[0].WorkerIds.Count == 1);
            var id = (await ScheduleRow(store)).Steps[0].WorkerIds.Single();
            await peer.Send(id.Value.ToString());
            await peer.Expect("held");
            if (kind == "failed")
                await TestEventually.Until(async () => await Scalar<int>(db,
                    "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition='Failed';") == 1);
            if (kind == "external")
                Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery WHERE RecoveryJson LIKE '%reconcile%';"));
            await peer.Kill();
            var cancelled = await commands.Execute("races", run.RunId!.Value, WorkflowRunAction.Cancel, WorkflowBlockers.Maker);
            Assert.True(cancelled.IsSuccess, cancelled.ErrorMessage);
            await TestEventually.Until(async () => (await ScheduleRow(store)).Status == WorkflowRunStatus.Canceled);
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(second,-1,SYSDATETIMEOFFSET());");
            var next = SystemOf(replacement);
            await next.Start();
            await TestEventually.Until(async () => (await next.Query.Worker(id))?.State == WorkerState.Canceled,
                "Expected a canceled worker after reclaim.", timeout: TimeSpan.FromSeconds(4));
            var snapshot = (await next.Query.Worker(id))!;
            Assert.False((await next.Workers.Execute(snapshot.Version, WorkAction.Start)).IsAccepted);
            if (kind == "external") Assert.NotNull(snapshot.CheckpointAt);
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(0, await ExecutingSlots(db));
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
            var history = await next.Workers.ApprovalHistory(id);
            if (kind is "external" or "approval")
            {
                var audit = Assert.Single(history);
                Assert.Equal("Withdrawn", audit.Decision);
                Assert.NotNull(audit.RetainUntil);
                if (kind == "external") Assert.Contains("destination", audit.Request.Details);
            }
            else Assert.Empty(history);
            Assert.Equal(kind == "approval" ? 0 : 1, await Scalar<int>(db,
                "SELECT COUNT(*) FROM dbo.Obligations WHERE WorkerId=@id AND Status='outstanding';", new SqlParameter("@id", id.Value)));
        }
        finally
        {
            await peer.Kill();
            if (SystemOf(replacement).State == WorkSystemState.Started) await SystemOf(replacement).Stop();
            await system.Stop();
        }
    }
}
