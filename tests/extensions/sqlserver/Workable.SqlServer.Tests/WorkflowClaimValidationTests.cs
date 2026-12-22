using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Fact]
    public async Task RestartingSameInstanceRenewsOnlyCurrentWorkersAndReclaimsInterruptedWork()
    {
        await using var db = await this.OpenConnection();
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<WorkerId, int>();
        var system = this.CreateSystem("restart", async (context, _, token) =>
        {
            if (calls.AddOrUpdate(context.WorkerId, 1, (_, count) => count + 1) == 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return WorkExecutionResult.Success();
        }, c => c.QueueDurably());
        async Task<DateTimeOffset> Expiry(WorkerId id)
        {
            await using var query = db.CreateCommand();
            query.CommandText = "SELECT LeaseExpiresAt FROM workable.WorkQueueEntries WHERE WorkerId=@id;";
            query.Parameters.Add(new SqlParameter("@id", id.Value));
            return Assert.IsType<DateTimeOffset>(await query.ExecuteScalarAsync());
        }

        await system.Start();
        var original = RequiredWorkerId(await system.Queue.Enqueue("restart", WorkInput.Empty));
        await TestEventually.Until(() => calls.ContainsKey(original));
        await system.Stop();
        var deadline = await Expiry(original);
        await system.Start();
        try
        {
            Assert.Null(await system.Query.Worker(original));
            var current = RequiredWorkerId(await system.Queue.Enqueue("restart", WorkInput.Empty));
            await TestEventually.Until(() => calls.ContainsKey(current));
            var initial = await Expiry(current);
            await TestEventually.Until(async () => await Expiry(current) > initial,
                timeout: TimeSpan.FromSeconds(25), pollInterval: TimeSpan.FromMilliseconds(100));
            Assert.Equal(deadline, await Expiry(original));
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(second,-1,SYSDATETIMEOFFSET()) WHERE WorkerId=@id;",
                new SqlParameter("@id", original.Value));
            system.Queue.NotifyDurableWorkAvailable();
            await WaitForWorkerState(system, original, WorkerState.Completed);
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 1);
            Assert.Equal(current.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM workable.WorkQueueEntries;"));
            Assert.Equal(2, calls[original]);
            Assert.Equal(1, calls[current]);
        }
        finally
        {
            await system.Stop();
        }
    }

    [Fact]
    public async Task ShutdownDuringClaimLeavesUnmaterializedChildForReplacement()
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var claim = new ScheduleGate();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumeStop = new ManualResetEventSlim();
        var lateExecutions = 0;

        ServiceProvider Host(string host) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b =>
            {
                TransactionGraph(b, this.ConnectionString, host: host, output: true, beforeCompletion: _ =>
                {
                    if (host == "stopping") Interlocked.Increment(ref lateExecutions);
                    return Task.CompletedTask;
                });
                b.AddWork(WorkDefinition.Create("hold-stop"), async (_, _, token) =>
                {
                    // Interruption callbacks run synchronously after Stop snapshots the workers.
                    token.Register(() =>
                    {
                        interrupting.TrySetResult();
                        resumeStop.Wait(TimeSpan.FromSeconds(15));
                    });
                    running.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return WorkExecutionResult.Success();
                });
            }).BuildServiceProvider();

        await using var source = Host("replacement");
        await using var stopping = Host("stopping");
        var peer = SystemOf(stopping);
        var parent = SystemOf(source);
        Store(source).YieldNextClaim = Store(stopping).YieldNextClaim = true;
        await peer.Start();
        await parent.Start();
        try
        {
            var id = await StartCharge(source);
            await peer.Queue.Enqueue("hold-stop", WorkInput.Empty);
            await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Store(stopping).AfterScopedRead = _ =>
            {
                Store(stopping).AfterScopedRead = null;
                return claim.Hold();
            };
            Store(stopping).YieldNextClaim = false;
            peer.Queue.NotifyDurableWorkAvailable();
            await claim.Entered;
            var stop = Task.Run(async () => await peer.Stop());
            try
            {
                await interrupting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                claim.Release();
                await TestEventually.Until(() => Task.FromResult(peer.Diagnostics.Durability.ClaimedEntryCount == 1));
                Assert.Null(await peer.Query.Worker(id));
            }
            finally
            {
                resumeStop.Set();
                await stop;
            }

            Assert.Equal(0, lateExecutions);
            Assert.Empty((await ScheduleRow(Store(source))).ChildReceipts);
            Assert.Equal(id.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM workable.WorkQueueEntries;"));
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(second,-1,SYSDATETIMEOFFSET());");
            Store(source).YieldNextClaim = false;
            parent.Queue.NotifyDurableWorkAvailable();
            await AssertChargeCompleted(source, db, id, output: true);
        }
        finally
        {
            claim.Release();
            resumeStop.Set();
            if (peer.State == WorkSystemState.Started) await peer.Stop();
            await parent.Stop();
        }
    }


    [Theory]
    [InlineData("expired")]
    [InlineData("late-reply")]
    [InlineData("committed")]
    [InlineData("mismatch")]
    [InlineData("cancel")]
    public async Task DelayedWorkflowClaimCannotStartAfterItsAuthorityChanges(string change)
    {
        await using var db = await this.OpenConnection();
        await Execute(db, ExecutionLedger);
        var delayed = new ScheduleGate();
        var calls = 0;
        ServiceProvider Host(string host) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b =>
            {
                TransactionGraph(b, this.ConnectionString, host: host, output: host != "upgrade",
                    beforeCompletion: _ =>
                    {
                        if (host == "slow") Interlocked.Increment(ref calls);
                        return Task.CompletedTask;
                    });
                b.AddWork(WorkDefinition.Create("probe"), (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    c => c.QueueDurably());
            }).BuildServiceProvider();
        await using var source = Host("source");
        await using var slow = Host("slow");
        await using var upgrade = Host("upgrade");
        var parent = SystemOf(source);
        var peer = SystemOf(slow);
        Store(source).YieldNextClaim = Store(slow).YieldNextClaim = Store(upgrade).YieldNextClaim = true;
        await peer.Start();
        await parent.Start();
        try
        {
            var id = await StartCharge(source);
            var run = await ScheduleRow(Store(source));
            Store(slow).AfterScopedRead = _ =>
            {
                Store(slow).AfterScopedRead = null;
                return delayed.Hold();
            };
            Store(slow).YieldNextClaim = false;
            peer.Queue.NotifyDurableWorkAvailable();
            await delayed.Entered;
            Assert.Null(await peer.Query.Worker(id));
            if (change == "cancel")
            {
                var action = await source.GetRequiredService<IWorkflowCommandDispatcher>()
                    .Execute("races", run.RunId, WorkflowRunAction.Cancel, WorkflowBlockers.Maker);
                Assert.True(action.IsSuccess);
                await TestEventually.Until(async () => (await ScheduleRow(Store(source))).Status == WorkflowRunStatus.Canceled);
            }
            else if (change == "late-reply")
            {
                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Store(slow).BeforeValidation = async _ =>
                {
                    await using var control = await this.OpenConnection();
                    await Execute(control, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(millisecond,750,SYSDATETIMEOFFSET()) WHERE WorkerId=@id;",
                        new SqlParameter("@id", id.Value));
                };
                Store(slow).AfterValidation = async rows =>
                {
                    if (!rows.ContainsKey(id)) return;
                    held.TrySetResult();
                    await using var control = await this.OpenConnection();
                    await TestEventually.Until(async () => await Scalar<int>(control,
                        "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE LeaseExpiresAt > SYSDATETIMEOFFSET();") == 0);
                };
                delayed.Release();
                await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitForWorkerState(peer, id, WorkerState.Interrupted);
                Store(slow).YieldNextClaim = true;
                Assert.Equal(0, calls);
                Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
                return;
            }
            else if (change == "mismatch")
            {
                await SystemOf(upgrade).Start();
                Assert.Equal(WorkflowRunStatus.Failed, (await ScheduleRow(Store(source))).Status);
            }
            else
            {
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(second,-1,SYSDATETIMEOFFSET());");
                if (change == "committed")
                {
                    Store(source).YieldNextClaim = false;
                    parent.Queue.NotifyDurableWorkAvailable();
                    await AssertChargeCompleted(source, db, id, output: true);
                    Store(source).YieldNextClaim = true;
                }
                else
                {
                    var owner = new WorkableSqlServerQueueDurabilityStore(new()
                    {
                        ConnectionString = this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = false,
                    });
                    var replacement = Assert.Single(await ClaimReady(owner, "replacement", 1, "races"));
                    Assert.Equal(id, replacement.Lease.WorkerId);
                }
            }
            var probe = RequiredWorkerId(await peer.Queue.Enqueue("probe", WorkInput.Empty));
            delayed.Release();
            peer.Queue.NotifyDurableWorkAvailable();
            await WaitForWorkerState(peer, probe, WorkerState.Completed);
            if (await peer.Query.Worker(id) is not null)
                await TestEventually.Until(async () => (await peer.Query.Worker(id))?.State is
                    WorkerState.Interrupted or WorkerState.Failed or WorkerState.Completed or WorkerState.Canceled);
            Assert.Equal(0, calls);
            Assert.Equal(change == "committed" ? 1 : 0,
                await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions WHERE Step='charge';"));
        }
        finally
        {
            delayed.Release();
            foreach (var system in new[] { peer, parent, SystemOf(upgrade) })
                if (system.State == WorkSystemState.Started) await system.Stop();
        }
    }

    [Theory]
    [InlineData("batch-timeout")]
    [InlineData("start-timeout")]
    [InlineData("version")]
    [InlineData("replaced")]
    [InlineData("cancel")]
    public async Task WorkflowClaimFanOutRejectsStaleBatchAndReleasesCapacity(string change)
    {
        const int width = 8;
        await using var db = await this.OpenConnection();
        var calls = new System.Collections.Concurrent.ConcurrentQueue<(string Host, WorkerId Id)>();
        var delayed = new ScheduleGate();
        ServiceProvider Host(string host) => this.ScheduleStore(WorkerState.Paused)
            .AddWorkableSystem("races", b =>
            {
                b.RequireAuthorization(false);
                var load = WorkDefinition.Create("load");
                var send = WorkDefinition.Create("send");
                b.AddWork(load, (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
                    WorkOutput.FromValue(Enumerable.Range(0, width).ToArray()))), c => c.QueueDurably());
                b.AddWork(send, (context, _, _) =>
                {
                    calls.Enqueue((host, context.WorkerId));
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1))
                    .EnableCheckpoints().LifecycleVersion(host == "peer" && change == "version" ? 2 : 1)
                    .LimitConcurrency(width, scope: WorkConcurrencyScope.PerDefinition,
                        blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                        limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
                b.AddWork(WorkDefinition.Create("probe"), (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                    c => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1)));
                b.AddWorkflow(WorkflowDefinition.Create("batch", coordination: WorkflowCoordinationConfiguration.Durable), w =>
                {
                    var batch = w.DispatchWork<int[]>("load", load);
                    w.Join("ready").DispatchEach("send", batch, send, x => x);
                    w.Join("done");
                });
            }).BuildServiceProvider();

        await using var source = Host("source");
        await using var peer = Host("peer");
        var writer = SystemOf(source);
        var reader = SystemOf(peer);
        Store(source).YieldToSecondHost = Store(peer).YieldNextClaim = true;
        await reader.Start();
        await writer.Start();
        try
        {
            var commands = source.GetRequiredService<IWorkflowCommandDispatcher>();
            var run = await commands.Start("races", "batch", WorkflowBlockers.Maker,
                new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            await TestEventually.Until(async () => (await ScheduleRow(Store(source))).Steps
                .Any(s => s.Name == "send" && s.WorkerIds.Count == width));
            var expected = (await ScheduleRow(Store(source))).Steps.Single(s => s.Name == "send").WorkerIds;
            var probe = RequiredWorkerId(await writer.Queue.Enqueue("probe", WorkInput.Empty));
            var observed = 0;
            Store(peer).AfterValidation = async rows =>
            {
                Store(peer).AfterValidation = null;
                observed = rows.Count;
                await delayed.Hold();
                if (change == "batch-timeout") throw new TimeoutException("Claim response interrupted.");
                if (change == "start-timeout")
                    Store(peer).BeforeValidation = _ => throw new TimeoutException("Execution check interrupted.");
            };
            Store(peer).YieldNextClaim = false;
            reader.Queue.NotifyDurableWorkAvailable();
            await delayed.Entered;
            Assert.Equal(width, observed);
            Assert.Equal(width, await ExecutingSlots(db));
            Assert.Empty(calls);

            async Task Replace()
            {
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(second,-1,SYSDATETIMEOFFSET()) WHERE WorkerId<>@probe;",
                    new SqlParameter("@probe", probe.Value));
                Store(source).YieldNextClaim = Store(source).YieldToSecondHost = false;
                writer.Queue.NotifyDurableWorkAvailable();
                await TestEventually.Until(async () => (await ScheduleRow(Store(source))).ChildReceipts.Count == width + 1);
            }

            if (change == "replaced") await Replace();
            if (change == "cancel")
            {
                var action = await commands.Execute("races", run.RunId!.Value, WorkflowRunAction.Cancel, WorkflowBlockers.Maker);
                Assert.True(action.IsSuccess);
                await TestEventually.Until(async () => (await ScheduleRow(Store(source))).Status == WorkflowRunStatus.Canceled);
            }
            delayed.Release();
            await WaitForWorkerState(reader, probe, WorkerState.Completed);
            await TestEventually.Until(async () => await ExecutingSlots(db) == 0);
            await reader.Stop();
            Assert.DoesNotContain(calls, c => c.Host == "peer");
            if (change == "cancel")
            {
                Assert.Empty(calls);
                Assert.Equal(WorkflowRunStatus.Canceled, (await ScheduleRow(Store(source))).Status);
                return;
            }
            if (change != "replaced") await Replace();
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(expected.OrderBy(id => id.Value), calls.Select(c => c.Id).OrderBy(id => id.Value));
            Assert.Equal(0, await ExecutingSlots(db));
        }
        finally
        {
            delayed.Release();
            if (reader.State == WorkSystemState.Started) await reader.Stop();
            await writer.Stop();
        }
    }

    [Fact]
    public async Task WorkflowClaimDoesNotWaitOnUnrelatedLockedSiblingOrAdmitReplacedLease()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = false,
        });
        var system = WorkSystemId.New();
        var template = CreateWorkflowRun("default", "parent");
        var workers = Enumerable.Range(0, 4).Select(_ => WorkerId.New()).ToArray();
        var run = template with
        {
            Steps = [template.Steps.Single() with { Kind = WorkflowStepKind.DispatchEach, WorkerIds = workers }],
            ChildReceipts = [], PendingControlAction = null, PendingControlRequestContext = null, RunRevision = 0,
        };
        await store.UpsertWorkflowRun(run);
        foreach (var id in workers)
            await store.Enqueue(CreateNonConcurrentDurableEnqueueRequest(system, id, "send", "sample") with
            {
                WorkflowProvenance = new(run.RunId, run.DefinitionName, "dispatch"),
            });
        var entries = await ClaimReady(store, "peer", workers.Length, "default");
        var claims = entries.Select(e => new WorkflowChildClaim(run.RunId, e.Lease)).ToArray();
        Assert.Equal(workers.Length, claims.Length);
        await using var db = await this.OpenConnection();
        await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseId=N'replaced' WHERE WorkerId=@id;",
            new SqlParameter("@id", claims[2].Lease.WorkerId.Value));
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync();
        await using var hold = db.CreateCommand();
        hold.Transaction = transaction;
        hold.CommandText = "UPDATE workable.WorkQueueEntries WITH (ROWLOCK) SET LeaseId=N'held' WHERE WorkerId=@id;";
        AddParameter(hold, "@id", claims[3].Lease.WorkerId.Value);
        Assert.Equal(1, await hold.ExecuteNonQueryAsync());

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var granted = await store.ReadWorkflowClaims("default", claims[..3], deadline.Token);
        Assert.Equal(2, granted.Count);
        Assert.Same(granted[claims[0].Lease.WorkerId].Run, granted[claims[1].Lease.WorkerId].Run);
        Assert.Empty(await store.ReadWorkflowClaims("other", claims[..3], deadline.Token));

        // Publishing one result must not scan the sibling that another host
        // still holds for cleanup. The lease check must still reject a stale ID.
        var lease = claims[0].Lease;
        var receipt = new WorkflowChildReceipt(lease.WorkerId, "dispatch", "send", WorkerState.Completed,
            DateTimeOffset.UtcNow, [], WorkOutput.FromValue(42));
        var update = granted[lease.WorkerId].Run with { ChildReceipts = [receipt], ReceiptLeases = [lease] };
        await store.UpsertWorkflowRun(update, deadline.Token);
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => store.UpsertWorkflowRun(update with
        {
            RunRevision = update.RunRevision + 1,
            ChildReceipts = [receipt, receipt with { WorkerId = claims[2].Lease.WorkerId }],
            ReceiptLeases = [claims[2].Lease],
        }, deadline.Token));
        await transaction.RollbackAsync();
        var released = await store.ReadWorkflowClaims("default", claims, default);
        Assert.Equal(3, released.Count);
        Assert.DoesNotContain(claims[2].Lease.WorkerId, released.Keys);
        Assert.True(released[claims[3].Lease.WorkerId].IsCurrent);
        var published = Assert.Single(released[lease.WorkerId].Run.ChildReceipts);
        Assert.Equal(lease.WorkerId, published.WorkerId);
        Assert.Equal(42, published.Output!.ToValue<int>());
    }
}
