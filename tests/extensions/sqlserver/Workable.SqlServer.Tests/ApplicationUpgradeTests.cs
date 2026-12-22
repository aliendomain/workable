using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    private sealed class UpgradeLog : ILoggerFactory, ILogger
    {
        public readonly ConcurrentQueue<string> Errors = new();
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (this.IsEnabled(level)) this.Errors.Enqueue(format(state, error));
        }
        public void Dispose() { }
    }

    private sealed record ImportProgress(int Offset);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeBatchRecoversCompatibleWorkersAndPreservesIncompatibleCheckpoints(bool retained)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        var log = new UpgradeLog();
        var executed = new ConcurrentQueue<(string Host, WorkerId Id, int Offset)>();
        string[] names = ["changed-policy", "changed-version", "compatible"];
        ServiceProvider Host(string host)
        {
            var services = this.ScheduleStore(WorkerState.Paused, autoDeploy: false);
            services.AddSingleton<ILoggerFactory>(log);
            return services.AddWorkableSystem("races", builder =>
            {
                builder.RequireAuthorization(false);
                foreach (var name in names)
                {
                    builder.AddWork(WorkDefinition.Create(name), async (context, _, token) =>
                    {
                        if (host == "writer")
                        {
                            await context.Checkpoints.Save(new ImportProgress(42), token);
                            if (retained) return WorkExecutionResult.Failure([WorkMessage.Error("source", "Stopped at the cursor.")]);
                            await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        }
                        var progress = await context.Checkpoints.Load<ImportProgress>(token);
                        executed.Enqueue((host, context.WorkerId, progress!.Offset));
                        return WorkExecutionResult.Success();
                    }, c =>
                    {
                        c.QueueDurably().EnableCheckpoints();
                        if (host == "upgrade" && name == "changed-version") c.LifecycleVersion(2);
                        if (host == "upgrade" && name == "changed-policy") c.RequireApproval();
                    });
                }
            }).BuildServiceProvider();
        }

        await using var writer = Host("writer");
        await using var upgrade = Host("upgrade");
        await using var rollback = Host("rollback");
        var ids = new Dictionary<string, WorkerId>();
        var source = SystemOf(writer);
        await source.Start();
        try
        {
            foreach (var name in names) ids[name] = RequiredWorkerId(await source.Queue.Enqueue(name, WorkInput.Empty));
            await TestEventually.Until(async () => await Scalar<int>(db,
                "SELECT COUNT(*) FROM workable.WorkRecovery WHERE JSON_VALUE(RecoveryJson,'$.checkpoint') IS NOT NULL;") == 3);
            if (retained)
                await TestEventually.Until(async () => await Scalar<int>(db,
                    "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition = 'Failed';") == 3);
        }
        finally { await source.Stop(); }

        // WorkRecovery at 9482bfb0 has exactly the current fields except WriteId.
        // Keep the serialized checkpoint, state, counters and persisted policy from the writer.
        await Execute(db, """
            UPDATE workable.WorkRecovery SET RecoveryJson = JSON_MODIFY(RecoveryJson, '$.writeId', NULL);
            UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());
            """);
        Task<string?> Saved(WorkerId id) => Scalar<string>(db, "SELECT RecoveryJson FROM workable.WorkRecovery WHERE WorkerId=@id;",
            new SqlParameter("@id", id.Value));
        var before = new Dictionary<WorkerId, string>();
        foreach (var id in ids.Values) before[id] = Assert.IsType<string>(await Saved(id));
        Assert.All(before.Values, s => Assert.DoesNotContain("writeId", s));

        async Task Recover(IWorkSystem system, WorkerId id)
        {
            if (retained)
            {
                var failed = Assert.IsType<WorkerSnapshot>(await system.Query.Worker(id));
                Assert.Equal(WorkerState.Failed, failed.State);
                Assert.Equal("source", Assert.Single(failed.Messages).Code);
                Assert.True((await system.Workers.Execute(failed.Version, WorkAction.Start)).IsAccepted);
            }
            await WaitForWorkerState(system, id, WorkerState.Completed);
        }

        Store(upgrade).OrderClaimsByName = true;
        var updated = SystemOf(upgrade);
        await updated.Start();
        try
        {
            await Recover(updated, ids["compatible"]);
            Assert.Equal(("upgrade", ids["compatible"], 42), Assert.Single(executed));
            foreach (var name in names.Take(2))
            {
                var id = ids[name];
                Assert.Null(await updated.Query.Worker(id));
                Assert.Equal(before[id], await Saved(id));
                Assert.Contains(log.Errors, message => message.Contains(name) && message.Contains(id.Value.ToString("D")));
            }
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 2);
        }
        finally { await updated.Stop(); }

        await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
        var restored = SystemOf(rollback);
        await restored.Start();
        try
        {
            foreach (var name in names.Take(2)) await Recover(restored, ids[name]);
            Assert.Equal(3, executed.Count);
            foreach (var name in names.Take(2)) Assert.Contains(("rollback", ids[name], 42), executed);
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
        }
        finally { await restored.Stop(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UpgradeGraphDoesNotExecuteAnotherDefinitionsPendingChildren(bool prestarted, bool originalClaims)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        ServiceProvider Host(string host) => this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddWorkableSystem("races", b =>
            {
                TransactionGraph(b, this.ConnectionString, output: host != "upgrade", host: host);
                b.AddWork(WorkDefinition.Create("z-tail"), (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    c => c.QueueDurably());
            }).BuildServiceProvider();

        await using var original = Host("original");
        await using var upgrade = Host("upgrade");
        await using var rollback = Host("rollback");
        Store(upgrade).OrderClaimsByName = true;
        Store(upgrade).YieldNextClaim = Store(original).YieldNextClaim = Store(original).YieldToSecondHost = true;
        var changed = SystemOf(upgrade);
        var writer = SystemOf(original);
        if (prestarted) await changed.Start();
        await writer.Start();
        try
        {
            var charge = await StartCharge(original);
            Store(original).YieldNextClaim = false;
            writer.Queue.NotifyDurableWorkAvailable();
            await TestEventually.Until(async () => (await ScheduleRow(Store(original))).Steps.Single(s => s.Name == "send").WorkerIds.Count == 2);
            var tail = RequiredWorkerId(await writer.Queue.Enqueue("z-tail", WorkInput.Empty));
            if (!originalClaims) await writer.Stop();
            var saved = await ScheduleRow(Store(original));
            var children = saved.Steps.Single(s => s.Name == "send").WorkerIds;
            Assert.Equal(charge, Assert.Single(saved.ChildReceipts).WorkerId);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));

            Store(upgrade).YieldNextClaim = originalClaims;
            if (!prestarted) await changed.Start();
            var claimant = originalClaims ? writer : changed;
            if (originalClaims) Store(original).YieldNextClaim = false;
            claimant.Queue.NotifyDurableWorkAvailable();
            await WaitForWorkerState(claimant, tail, WorkerState.Completed);
            foreach (var child in children) Assert.Null(await claimant.Query.Worker(child));
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            var current = await ScheduleRow(Store(original));
            Assert.Equal(saved.DefinitionFingerprint, current.DefinitionFingerprint);
            Assert.Equal(saved.ChildReceipts.Single().Output, Assert.Single(current.ChildReceipts).Output);
            Assert.Equal(children, current.Steps.Single(s => s.Name == "send").WorkerIds);
            if (prestarted) Assert.Equal(saved.RunRevision, current.RunRevision);
            else
            {
                Assert.Equal(WorkflowRunStatus.Failed, current.Status);
                Assert.Contains(current.Messages, m => m.Code == "workable.workflow.definition_mismatch");
            }
            if (originalClaims) await writer.Stop();
            await changed.Stop();
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            await SystemOf(rollback).Start();
            if (prestarted)
            {
                await AssertChargeCompleted(rollback, db, charge, output: true);
                Assert.Equal(2, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Host='rollback';"));
            }
            else
            {
                Assert.Equal(WorkflowRunStatus.Failed, (await ScheduleRow(Store(original))).Status);
                Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
                foreach (var child in children) Assert.Null(await SystemOf(rollback).Query.Worker(child));
            }
        }
        finally
        {
            foreach (var p in new[] { original, upgrade, rollback })
                if (SystemOf(p).State == WorkSystemState.Started) await SystemOf(p).Stop();
        }
    }

    private sealed class UpgradeReviewGroups : IWorkAuthorizationGroupProvider
    {
        public ValueTask<IReadOnlySet<string>> GetGroups(WorkActor actor, string? systemName, CancellationToken token)
            => ValueTask.FromResult<IReadOnlySet<string>>(actor.Id switch
            {
                "maker" => new HashSet<string> { "operators", "blue", "green" },
                "blue" or "green" => new HashSet<string> { "operators", actor.Id },
                "workable.sqlserver.tests" => new HashSet<string> { "operators" },
                _ => new HashSet<string>(),
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeApprovalRequiresCurrentGrantAndOriginalSeparationOfDuties(bool rollback)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        var executed = new ConcurrentQueue<(WorkerId, string)>();
        ServiceProvider Host(string reviewer) => this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddSingleton<IWorkAuthorizationGroupProvider, UpgradeReviewGroups>()
            .AddWorkableSystem("races", b =>
            {
                b.RequireAuthorization();
                b.ConfigureAuthorization(a => a.SystemAdministrators("operators").AllowControlSystemToGroups("operators")
                    .AllowOperateAllWorkToGroups("operators").AllowReadAllWorkToGroups("operators"));
                b.AddWork(WorkDefinition.Create("publish"), (context, _, _) =>
                {
                    executed.Enqueue((context.WorkerId, context.Resolution!.Actor.Id!));
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably().RequireApproval(TimeSpan.FromHours(1)),
                    auth => auth.AllowOperationsToGroups([reviewer], WorkOperationPermissions.Approve));
            }).BuildServiceProvider();
        await using var blue = Host("blue");
        await using var green = Host("green");
        var current = SystemOf(blue);
        await current.Start();
        try
        {
            var maker = await current.CreateSession(Reviewer("maker"));
            var handle = await maker.Queue.Enqueue("publish", WorkInput.Empty);
            var pending = (await WaitForCompletion(handle)).Worker!;
            var request = pending.Suspension!.Id;
            var approve = new WorkerActionRequest(WorkAction.Approve, "checked");
            async Task ChangeHost(IWorkSystem next, string denied)
            {
                await current.Stop();
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
                current = next;
                await current.Start();
                foreach (var actor in new[] { denied, "maker" })
                {
                    var session = await current.CreateSession(Reviewer(actor));
                    var worker = (await session.Query.Worker(pending.Id))!;
                    Assert.Equal(pending.Version, worker.Version);
                    Assert.Equal(request, worker.Suspension!.Id);
                    Assert.Equal(WorkActionStatus.Unauthorized, (await session.Workers.Execute(pending.Version, approve)).Status);
                }
                Assert.Empty(executed);
                Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkApprovalHistory;"));
            }

            await ChangeHost(SystemOf(green), "blue");
            if (rollback) await ChangeHost(SystemOf(blue), "green");
            var allowed = rollback ? "blue" : "green";
            var reviewer = await current.CreateSession(Reviewer(allowed));
            Assert.True((await reviewer.Workers.Execute(pending.Version, approve)).IsAccepted);
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal((pending.Id, allowed), Assert.Single(executed));
            var audit = Assert.Single(await reviewer.Workers.ApprovalHistory(pending.Id));
            Assert.Equal(request, audit.Request.Id);
            Assert.Equal("maker", audit.Requester.Id);
            Assert.Equal(allowed, audit.Reviewer.Id);
        }
        finally { await current.Stop(); }
    }

    [Fact]
    public async Task UpgradeGraphRejectsAnOldExecutorsOpenBusinessTransaction()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var inserted = new ScheduleGate();
        var conflict = new TaskCompletionSource<WorkflowPersistenceConflictException>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<WorkExecutionResult> Finish(IWorkExecutionContext context, SqlConnection connection,
            SqlTransaction transaction, WorkExecutionResult result, CancellationToken token)
        {
            await inserted.Hold();
            try
            {
                await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, result, token);
                await transaction.CommitAsync(token);
                return result;
            }
            catch (WorkflowPersistenceConflictException error)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                conflict.TrySetResult(error);
                throw;
            }
        }
        ServiceProvider Host(string host) => this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddWorkableSystem("races", b => TransactionGraph(b, this.ConnectionString, output: host != "upgrade", host: host,
                finish: host == "old" ? Finish : null)).BuildServiceProvider();
        await using var parent = Host("parent");
        await using var peer = Host("old");
        await using var changed = Host("upgrade");
        Store(parent).YieldNextClaim = Store(peer).YieldNextClaim = Store(peer).YieldToSecondHost = true;
        await SystemOf(peer).Start();
        await SystemOf(parent).Start();
        try
        {
            var id = await StartCharge(parent);
            await SystemOf(parent).Stop();
            Store(peer).YieldNextClaim = false;
            SystemOf(peer).Queue.NotifyDurableWorkAvailable();
            await inserted.Entered;
            await SystemOf(changed).Start();
            var rejected = await ScheduleRow(Store(parent));
            Assert.Equal(WorkflowRunStatus.Failed, rejected.Status);
            Assert.Contains(rejected.Messages, m => m.Code == "workable.workflow.definition_mismatch");
            inserted.Release();
            await conflict.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForWorkerState(SystemOf(peer), id, WorkerState.Failed);
            await TestEventually.Until(async () => await Scalar<int>(db,
                "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition='Failed';") == 1);
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            Assert.Equal(id.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM workable.WorkQueueEntries;"));
            Assert.Empty((await ScheduleRow(Store(parent))).ChildReceipts);
            await SystemOf(peer).Stop();
            await SystemOf(changed).Stop();
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET());");
            await SystemOf(changed).Start();
            Assert.Null(await SystemOf(changed).Query.Worker(id));
            Assert.Equal(rejected.RunRevision, (await ScheduleRow(Store(parent))).RunRevision);
        }
        finally
        {
            inserted.Release();
            foreach (var p in new[] { parent, peer, changed })
                if (SystemOf(p).State == WorkSystemState.Started) await SystemOf(p).Stop();
        }
    }
}
