using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    private static void PublicationGraph(IWorkSystemBuilder builder, int width, string mode,
        Func<IWorkExecutionContext, WorkInput?, CancellationToken, Task<WorkExecutionResult>> execute)
    {
        builder.RequireAuthorization(false);
        var source = WorkDefinition.Create("batch");
        var publish = WorkDefinition.Create("publish");
        var notify = WorkDefinition.Create("notify");
        var ordinary = mode is "ordinary" or "lost-reply" or "recover";
        var mixed = mode == "mixed";
        builder.AddWork(source, (_, _, _) => Task.FromResult(WorkExecutionResult.Success(
            WorkOutput.FromValue(Enumerable.Range(0, mixed ? width / 2 : width).ToArray()))), c => c.QueueDurably());
        void Register(WorkDefinition work, bool transactional)
            => builder.AddWork(work, (context, input, token) => execute(context, input, token), c =>
            {
                c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(2))
                    .LimitConcurrency(width, scope: WorkConcurrencyScope.PerDefinition,
                        blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                        limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
                if (transactional) c.CompleteDurably();
            });
        Register(publish, !ordinary);
        if (mixed) Register(notify, false);
        builder.AddWorkflow(WorkflowDefinition.Create("publication", coordination: WorkflowCoordinationConfiguration.Durable), w =>
        {
            var batch = w.DispatchWork<int[]>("batch", source);
            w.Join("ready");
            w.DispatchEach("publish", batch, publish, x => x);
            if (mixed) w.DispatchEach("notify", batch, notify, x => x);
            w.Join("done");
        });
    }

    private sealed record PeerOutcome(int Calls, int Completed, int Canceled, int Interrupted, int Failed,
        int Conflicts, int Lost, int OtherErrors);

    // Start before dispatch so each host can only advance its own children.
    private static async Task<int> PublicationPeer(int width, int count, string mode)
    {
        var connectionString = (await Console.In.ReadLineAsync())!;
        var services = new ServiceCollection().AddWorkableSqlServerDurableQueue(connectionString, SchemaName);
        var factory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)factory(sp), WorkerState.Paused, true));
        services.AddSingleton(new WorkQueueDurabilityRuntimeOptions { ClaimBatchSize = mode == "recover" ? count + 1 : count });
        var ids = new ConcurrentQueue<WorkerId>();
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var special = mode is "before" or "after" or "cancel" or "pending" or "cancel-loss";
        var plain = mode is "ordinary" or "lost-reply" or "recover";
        var arrivals = 0;
        var errors = new ConcurrentQueue<string>();

        async Task<WorkExecutionResult> ExecuteChild(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
        {
            ids.Enqueue(context.WorkerId);
            var index = Interlocked.Increment(ref arrivals);
            if (index == count) all.TrySetResult();
            await publish.Task.WaitAsync(token);
            if (special && index > 1) await remaining.Task.WaitAsync(token);
            var item = input!.ToValue<int>() + (context.Definition.Name == "notify" ? width / 2 : 0);
            var result = WorkExecutionResult.Success(WorkOutput.FromValue(item));
            try
            {
                await using var db = new SqlConnection(connectionString);
                await db.OpenAsync(token);
                await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(token);
                await using var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT dbo.Publication VALUES (@id,@item,@host)";
                AddParameter(command, "@id", context.WorkerId.Value);
                AddParameter(command, "@item", item);
                AddParameter(command, "@host", Environment.ProcessId);
                await command.ExecuteNonQueryAsync(token);
                if (!plain && context.Definition.Name == "publish")
                    await context.CompleteDurablyWithSqlServerTransaction(db, transaction, result, token);
                if (mode == "before")
                {
                    first.TrySetResult();
                    await remaining.Task.WaitAsync(token);
                }
                await transaction.CommitAsync(token);
                if (special) first.TrySetResult();
                if (mode == "after") await remaining.Task.WaitAsync(token);
                return result;
            }
            catch (Exception e)
            {
                errors.Enqueue(e is SqlException sql ? $"SQL {sql.Number}" : e.GetType().Name);
                throw;
            }
        }

        await using var host = services.AddWorkableSystem("races", b => PublicationGraph(b, width, mode, ExecuteChild))
            .BuildServiceProvider();
        var system = SystemOf(host);
        var store = Store(host);
        store.YieldNextClaim = store.YieldToSecondHost = true;
        if (plain)
            store.WorkflowWriteBoundary = (row, committed) =>
            {
                if (committed != (mode == "lost-reply")) return Task.CompletedTask;
                first.TrySetResult();
                return remaining.Task;
            };
        await system.Start();
        Console.WriteLine("ready");
        while (await Console.In.ReadLineAsync() is { } instruction)
        {
            switch (instruction)
            {
                case "claim":
                    store.YieldNextClaim = false;
                    system.Queue.NotifyDurableWorkAvailable();
                    await all.Task.WaitAsync(TimeSpan.FromSeconds(25));
                    Console.WriteLine("entered " + string.Join(",", ids.Select(i => i.Value)));
                    break;
                case "prepare":
                    publish.TrySetResult();
                    await first.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    Console.WriteLine("prepared");
                    break;
                case "release":
                    publish.TrySetResult();
                    remaining.TrySetResult();
                    break;
                case "settle":
                    await TestEventually.Until(async () =>
                    {
                        foreach (var id in ids)
                            if ((await system.Query.Worker(id))?.State is not
                                (WorkerState.Completed or WorkerState.Failed or WorkerState.Interrupted or WorkerState.Canceled))
                                return false;
                        return true;
                    }, timeout: TimeSpan.FromSeconds(15));
                    var states = new List<WorkerState>();
                    foreach (var id in ids) states.Add((await system.Query.Worker(id))!.State);
                    var conflicts = errors.Count(e => e == nameof(WorkflowPersistenceConflictException));
                    var lost = errors.Count(e => e == nameof(WorkQueueDurabilityLeaseLostException));
                    var outcome = new PeerOutcome(arrivals, states.Count(s => s == WorkerState.Completed),
                        states.Count(s => s == WorkerState.Canceled), states.Count(s => s == WorkerState.Interrupted),
                        states.Count(s => s == WorkerState.Failed), conflicts, lost, errors.Count - conflicts - lost);
                    Console.WriteLine("settled " + JsonSerializer.Serialize(outcome));
                    break;
                case "stop":
                    await system.Stop();
                    return 0;
            }
        }
        return 1;
    }

    private sealed class PublicationProcess : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Task<string> errors;
        public int Id => this.process.Id;
        public Guid[] Workers { get; private set; } = [];

        public PublicationProcess(int width, int count, string mode)
        {
            this.process = Process.Start(new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { typeof(WorkableSqlServerPersistenceTests).Assembly.Location, "--publication-peer",
                    width.ToString(), count.ToString(), mode },
            })!;
            this.errors = this.process.StandardError.ReadToEndAsync();
        }

        public Task Send(string line) => this.process.StandardInput.WriteLineAsync(line);
        public async Task<string> Expect(string prefix)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (await this.process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..];
            throw new InvalidOperationException($"Process {this.Id} exited before {prefix}. {await this.errors}");
        }

        public async Task Claim()
        {
            await this.Send("claim");
            this.Workers = (await this.Expect("entered ")).Split(',').Select(Guid.Parse).ToArray();
        }

        public async Task Kill()
        {
            if (!this.process.HasExited) this.process.Kill();
            await this.process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!this.process.HasExited)
                {
                    await this.Send("stop");
                    await this.process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(this.process.ExitCode == 0, await this.errors);
                }
            }
            finally
            {
                await this.Kill();
                this.process.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("ordinary", 96, 4)]
    [InlineData("transaction", 96, 3)]
    [InlineData("ordinary", 32, 4)]
    [InlineData("lost-reply", 32, 4)]
    [InlineData("transaction", 32, 4)]
    [InlineData("before", 32, 4)]
    [InlineData("after", 32, 4)]
    [InlineData("replace", 32, 4)]
    [InlineData("cancel", 32, 4)]
    [InlineData("pending", 32, 4)]
    [InlineData("cancel-loss", 32, 4)]
    [InlineData("mixed", 64, 4)]
    public async Task IndependentProcessesPublishSiblingReceipts(string mode, int width, int owners)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var db = await this.OpenConnection();
        // Deliberately allow duplicates so a uniqueness constraint cannot mask a replay.
        await Execute(db, "CREATE TABLE dbo.Publication (WorkerId uniqueidentifier, Item int, Host int);");
        await using var source = this.ScheduleStore(WorkerState.Paused, autoDeploy: false)
            .AddWorkableSystem("races", b => PublicationGraph(b, width, mode,
                (_, _, _) => throw new InvalidOperationException("The parent cannot execute remote children.")))
            .BuildServiceProvider();
        var store = Store(source);
        store.YieldToSecondHost = true;
        var system = SystemOf(source);
        await system.Start();
        var replace = mode is "replace" or "before" or "after" or "lost-reply";
        var peers = new List<PublicationProcess>();
        var watch = new Stopwatch();
        var pending = new ScheduleGate();
        var observedCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WorkflowCommandResult>? cancel = null;
        Task<int> QueueSize() => Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;");
        Task<int> Effects() => Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Publication;");
        async Task Expire(PublicationProcess peer)
        {
            foreach (var id in peer.Workers)
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt=DATEADD(second,-1,SYSDATETIMEOFFSET()) WHERE WorkerId=@id;",
                    new SqlParameter("@id", id));
        }
        try
        {
            for (var n = 0; n < owners + (replace ? 1 : 0); n++)
            {
                var count = width / owners - (n == owners && mode is "after" or "lost-reply" ? 1 : 0);
                var role = n == 0 ? mode : mode switch
                {
                    "ordinary" or "mixed" => mode,
                    "lost-reply" => n == owners ? "recover" : "ordinary",
                    _ => "transaction",
                };
                var peer = new PublicationProcess(width, count, role);
                peers.Add(peer);
                await peer.Send(this.ConnectionString);
            }
            await Task.WhenAll(peers.Select(p => p.Expect("ready")));
            Assert.Equal(peers.Count, peers.Select(p => p.Id).Distinct().Count());
            var commands = source.GetRequiredService<IWorkflowCommandDispatcher>();
            var run = await commands.Start("races", "publication", WorkflowBlockers.Maker,
                new WorkflowCommandOptions(WorkDispatchCompletion.ReturnAfterAccepted));
            await TestEventually.Until(async () => (await ScheduleRow(store)).Steps.Last().Status == WorkflowStepRunStatus.Running &&
                await QueueSize() == width, timeout: TimeSpan.FromSeconds(15));
            Assert.True(run.IsSuccess, run.ErrorMessage);
            var expected = (await ScheduleRow(store)).Steps.Where(s => s.Name is "publish" or "notify")
                .SelectMany(s => s.WorkerIds).ToArray();
            Assert.Equal(width, expected.Length);
            var original = peers.Take(owners).ToList();
            // Partition using real provider claims. Hold every executor until all owners have their share.
            foreach (var peer in original) await peer.Claim();
            Assert.Equal(expected.Select(i => i.Value).Order(), original.SelectMany(p => p.Workers).Order());
            Assert.Equal(width, await ExecutingSlots(db));
            Assert.Equal(0, await Effects());
            var leader = original[0];
            if (mode is "ordinary" or "before" or "after" or "cancel" or "pending" or "cancel-loss" or "lost-reply")
            {
                var prepare = mode == "ordinary" ? original : [leader];
                await Task.WhenAll(prepare.Select(p => p.Send("prepare")));
                await Task.WhenAll(prepare.Select(p => p.Expect("prepared")));
            }
            var active = peers.ToList();
            if (mode == "lost-reply") await TestEventually.Until(async () => await Effects() == width / owners);
            if (mode is "before" or "after" or "lost-reply")
            {
                await leader.Kill();
                active.Remove(leader);
            }
            if (replace)
            {
                var committed = mode is "after" or "lost-reply" ? 1 : 0;
                Assert.Equal(mode == "lost-reply" ? width / owners : committed, await Effects());
                var prior = (await ScheduleRow(store)).ChildReceipts;
                Assert.Equal(1 + committed, prior.Count);
                await Expire(leader);
                await peers.Last().Claim();
                Assert.Equal(leader.Workers.Length - committed, peers.Last().Workers.Length);
                Assert.All(peers.Last().Workers, id => Assert.Contains(id, leader.Workers));
                if (committed == 1)
                    Assert.DoesNotContain(prior.Single(r => r.StepName == "publish").WorkerId.Value, peers.Last().Workers);
                await TestEventually.Until(async () => await ExecutingSlots(db) == width - committed);
            }
            var canceled = mode is "cancel" or "pending" or "cancel-loss";
            if (canceled)
            {
                Assert.Equal(1, await Effects());
                Assert.Equal(2, (await ScheduleRow(store)).ChildReceipts.Count);
                if (mode == "pending")
                    store.WorkflowWriteBoundary = (row, committed) =>
                        committed && row.PendingControlAction == "Cancel" ? pending.Hold() : Task.CompletedTask;
                cancel = commands.Execute("races", run.RunId!.Value, WorkflowRunAction.Cancel, WorkflowBlockers.Maker);
                if (mode == "pending")
                {
                    await pending.Entered;
                    Assert.Equal("Cancel", (await ScheduleRow(store)).PendingControlAction);
                    store.AfterScopedRead = row =>
                    {
                        if (row.PendingControlAction == "Cancel") observedCleanup.TrySetResult();
                        return Task.CompletedTask;
                    };
                }
                else
                {
                    Assert.True((await cancel).IsSuccess);
                    await TestEventually.Until(async () => (await ScheduleRow(store)).Status == WorkflowRunStatus.Canceled);
                }
            }

            if (mode == "cancel-loss")
            {
                await leader.Kill();
                active.Remove(leader);
                await Expire(leader);
                // The parent is now the replacement. Keep draining even if SQL
                // returns the expired siblings across several claim batches.
                store.ClaimOne = true;
                store.YieldToSecondHost = false;
                store.YieldNextClaim = false;
                system.Queue.NotifyDurableWorkAvailable();
            }

            watch.Start();
            await Task.WhenAll(active.Select(p => p.Send("release")));
            await Task.WhenAll(active.Select(p => p.Send("settle")));
            var results = await Task.WhenAll(active.Select(p => p.Expect("settled ")));
            var outcomes = results.Select(s => JsonSerializer.Deserialize<PeerOutcome>(s)!).ToArray();
            this.output.WriteLine($"worker states after {watch.Elapsed.TotalMilliseconds:F2}ms, {string.Join(" | ", results)}");
            if (mode == "pending")
            {
                // Let the parent observe remote cleanup while its accepted
                // cancellation is still waiting for acknowledgment.
                await TestEventually.Until(async () => await QueueSize() == 0);
                await observedCleanup.Task.WaitAsync(TimeSpan.FromSeconds(5));
                pending.Release();
                Assert.True((await cancel!).IsSuccess);
            }
            var status = canceled ? WorkflowRunStatus.Canceled : WorkflowRunStatus.Completed;
            var total = canceled ? 1 : width;
            var rejected = mode == "replace" ? width / owners : 0;
            Assert.Equal(0, outcomes.Sum(o => o.OtherErrors + o.Failed));
            Assert.Equal(total - (mode is "after" or "lost-reply" or "cancel-loss" ? 1 : 0), outcomes.Sum(o => o.Completed));
            var canceledInProcess = mode == "cancel-loss" ? width - width / owners : width - total;
            Assert.Equal(canceledInProcess, outcomes.Sum(o => o.Canceled));
            Assert.Equal(canceledInProcess, outcomes.Sum(o => o.Conflicts));
            Assert.Equal(rejected, outcomes.Sum(o => o.Interrupted));
            Assert.Equal(rejected, outcomes.Sum(o => o.Lost));
            Assert.Equal(active.Sum(p => p.Workers.Length), outcomes.Sum(o => o.Calls));
            await TestEventually.Until(async () => (await ScheduleRow(store)).Status == status &&
                await QueueSize() == 0, timeout: TimeSpan.FromSeconds(canceled ? 4 : 22));
            watch.Stop();
            var saved = await ScheduleRow(store);
            Assert.Equal(run.RunId, saved.RunId);
            await TestEventually.Until(() => WorkflowStatus(system, saved.RunId) == status.ToString());
            Assert.Equal(0, await ExecutingSlots(db));
            var receipts = saved.ChildReceipts.Where(r => (r.StepName is "publish" or "notify") && r.State == WorkerState.Completed).ToArray();
            Assert.Equal(total, receipts.Length);
            Assert.Equal(total, receipts.Select(r => r.WorkerId).Distinct().Count());
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT WorkerId, Item, Host FROM dbo.Publication;";
            var ledger = new List<(Guid Worker, int Item, int Host)>();
            await using (var rows = await command.ExecuteReaderAsync())
            {
                while (await rows.ReadAsync()) ledger.Add((rows.GetGuid(0), rows.GetInt32(1), rows.GetInt32(2)));
            }
            Assert.Equal(total, ledger.Select(e => e.Worker).Distinct().Count());
            Assert.Equal(total, ledger.Select(e => e.Item).Distinct().Count());
            foreach (var receipt in receipts)
            {
                var id = receipt.WorkerId.Value;
                var index = Array.IndexOf(expected, receipt.WorkerId);
                Assert.InRange(index, 0, width - 1);
                Assert.Equal(index, receipt.Output!.ToValue<int>());
                var effects = ledger.Where(e => e.Worker == id).ToArray();
                // Ordinary effects can replay after a crash. Only the seven
                // children without a committed receipt should execute twice.
                var replay = mode == "lost-reply" && peers.Last().Workers.Contains(id);
                Assert.Equal(replay ? 2 : 1, effects.Length);
                Assert.All(effects, e => Assert.Equal(index, e.Item));
                Assert.Equal(effects.Length, effects.Select(e => e.Host).Distinct().Count());
                if (replace && peers.Last().Workers.Contains(id))
                    Assert.Contains(effects, e => e.Host == peers.Last().Id);
                else
                    Assert.Contains(effects, e => e.Host == original.Single(p => p.Workers.Contains(id)).Id);
            }
            this.output.WriteLine($"publication {mode} width={width} processes={peers.Count} release-to-settled={watch.Elapsed.TotalMilliseconds:F2}ms");
        }
        catch
        {
            var saved = await ScheduleRow(store);
            this.output.WriteLine($"recovery rows={await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;")}");
            this.output.WriteLine($"failed={await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition = 'Failed';")}");
            this.output.WriteLine($"status={saved.Status} receipts={saved.ChildReceipts.Count} effects={await Effects()} rows={await QueueSize()} slots={await ExecutingSlots(db)}");
            throw;
        }
        finally
        {
            pending.Release();
            try { await Task.WhenAll(peers.Select(p => p.DisposeAsync().AsTask())); }
            finally { await system.Stop(); }
        }
    }
}
