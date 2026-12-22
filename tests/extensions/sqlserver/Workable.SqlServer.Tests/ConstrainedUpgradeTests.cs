using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    private const string FairSystem = "upgrade-capacity";

    private static WorkQueueDurabilityEnqueueRequest UpgradeEntry(string subject, WorkConcurrencyScope scope, int version = 2)
        => CapacityEntry(FairSystem, subject) with
        {
            Input = DurableConcurrencyInput(subject),
            Configuration = DurablePersistenceConcurrencyConfiguration(scope: scope, enableIdempotency: false) with
            {
                Lifecycle = new WorkLifecycleConfiguration(Checkpoints: true, Version: version),
            },
        };

    [Theory]
    [InlineData(WorkConcurrencyScope.PerDefinition, false)]
    [InlineData(WorkConcurrencyScope.PerConcurrencyKey, false)]
    [InlineData(WorkConcurrencyScope.PerDefinition, true)]
    [InlineData(WorkConcurrencyScope.PerConcurrencyKey, true)]
    public async Task ConstrainedUpgradeMakesProgressAcrossRepeatedIncompatibleClaims(WorkConcurrencyScope scope, bool retained)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        var calls = new ConcurrentQueue<(int Version, WorkerId Id, int? Offset)>();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new ScheduleGate();
        ServiceProvider Host(int version, bool writer = false) => new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(FairSystem, b =>
            {
                b.RequireAuthorization(false);
                b.AddWork(WorkDefinition.Create("limited"), async (context, _, token) =>
                {
                    if (writer)
                    {
                        await context.Checkpoints.Save(new ImportProgress(42), token);
                        saved.TrySetResult();
                        if (retained) return WorkExecutionResult.Failure([WorkMessage.Error("source", "Review before retry.")]);
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    var cursor = await context.Checkpoints.Load<ImportProgress>(token);
                    calls.Enqueue((version, context.WorkerId, cursor?.Offset));
                    if (version == 2) await hold.Hold(token);
                    return WorkExecutionResult.Success();
                }, c => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1))
                    .EnableCheckpoints().LifecycleVersion(version)
                    .LimitConcurrency(1, scope: scope, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                        limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
            }).BuildServiceProvider();
        await using var writer = Host(1, writer: true);
        var source = SystemOf(writer);
        var store = writer.GetRequiredService<IWorkPersistenceStore>();
        await source.Start();
        WorkerId old;
        try
        {
            old = RequiredWorkerId(await source.Queue.Enqueue("limited", DurableConcurrencyInput("old")));
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (retained) await TestEventually.Until(async () => await Scalar<int>(db,
                "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition='Failed';") == 1);
        }
        finally { await source.Stop(); }

        Task<string?> Recovery() => Scalar<string>(db, "SELECT RecoveryJson FROM workable.WorkRecovery WHERE WorkerId=@id;",
            new SqlParameter("@id", old.Value));
        var original = Assert.IsType<string>(await Recovery());
        await using var rollback = Host(1);
        var originalHost = SystemOf(rollback);
        var leases = new HashSet<string>();
        var expected = new List<WorkerId>();
        for (var round = 0; round < 3; round++)
        {
            var entry = UpgradeEntry($"new-{round}", scope);
            expected.Add(entry.WorkerId);
            await store.Enqueue(entry);
            await ExpireLease(db, "old");
            hold = new ScheduleGate();
            await using var provider = Host(2);
            var current = SystemOf(provider);
            await current.Start();
            try
            {
                var lease = await Scalar<string>(db, "SELECT LeaseId FROM workable.WorkQueueEntries WHERE WorkerId=@id;",
                    new SqlParameter("@id", old.Value));
                Assert.True(leases.Add(Assert.IsType<string>(lease)));
                Assert.Null(await current.Query.Worker(old));
                Assert.Equal(original, await Recovery());
                Assert.NotNull(await current.Query.Worker(entry.WorkerId));
                Assert.Equal(1, await Scalar<int>(db, """
                    SELECT COUNT(*) FROM workable.WorkQueueEntries
                    WHERE WorkerId=@id AND ConcurrencyBucket IS NULL AND LeaseExpiresAt > SYSDATETIMEOFFSET();
                    """, new SqlParameter("@id", old.Value)));
                await hold.Entered;
                Assert.Equal(1, await ExecutingSlots(db));
                Assert.Empty(await ClaimReady(store, "probe", 8, FairSystem));
                if (round == 2)
                {
                    // Rejoin the original application while the newer executor holds the shared slot.
                    await ExpireLease(db, "old");
                    await originalHost.Start();
                    if (retained)
                    {
                        var failed = Assert.IsType<WorkerSnapshot>(await originalHost.Query.Worker(old));
                        var denied = await originalHost.Workers.Execute(failed.Version, WorkAction.Start);
                        Assert.False(denied.IsAccepted);
                        Assert.Contains(denied.Messages, m => m.Code == "workable.concurrency.capacity_reached");
                    }
                    else Assert.Null(await originalHost.Query.Worker(old));
                    Assert.Equal(original, await Recovery());
                    Assert.Equal(1, await ExecutingSlots(db));
                }
                hold.Release();
                await WaitForWorkerState(current, entry.WorkerId, WorkerState.Completed);
                await TestEventually.Until(async () => await ExecutingSlots(db) == 0);
            }
            finally
            {
                hold.Release();
                await current.Stop();
            }
        }
        Assert.Equal(expected, calls.Select(c => c.Id));
        Assert.All(calls, c => { Assert.Equal(2, c.Version); Assert.Null(c.Offset); });
        try
        {
            if (retained)
            {
                var failure = Assert.IsType<WorkerSnapshot>(await originalHost.Query.Worker(old));
                Assert.Equal(WorkerState.Failed, failure.State);
                Assert.Equal("source", Assert.Single(failure.Messages).Code);
                Assert.True((await originalHost.Workers.Execute(failure.Version, WorkAction.Start)).IsAccepted);
            }
            else
            {
                // Cleanup can wake the newer host for another rejected claim before it stops.
                await ExpireLease(db, "old");
                originalHost.Queue.NotifyDurableWorkAvailable();
            }
            await WaitForWorkerState(originalHost, old, WorkerState.Completed);
            Assert.Equal((1, old, (int?)42), calls.Last());
            Assert.Equal(4, calls.Count);
            await TestEventually.Until(async () => await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0);
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
        }
        finally { await originalHost.Stop(); }
    }

    [Fact]
    public async Task ConstrainedUpgradeLateRejectionCannotReleaseAnotherOwnersSlot()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = false,
        });
        var first = UpgradeEntry("old", WorkConcurrencyScope.PerDefinition, 1);
        await store.Enqueue(first);
        var stale = Assert.Single(await ClaimReady(store, "new", 2, FairSystem)).Lease;
        await store.Enqueue(UpgradeEntry("later", WorkConcurrencyScope.PerDefinition));
        await ExpireLease(db, "old");
        await store.ReleaseUnusedReservation(stale, default);
        Assert.Equal(1, await ExecutingSlots(db)); // Even an expired token cannot mutate its row.
        var replacement = Assert.Single(await ClaimReady(store, "old", 2, FairSystem)).Lease;
        Assert.Equal(first.WorkerId, replacement.WorkerId);
        Assert.NotEqual(stale.LeaseId, replacement.LeaseId);
        await store.ReleaseUnusedReservation(stale, default);
        Assert.Equal(1, await ExecutingSlots(db));
        Assert.Empty(await ClaimReady(store, "probe", 2, FairSystem));
        await store.RenewLeases([replacement], TimeSpan.FromMinutes(1));
        await store.DeleteFinal([new(first.WorkerId, replacement)]);
        Assert.NotEqual(first.WorkerId, Assert.Single(await ClaimReady(store, "probe", 2, FairSystem)).Lease.WorkerId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConstrainedUpgradeSkipsIncompatibleChildButPreservesTheParentOutcome(bool peerPrestarted)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        var calls = new ConcurrentQueue<(string Host, WorkerId Id)>();
        var running = new ScheduleGate();
        ServiceProvider Host(string host)
        {
            var services = host == "source"
                ? this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
                : new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName);
            return services.AddWorkableSystem("races", b =>
            {
                b.RequireAuthorization(false);
                var task = WorkDefinition.Create("limited");
                b.AddWork(task, async (context, _, token) =>
                {
                    calls.Enqueue((host, context.WorkerId));
                    if (host == "peer") await running.Hold(token);
                    return WorkExecutionResult.Success();
                }, c => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1))
                    .LimitConcurrency(1, scope: WorkConcurrencyScope.PerConcurrencyKey,
                        blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                        limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
                b.AddWorkflow(WorkflowDefinition.Create("limited-flow", coordination: WorkflowCoordinationConfiguration.Durable),
                    w => w.DispatchWork(host == "peer" ? "changed" : "dispatch", task, DurableConcurrencyInput("child")).Join("done"));
            }).BuildServiceProvider();
        }

        await using var source = Host("source");
        await using var peer = Host("peer");
        await using var original = Host("original");
        var writer = SystemOf(source);
        var upgraded = SystemOf(peer);
        var compatible = SystemOf(original);
        Store(source).YieldNextClaim = true;
        if (peerPrestarted) await upgraded.Start();
        await writer.Start();
        try
        {
            var handle = await source.GetRequiredService<IWorkflowCommandDispatcher>().Start(
                "races", "limited-flow", WorkflowBlockers.Maker, new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            var row = await TestEventually.UntilNotNull(async () =>
            {
                var saved = await ScheduleRow(Store(source));
                return saved.Steps.Any(s => s.Name == "done" && s.Status == WorkflowStepRunStatus.Running) ? saved : null;
            }, "The original graph did not dispatch the child.");
            Assert.Equal(handle.RunId, row.RunId);
            var child = Assert.Single(row.Steps.Single(s => s.Name == "dispatch").WorkerIds);
            var tail = RequiredWorkerId(await writer.Queue.Enqueue("limited", DurableConcurrencyInput("tail")));
            await writer.Stop();
            if (peerPrestarted) upgraded.Queue.NotifyDurableWorkAvailable();
            else await upgraded.Start();
            await running.Entered;
            Assert.Equal(("peer", tail), Assert.Single(calls));
            Assert.Null(await upgraded.Query.Worker(child));
            Assert.Equal(1, await ExecutingSlots(db));
            Assert.Empty((await ScheduleRow(Store(source))).ChildReceipts);

            // The matching host returns while the new executor still occupies the only slot.
            await ExpireLease(db, "child");
            await compatible.Start();
            Assert.Null(await compatible.Query.Worker(child));
            Assert.Single(calls);
            Assert.Equal(1, await ExecutingSlots(db));
            running.Release();
            await WaitForWorkerState(upgraded, tail, WorkerState.Completed);
            await upgraded.Stop();
            await ExpireLease(db, "child");
            compatible.Queue.NotifyDurableWorkAvailable();
            if (peerPrestarted)
            {
                await WaitForWorkerState(compatible, child, WorkerState.Completed);
                await TestEventually.Until(async () => (await ScheduleRow(Store(source))).Status == WorkflowRunStatus.Completed);
                Assert.Equal(child, Assert.Single((await ScheduleRow(Store(source))).ChildReceipts).WorkerId);
                Assert.Equal([("peer", tail), ("original", child)], calls.ToArray());
            }
            else
            {
                var after = RequiredWorkerId(await compatible.Queue.Enqueue("limited", DurableConcurrencyInput("after")));
                await WaitForWorkerState(compatible, after, WorkerState.Completed);
                Assert.Equal([("peer", tail), ("original", after)], calls.ToArray());
                var failed = await ScheduleRow(Store(source));
                Assert.Equal(WorkflowRunStatus.Failed, failed.Status);
                Assert.Contains(failed.Messages, m => m.Code == "workable.workflow.definition_mismatch");
                Assert.Equal(child, Assert.Single(failed.Steps.Single(s => s.Name == "dispatch").WorkerIds));
                Assert.Empty(failed.ChildReceipts);
            }
            await TestEventually.Until(async () => await ExecutingSlots(db) == 0);
        }
        finally
        {
            running.Release();
            foreach (var system in new[] { writer, upgraded, compatible })
                if (system.State == WorkSystemState.Started) await system.Stop();
        }
    }

    [Fact]
    public async Task ConstrainedUpgradeReturnsOnlyTheRejectedKeyEvenWhenTwoKeysShareALeaseId()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = false,
        });
        const WorkConcurrencyScope scope = WorkConcurrencyScope.PerConcurrencyKey;
        var rejected = UpgradeEntry("old", scope, 1);
        var active = UpgradeEntry("active", scope) with
        {
            Input = DurableConcurrencyInput("active").WithConcurrencyKey(new("persistent-concurrency", "other")),
        };
        await store.Enqueue(rejected);
        await store.Enqueue(active);
        var batch = await ClaimReady(store, "new", 8, FairSystem);
        Assert.Equal(2, batch.Count);
        var first = batch.Single(e => e.Lease.WorkerId == rejected.WorkerId).Lease;
        var other = batch.Single(e => e.Lease.WorkerId == active.WorkerId).Lease;
        Assert.Equal(first.LeaseId, other.LeaseId);
        var follower = UpgradeEntry("same-key", scope);
        var blocked = UpgradeEntry("other-key", scope) with { Input = active.Input };
        await store.Enqueue(follower);
        await store.Enqueue(blocked);
        Assert.Empty(await ClaimReady(store, "peer", 8, FairSystem));

        await store.ReleaseUnusedReservation(first, default);
        await store.ReleaseUnusedReservation(first, default);
        Assert.Equal(1, await ExecutingSlots(db));
        var claimed = Assert.Single(await ClaimReady(store, "peer", 8, FairSystem));
        Assert.Equal(follower.WorkerId, claimed.Lease.WorkerId);
        Assert.Equal(2, await ExecutingSlots(db));
        Assert.False(await store.TryReserveExecution(first, default));
        Assert.Empty(await ClaimReady(store, "probe", 8, FairSystem));

        await store.DeleteFinal([new(active.WorkerId, other)]);
        Assert.Equal(blocked.WorkerId, Assert.Single(await ClaimReady(store, "peer", 8, FairSystem)).Lease.WorkerId);
        Assert.Equal(2, await ExecutingSlots(db));
    }
}
