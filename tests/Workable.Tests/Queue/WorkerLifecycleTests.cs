using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Workable.Tests;

public sealed partial class DurableQueueTests
{
    private static IWorkSystem LifecycleSystem(
        InMemoryDurableQueueStore store,
        Func<IWorkExecutionContext, WorkInput?, CancellationToken, Task<WorkExecutionResult>> execute,
        Action<IWorkConfigurationBuilder> configure)
        => new ServiceCollection()
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create("lifecycle", "Process a synthetic order."),
                execute, options => configure(options.QueueDurably())))
            .BuildServiceProvider()
            .GetRequiredService<IWorkSystemRegistry>().Default;

    private static WorkRequestContext Identity(string id)
        => WorkRequestContext.Create(WorkInvocationChannel.InProcess, new WorkActor(id), isAuthenticated: true);

    [Theory]
    [InlineData(WorkAction.Approve)]
    [InlineData(WorkAction.Reject)]
    [InlineData(WorkAction.Cancel)]
    public async Task LifecycleReviewSurvivesRestartAndRecordsExactlyOneDecision(WorkAction decision)
    {
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.RequireApproval(TimeSpan.FromMinutes(5)).LifecycleVersion(2));
        await system.Start();
        var requester = await system.CreateSession(Identity("maker"));
        var handle = await requester.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var id = RequiredWorkerId(handle);
        await system.WaitForWorkerState(id, WorkerState.Suspended);
        var first = RequiredWorker(await system.Query.Worker(id));
        Assert.True(first.Suspension?.IsApproval);
        Assert.NotNull(first.Suspension!.ExpiresAt);
        Assert.False((await system.Workers.Execute(first.Version, WorkAction.Start)).IsAccepted);
        Assert.False((await requester.Workers.Execute(first.Version, new WorkerActionRequest(WorkAction.Approve, "self"))).IsAccepted);
        await system.Stop();
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, WorkerState.Suspended);
        var restored = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(first.Suspension, restored.Suspension);
        Assert.Equal(0, calls);
        var reviewer = await system.CreateSession(Identity("checker"));
        Assert.False((await reviewer.Workers.Execute(first.Version, WorkAction.Approve)).IsAccepted);
        Assert.False((await reviewer.Workers.Execute(first.Version, new WorkerActionRequest(WorkAction.Resolve, "bypass"))).IsAccepted);
        var command = new WorkerActionRequest(decision, "verified");
        var results = await Task.WhenAll(reviewer.Workers.Execute(first.Version, command), reviewer.Workers.Execute(first.Version, command));
        Assert.Single(results, r => r.IsAccepted);
        await system.WaitForWorkerState(id, decision == WorkAction.Approve ? WorkerState.Completed : WorkerState.Canceled);
        Assert.Equal(decision == WorkAction.Approve ? 1 : 0, calls);
        var audit = Assert.Single(store.Decisions);
        Assert.Equal(audit, Assert.Single(await reviewer.Workers.ApprovalHistory(id)));
        Assert.Equal(audit.DecidedAt.AddDays(1), audit.RetainUntil);
        Assert.Equal(first.Suspension, audit.Request);
        Assert.Equal("checker", audit.Reviewer.Id);
        Assert.Equal("maker", audit.Requester.Id);
        Assert.Equal(2, audit.Policy.Version);
        Assert.Equal(decision == WorkAction.Cancel ? "Withdrawn" : decision.ToString(), audit.Decision);
        await system.Stop();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LifecycleCheckpointAndExternalResponseResumeTogether(bool approval)
    {
        var store = new InMemoryDurableQueueStore();
        var system = LifecycleSystem(store, async (context, _, token) =>
        {
            var progress = context.Checkpoints;
            if (context.Resolution is null)
            {
                await progress.Save(12, token);
                Assert.Equal(12, await progress.Load<int>(token));
                context.Suspend("Continue at row 13?", 13, approval);
                throw new InvalidOperationException("Execution continued despite suspension.");
            }

            Assert.Equal("continue", context.Resolution.Response);
            Assert.Equal(13, await progress.Load<int>(token));
            await progress.Clear(token);
            Assert.Null(await progress.Load<string>(token));
            return WorkExecutionResult.Success();
        }, config => config.EnableCheckpoints().EnableSuspensions());
        await system.Start();
        var requester = await system.CreateSession(Identity("maker"));
        var id = RequiredWorkerId(await requester.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Suspended);
        await system.Stop();
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, WorkerState.Suspended);
        var worker = RequiredWorker(await system.Query.Worker(id));
        Assert.NotNull(worker.CheckpointAt);
        Assert.Equal("Continue at row 13?", worker.Suspension?.Details);
        var reviewer = await system.CreateSession(Identity("checker"));
        var result = await reviewer.Workers.Execute(worker.Version,
            new WorkerActionRequest(approval ? WorkAction.Approve : WorkAction.Resolve, "continue"));
        Assert.True(result.IsAccepted);
        await system.WaitForWorkerState(id, WorkerState.Completed);
        Assert.Equal(approval ? 1 : 0, store.Decisions.Count);
        Assert.Null(store.Recovery[id].Checkpoint);
        await system.Stop();
    }

    [Fact]
    public async Task LifecycleExhaustedApprovalExpiresWithoutExecuting()
    {
        var store = new InMemoryDurableQueueStore();
        var system = LifecycleSystem(store, (_, _, _) => throw new InvalidOperationException(),
            config => config.RequireApproval(TimeSpan.FromMilliseconds(100)));
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Canceled);
        var expired = Assert.Single(store.Decisions);
        Assert.Equal("Expired", expired.Decision);
        Assert.Equal(expired.DecidedAt.AddDays(1), expired.RetainUntil);
        await system.Stop();
    }

    [Fact]
    public void LifecycleOptionsAreDefinitionOwnedAndValidatedTogether()
    {
        var definition = WorkConfiguration.Default with
        {
            Lifecycle = new(Checkpoints: true, RequireApproval: true, Version: 0),
            Recurrence = WorkRecurrenceConfiguration.Every(TimeSpan.FromSeconds(1)),
        };
        Assert.Equal(definition.Lifecycle, definition.MergeRuntimeOptions(WorkConfiguration.Default).Lifecycle);
        var messages = WorkConfigurationValidator.Validate(definition);
        Assert.Contains(messages, m => m.Code == "workable.lifecycle.durability_required");
        Assert.Contains(messages, m => m.Code == "workable.lifecycle.recurring_checkpoint");
        Assert.Contains(messages, m => m.Code == "workable.lifecycle.invalid_policy");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LifecycleRestoresDueTimeAndRemainingAttemptBudget(bool retry, bool? faultAfterCommit = null)
    {
        var fault = faultAfterCommit.HasValue ? new WriteFault(WorkerState.Running, faultAfterCommit.Value) : null;
        var store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (lease, next, committed) => fault?.Observe(lease, next, committed),
        };
        var calls = 0;
        var resumed = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interval = TimeSpan.FromMilliseconds(950);
        var system = LifecycleSystem(store, (context, _, _) =>
        {
            if (retry)
            {
                context.Fail("test.transient", "Try again", transient: true);
            }

            if (Interlocked.Increment(ref calls) == 2)
            {
                resumed.TrySetResult(DateTimeOffset.UtcNow);
            }
            return Task.FromResult(WorkExecutionResult.Success());
        }, config =>
        {
            if (retry)
            {
                config.RetryTransientFailures(1, interval, TimeSpan.Zero);
            }
            else
            {
                config.RecurEvery(interval);
            }
        });
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        var state = retry ? WorkerState.Retrying : WorkerState.Waiting;
        await system.WaitForWorkerState(id, state);
        await system.Stop();
        var before = store.Recovery[id];
        Assert.Equal(state, before.State);
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, state);
        var restored = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(before.DueAt, restored.NextRunAt);
        Assert.Equal(1, calls);
        Assert.True(await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5)) >= before.DueAt);
        if (fault is not null)
        {
            Assert.NotNull(fault.FailedWrite);
            Assert.Equal(fault.FailedWrite, Assert.Single(fault.Writes, write => write.State == WorkerState.Running));
        }
        await system.WaitForWorkerState(id, retry ? WorkerState.Failed : WorkerState.Waiting);
        var final = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(2L, final.LastIterationSequence);
        await system.Workers.Execute(final.Version, WorkAction.Cancel);
        await system.Stop();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleInterruptedManualStartResumesFromLatestCheckpoint(bool? afterCommit)
    {
        var fault = afterCommit.HasValue ? new WriteFault(WorkerState.Running, afterCommit.Value) : null;
        var store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (lease, next, committed) => fault?.Observe(lease, next, committed),
        };
        var attempts = 0;
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = LifecycleSystem(store, async (context, _, token) =>
        {
            Interlocked.Increment(ref attempts);
            if (await context.Checkpoints.Load<int>(token) == 0)
            {
                await context.Checkpoints.Save(91, token);
                saved.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }

            Assert.Equal(91, await context.Checkpoints.Load<int>(token));
            return WorkExecutionResult.Success();
        }, config => config.DoNotStart().EnableCheckpoints());
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Queued);
        var initial = RequiredWorker(await system.Query.Worker(id));
        await system.Workers.Execute(initial.Version, WorkAction.Start);
        await saved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (fault is not null)
        {
            Assert.NotNull(fault.FailedWrite);
        }
        Assert.Equal("91", store.Recovery[id].Checkpoint);
        await system.Stop();
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, WorkerState.Completed);
        Assert.Equal(2, attempts);
        await system.Stop();
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("resolve")]
    public async Task LifecycleMcpActionsUseAuthenticatedSessionAndScopedToolArguments(string action)
    {
        var store = new InMemoryDurableQueueStore();
        await using var provider = new ServiceCollection()
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddWorkableSystem(builder => builder.AddWork(
                WorkDefinition.Create("lifecycle"),
                (context, _, _) =>
                {
                    if (action == "resolve" && context.Resolution is null)
                    {
                        context.Suspend("Choose a value");
                    }

                    return Task.FromResult(WorkExecutionResult.Success());
                }, config =>
                {
                    config.QueueDurably().EnableSuspensions();
                    if (action != "resolve")
                    {
                        config.RequireApproval();
                    }
                }))
            .AddWorkableMcpServer()
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        var router = provider.GetRequiredService<WorkableMcpToolRouter>();
        await system.Start();
        var requester = await system.CreateSession(Identity("maker"));
        var id = RequiredWorkerId(await requester.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Suspended);
        var version = RequiredWorker(await system.Query.Worker(id)).Revision;
        var actor = WorkRequestContext.Create(WorkInvocationChannel.Mcp, new WorkActor("checker"), isAuthenticated: true);
        var tool = "workable_" + action + "_worker";
        Assert.Contains(await router.GetTools(actor), item => item.ToolName == tool);
        var arguments = System.Text.Json.JsonSerializer.SerializeToElement(new { workerId = id.Value, revision = version, description = "reviewed" });
        var result = await router.CallTool(tool, arguments, null, null, actor);
        Assert.False(result.IsError, result.Json);
        await system.WaitForWorkerState(id, action == "reject" ? WorkerState.Canceled : WorkerState.Completed);
        var rows = await router.CallTool("workable_get_approval_history",
            System.Text.Json.JsonSerializer.SerializeToElement(new { workerId = id.Value }), null, null, actor);
        Assert.False(rows.IsError, rows.Json);
        Assert.Equal(action != "resolve", rows.Json.Contains("reviewed", StringComparison.Ordinal));
        await system.Stop();
    }

    [Fact]
    public async Task LifecycleValidatesBoundsAndRevokesFinishedExecutions()
    {
        var store = new InMemoryDurableQueueStore();
        IWorkCheckpoints? escaped = null;
        var system = LifecycleSystem(store, async (context, _, token) =>
        {
            escaped = context.Checkpoints;
            await Assert.ThrowsAsync<InvalidOperationException>(() => escaped.Save(new string('X', 524289), token));
            Assert.Throws<InvalidOperationException>(() => context.Suspend(" "));
            Assert.Throws<InvalidOperationException>(() => context.Suspend(new string('X', 4097)));
            Assert.Throws<InvalidOperationException>(() => context.Suspend("x", expiresAt: DateTimeOffset.UtcNow.AddDays(-1)));
            await escaped.Save(9, token);
            return WorkExecutionResult.Success();
        }, config => config.EnableCheckpoints().EnableSuspensions());
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Completed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => escaped!.Clear());
        Assert.Equal("9", store.Recovery[id].Checkpoint);
        await system.Stop();
    }

    [Theory]
    [InlineData(WorkOperationPermissions.Approve, WorkAction.Approve, WorkAction.Reject)]
    [InlineData(WorkOperationPermissions.Reject, WorkAction.Reject, WorkAction.Approve)]
    [InlineData(WorkOperationPermissions.Resolve, WorkAction.Resolve, WorkAction.Approve)]
    public async Task LifecycleDefinitionGrantsDoNotPermitOtherDecisions(WorkOperationPermissions grant, WorkAction allowed, WorkAction denied)
    {
        var store = new InMemoryDurableQueueStore();
        await using var provider = new ServiceCollection()
            .AddTransportTestAuthorization(["review"])
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddWorkableSystem(builder =>
            {
                builder.RequireAuthorization();
                builder.ConfigureAuthorization(auth => auth.AllowControlSystemToGroups("review"));
                builder.AddWork(WorkDefinition.Create("review"),
                    (context, _, _) =>
                    {
                        if (allowed == WorkAction.Resolve && context.Resolution is null)
                        {
                            context.Suspend("Enter a value");
                        }

                        return Task.FromResult(WorkExecutionResult.Success());
                    },
                    config =>
                    {
                        config.QueueDurably().EnableSuspensions();
                        if (allowed != WorkAction.Resolve)
                        {
                            config.RequireApproval();
                        }
                    },
                    auth => auth.AllowReadToGroups("review")
                        .AllowOperationsToGroups(["review"], WorkOperationPermissions.Queue | grant));
            })
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start(Identity("host"));
        var maker = await system.CreateSession(Identity("maker"));
        var reviewer = await system.CreateSession(Identity("reviewer"));
        var handle = await maker.Queue.Enqueue("review", WorkInput.Empty);
        var pending = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));
        var version = pending.Worker!.Version;
        var unauthorized = await reviewer.Workers.Execute(version, new WorkerActionRequest(denied, "wrong permission"));
        Assert.Equal(WorkActionStatus.Unauthorized, unauthorized.Status);
        var accepted = await reviewer.Workers.Execute(version, new WorkerActionRequest(allowed, "permitted"));
        Assert.True(accepted.IsAccepted);
        Assert.Empty(await reviewer.Workers.ApprovalHistory(version.WorkerId));
        await system.Stop(Identity("host"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LifecycleApprovalUsesEarlierOfPolicyLimitAndRequestedExpiration(int mode)
    {
        var store = new InMemoryDurableQueueStore();
        var requested = mode == 0 ? (DateTimeOffset?)null : DateTimeOffset.UtcNow.AddMinutes(mode == 1 ? 1 : 20);
        var system = LifecycleSystem(store, (context, _, _) =>
        {
            if (context.Resolution?.Response == "first")
            {
                context.Suspend("Confirm second step", requireApproval: true, expiresAt: requested);
            }

            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.RequireApproval(TimeSpan.FromMinutes(5), allowSelfApproval: true).EnableSuspensions());
        await system.Start();
        var actor = await system.CreateSession(Identity("requester"));
        var handle = await actor.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var first = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        var approved = await actor.Workers.Execute(first.Version, new WorkerActionRequest(WorkAction.Approve, "first"));
        Assert.True(approved.IsAccepted);
        var current = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        var pending = Assert.IsType<WorkSuspension>(current.Suspension);
        Assert.Equal(mode == 1 ? requested : pending.RequestedAt.AddMinutes(5), pending.ExpiresAt);
        Assert.NotEqual(first.Suspension!.Id, pending.Id);
        Assert.False((await actor.Workers.Execute(first.Version, new WorkerActionRequest(WorkAction.Approve, "stale"))).IsAccepted);
        await actor.Workers.Execute(current.Version, WorkAction.Cancel);
        Assert.Equal(2, store.Decisions.Count);
        await system.Stop();
    }

    [Fact]
    public async Task LifecycleRejectsUnknownRequestersMissingIdentitiesAndOversizedResponses()
    {
        var store = new InMemoryDurableQueueStore();
        var system = LifecycleSystem(store, (_, _, _) => throw new InvalidOperationException(), c => c.RequireApproval());
        await system.Start();
        var pending = await WaitForCompletion(await system.Queue.Enqueue("lifecycle", WorkInput.Empty), TimeSpan.FromSeconds(5));
        var version = pending.Worker!.Version;
        var approve = new WorkerActionRequest(WorkAction.Approve, "checked");
        var anonymous = await system.CreateSession(WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var missingId = await system.CreateSession(Identity(""));
        var reviewer = await system.CreateSession(Identity("reviewer"));
        foreach (var user in new[] { anonymous, missingId, reviewer })
        {
            Assert.Equal(WorkActionStatus.Unauthorized, (await user.Workers.Execute(version, approve)).Status);
        }

        var oversized = await reviewer.Workers.Execute(version, approve with { Reason = new string('a', 4097) });
        Assert.Equal(WorkActionStatus.Invalid, oversized.Status);
        Assert.Empty(store.Decisions);
        await system.Workers.Execute(version, WorkAction.Cancel);
        await system.Stop();
    }

    [Fact]
    public async Task LifecyclePersistentCapacityAppliesWhenARequestIsReleased()
    {
        var store = new InMemoryDurableQueueStore { CapacityAvailable = false };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = LifecycleSystem(store, (_, _, _) =>
        {
            started.TrySetResult();
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.QueueDurably(TimeSpan.FromSeconds(1)).RequireApproval()
            .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
        await system.Start();
        var maker = await system.CreateSession(Identity("maker"));
        var reviewer = await system.CreateSession(Identity("reviewer"));
        var handle = await maker.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var first = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        await system.Stop();
        store.Requeue(first.Id);
        await system.Start();
        await system.WaitForWorkerState(first.Id, WorkerState.Suspended);
        var approved = await reviewer.Workers.Execute(first.Version, new WorkerActionRequest(WorkAction.Approve, "checked"));
        Assert.True(approved.IsAccepted);
        var blocked = await reviewer.Workers.Execute(approved.Worker!.Version, WorkAction.Start);
        Assert.False(blocked.IsAccepted);
        Assert.False(started.Task.IsCompleted);
        store.CapacityAvailable = true;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await system.WaitForWorkerState(first.Id, WorkerState.Completed);
        await system.Stop();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpgradeChecksCompatibilityBeforeAcceptingLegacyWorkOrFinishingAPause(bool legacyProvider)
    {
        var configuration = WorkConfigurationComposer.Apply(WorkDefinition.Create("upgrade"), null,
            c =>
            {
                c.QueueDurably();
                if (legacyProvider) c.RequireApproval();
                else c.EnableCheckpoints();
            }).Configuration;
        var id = WorkerId.New();
        var lease = new WorkQueueDurabilityLease(id, "host", "lease");
        var record = new WorkerRecord(id,
            new RegisteredWork(WorkDefinition.Create("upgrade", configuration: configuration), _ => throw new InvalidOperationException(), []),
            WorkInput.Empty, WorkerOptions.Default, legacyProvider ? configuration with { Lifecycle = new WorkLifecycleConfiguration() } : configuration,
            Identity("maker"), WorkerState.Queued, false, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var store = new InMemoryDurableQueueStore();
        var saved = new WorkRecovery(1, State: WorkerState.Pausing, Configuration: new WorkerReconfiguration(
            Recurrence: WorkRecurrenceConfiguration.Every(TimeSpan.FromMinutes(5))));
        store.Recovery[id] = saved;

        await Assert.ThrowsAsync<WorkerRecoveryIncompatibleException>(() =>
            record.Recover(legacyProvider ? null : store, lease, default));

        Assert.Equal(WorkerState.Queued, record.State);
        if (!legacyProvider) Assert.Equal(saved, store.Recovery[id]);
    }

    [Fact]
    public async Task LifecycleRefusesMismatchedSchemasAndMissingProgressProviders()
    {
        var policy = new WorkLifecycleConfiguration(Checkpoints: true, Version: 2);
        var configuration = WorkConfigurationComposer.Apply(WorkDefinition.Create("checkpoints"), null,
            config => config.QueueDurably().EnableCheckpoints().LifecycleVersion(2)).Configuration;
        Assert.Equal(policy, configuration.Lifecycle);
        var definition = WorkDefinition.Create("versioned", configuration: configuration);
        var id = WorkerId.New();
        var lease = new WorkQueueDurabilityLease(id, "host", "lease");
        var store = new InMemoryDurableQueueStore();
        WorkerRecord Create(WorkConfiguration config) => new(
            id, new RegisteredWork(definition, _ => throw new InvalidOperationException(), []),
            WorkInput.Empty, WorkerOptions.Default, config, Identity("maker"), WorkerState.Queued,
            false, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var record = Create(configuration);
        await Assert.ThrowsAsync<WorkerRecoveryIncompatibleException>(() => record.Recover(null, lease, default));
        await Assert.ThrowsAsync<WorkerRecoveryIncompatibleException>(() => record.Recover(store, lease, default, new WorkRecovery(1, Version: 1)));
        await Assert.ThrowsAsync<WorkerRecoveryIncompatibleException>(() => Create(WorkConfiguration.Default).Recover(store, lease, default));
        await record.Recover(store, lease, default, new WorkRecovery());
        Assert.Equal(2, record.Recovery.Version);
        await record.PersistProgress(WorkerState.Running, 0, 0, default);
        Assert.Empty(store.Recovery);
        await Assert.ThrowsAsync<WorkerRecoveryIncompatibleException>(() => record.Recover(store, lease, default,
            new WorkRecovery(1, Version: 2, Configuration: new WorkerReconfiguration(Recurrence:
                WorkRecurrenceConfiguration.Every(TimeSpan.FromMinutes(5))))));
        Assert.True(record.WatchDeadline(new WorkRecovery(30)).IsCompleted);
        var request = new WorkSuspension(Guid.NewGuid(), "Expired", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(-1));
        await Assert.ThrowsAsync<OperationCanceledException>(() => record.Suspend(request, null, default));
        await record.Recover(store, lease, default, new WorkRecovery(1, State: WorkerState.Suspended, Suspension: request, Version: 2));
        var result = await record.Decide(new WorkerActionRequest(WorkAction.Approve, "late"), 0, Identity("reviewer"), new WorkApprovalHistoryOptions(), default);
        Assert.Equal(WorkActionStatus.Invalid, result.Status);
        Assert.Empty(store.Decisions);
    }

    [Fact]
    public void LifecycleAttributeAndProgrammaticSettingsCompose()
    {
        var registered = WorkConfigurationComposer.Apply(WorkDefinition.Create("attribute"), typeof(Reviewed), null);
        Assert.Equal(new WorkLifecycleConfiguration(true, true, true, 4), registered.Configuration.Lifecycle);
        Assert.True(registered.Configuration.Coordination.Durability.IsEnabled);
    }

    [WorkQueueDurability(Checkpoints = true, Suspensions = true, RequireApproval = true, LifecycleVersion = 4)]
    private sealed class Reviewed;

    [Fact]
    public async Task LifecycleRestoresReconfiguredRevisionAndHonorsPushAfterRecovery()
    {
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.RecurEvery(TimeSpan.FromHours(1)));
        await system.Start();
        var id = RequiredWorkerId(await system.Queue.Enqueue("lifecycle", WorkInput.Empty));
        await system.WaitForWorkerState(id, WorkerState.Waiting);
        var worker = RequiredWorker(await system.Query.Worker(id));
        var change = await system.Workers.Reconfigure(worker.Version, new WorkerReconfiguration(ProfilingEnabled: true));
        Assert.True(change.IsAccepted);
        await system.Stop();
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, WorkerState.Waiting);
        var restored = RequiredWorker(await system.Query.Worker(id));
        Assert.Equal(change.Worker!.Revision, restored.Revision);
        Assert.True(restored.Options.ProfilingEnabled);
        Assert.Equal(WorkActionStatus.Conflict, (await system.Workers.Execute(worker.Version, WorkAction.Push)).Status);
        Assert.True((await system.Workers.Execute(restored.Version, WorkAction.Push)).IsAccepted);
        await system.WaitForWorkerState(id, WorkerState.Waiting);
        Assert.Equal(2, calls);
        await system.Stop();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3651)]
    public void LifecycleLifetimeBoundsRejectInvalidSettings(int days)
    {
        var messages = WorkConfigurationValidator.Validate(WorkConfiguration.Default with
        {
            Lifecycle = new WorkLifecycleConfiguration(ApprovalLifetime: TimeSpan.FromDays(days)),
        });
        Assert.Contains(messages, message => message.Code == "workable.lifecycle.invalid_policy");
    }

    [Fact]
    public async Task LifecycleUnsupportedStoreRejectsBeforeQueueAdmission()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<IWorkPersistenceStore>(new FailingEnqueueDurableQueueStore(new InvalidOperationException()))
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("requires-review"),
                (_, _, _) => throw new InvalidOperationException(), c => c.QueueDurably().RequireApproval()))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var handle = await system.Queue.Enqueue("requires-review", WorkInput.Empty);
        Assert.False(handle.QueueOutcome.IsAccepted);
        Assert.Contains(handle.QueueOutcome.Messages, message => message.Code == "workable.lifecycle.provider_required");
        Assert.Empty(await system.Workers.ApprovalHistory(WorkerId.New()));
        await system.Stop();
    }

    [Fact]
    public async Task LifecycleAutomaticStartCannotUndoAnAcknowledgedPause()
    {
        var calls = 0;
        var store = new InMemoryDurableQueueStore();
        var system = LifecycleSystem(store, async (_, _, token) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(Timeout.Infinite, token);
            return WorkExecutionResult.Success();
        }, config => config.EnableCheckpoints());
        await system.Start();
        var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var id = RequiredWorkerId(handle);
        await TestEventually.Until(() => Volatile.Read(ref calls) == 1, "Expected start.", timeout: TimeSpan.FromSeconds(5));
        var running = RequiredWorker(await system.Query.Worker(id));
        Assert.True((await system.Workers.Execute(running.Version, WorkAction.Pause)).IsAccepted);
        Assert.Equal(WorkCompletionStatus.Paused, (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Status);
        await system.Stop();
        store.Requeue(id);
        await system.Start();
        await system.WaitForWorkerState(id, WorkerState.Paused);
        var paused = RequiredWorker(await system.Query.Worker(id));
        Assert.False((await system.Workers.Execute(paused.Version, new WorkerActionRequest(WorkAction.Approve, "unrelated"))).IsAccepted);
        Assert.Equal(1, calls);
        await system.Workers.Execute(paused.Version, WorkAction.Cancel);
        await system.Stop();
    }

    [Fact]
    public async Task LifecycleCheckpointIsVisibleOnTransientRetryAndSurvivesFailure()
    {
        var store = new InMemoryDurableQueueStore();
        var calls = 0;
        var system = LifecycleSystem(store, async (context, _, token) =>
        {
            if (++calls == 1)
            {
                await context.Checkpoints.Save("line-2", token);
            }
            else
            {
                Assert.Equal("line-2", await context.Checkpoints.Load<string>(token));
            }

            context.Fail("test.transient", "Retry limit", transient: true);
            return WorkExecutionResult.Success();
        }, c => c.EnableCheckpoints().RetryTransientFailures(1, TimeSpan.FromMilliseconds(10), TimeSpan.Zero));
        await system.Start();
        var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
        var failed = await WaitForCompletion(handle, TimeSpan.FromSeconds(5));
        Assert.Equal(WorkCompletionStatus.Failed, failed.Status);
        Assert.Contains(failed.Worker!.Messages, message => message.Code == "test.transient");
        Assert.NotNull(failed.Worker.CheckpointAt);
        Assert.Equal(2, calls);
        await system.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleMcpChecksDefinitionGrantEvenForSystemOperators(bool explicitGrant)
    {
        var store = new InMemoryDurableQueueStore();
        await using var provider = new ServiceCollection()
            .AddTransportTestAuthorization(["ops"])
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddWorkableSystem(builder =>
            {
                builder.RequireAuthorization();
                builder.ConfigureAuthorization(auth => auth.AllowOperateAllWorkToGroups("ops")
                    .AllowControlSystemToGroups("ops"));
                foreach (var name in new[] { "orders", "returns" })
                {
                    builder.AddWork(WorkDefinition.Create(name), (_, _, _) => Task.FromResult(WorkExecutionResult.Success()),
                        config => config.QueueDurably().RequireApproval(),
                        auth =>
                        {
                            auth.AllowReadToGroups("ops").AllowWorkerActionsToGroups("ops").AllowOperateToKnownAuthenticatedUsers();
                            if (explicitGrant && name == "orders")
                            {
                                auth.AllowOperationsToGroups(["ops"], WorkOperationPermissions.Approve,
                                    rules => rules.WhenWorkerActionsRequire(ctx => ctx.RequestContext.Actor.Id == "checker"));
                            }
                        });
                }
            })
            .AddWorkableMcpServer()
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start(Identity("host"));
        var maker = await system.CreateSession(Identity("maker"));
        var actor = WorkRequestContext.Create(WorkInvocationChannel.Mcp, new WorkActor("checker"), isAuthenticated: true);
        var router = provider.GetRequiredService<WorkableMcpToolRouter>();
        var tools = await router.GetTools(actor);
        const string approve = "workable_approve_worker";
        Assert.Equal(explicitGrant, tools.Any(t => t.ToolName == approve));
        Assert.DoesNotContain(tools, t => t.ToolName is "workable_reject_worker" or "workable_resolve_worker");
        Assert.Contains(tools, t => t.ToolName == "workable_start_worker");
        foreach (var name in new[] { "orders", "returns" })
        {
            var handle = await maker.Queue.Enqueue(name, WorkInput.Empty);
            var pending = (await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5))).Worker!;
            var arguments = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                workerId = pending.Id.Value, revision = pending.Revision, description = "verified",
            });
            if (explicitGrant && name == "orders")
            {
                var denied = await router.CallTool(approve, arguments, null, null, Identity("another-operator"));
                Assert.True(denied.IsError);
                Assert.Empty(store.Decisions);
            }

            var result = await router.CallTool(approve, arguments, null, null, actor);
            var permitted = explicitGrant && name == "orders";
            Assert.Equal(!permitted, result.IsError);
            Assert.Equal(permitted, store.Decisions.Any(d => d.WorkerId == pending.Id));
            if (!permitted)
            {
                Assert.Equal(pending.Suspension, (await maker.Query.Worker(pending.Id))!.Suspension);
                Assert.True((await maker.Workers.Execute(pending.Version, WorkAction.Cancel)).IsAccepted);
            }
        }

        await system.Stop();
    }

    [Fact]
    public async Task LifecycleCriticalProjectionFailureLeavesTheRequestUndecided()
    {
        var store = new InMemoryDurableQueueStore();
        var fail = true;
        await using var provider = new ServiceCollection()
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddSingleton(new WorkQueueDurabilityRuntimeOptions
            {
                ApprovalHistory = new()
                {
                    Project = _ => fail ? throw new BadImageFormatException("Broken projection") : null,
                },
            })
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("orders"),
                (_, _, _) => throw new InvalidOperationException(), config => config.QueueDurably().RequireApproval()))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var maker = await system.CreateSession(Identity("maker"));
        var reviewer = await system.CreateSession(Identity("reviewer"));
        var handle = await maker.Queue.Enqueue("orders", WorkInput.Empty);
        var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        var reject = new WorkerActionRequest(WorkAction.Reject, "private");
        var saved = store.Recovery[pending.Id];
        await Assert.ThrowsAsync<BadImageFormatException>(() => reviewer.Workers.Execute(pending.Version, reject));
        Assert.Empty(store.Decisions);
        Assert.Equal(saved, store.Recovery[pending.Id]);
        await system.WaitForWorkerState(pending.Id, WorkerState.Suspended);

        fail = false;
        Assert.True((await reviewer.Workers.Execute(pending.Version, reject)).IsAccepted);
        Assert.Equal(saved.Suspension!.Id, Assert.Single(store.Decisions).Request.Id);
        await system.Stop();
    }

    [Fact]
    public async Task LifecycleCleanupReportsProviderTimeoutAndLeavesWorkAvailable()
    {
        var timeout = new TimeoutException("Slow provider");
        var store = new InMemoryDurableQueueStore { OnApprovalCleanup = () => throw timeout };
        var logger = new TestLogger();
        await using var provider = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logger))
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("orders"),
                (_, _, _) => Task.FromResult(WorkExecutionResult.Success()), config => config.QueueDurably()))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        await TestEventually.Until(() => logger.Entries.Any(entry => entry.Level == LogLevel.Warning &&
            entry.Exception == timeout && entry.Message.Contains("Approval history cleanup failed")),
            "The provider timeout should be visible to the host.");
        var handle = await system.Queue.Enqueue("orders", WorkInput.Empty);
        Assert.Equal(WorkCompletionStatus.Completed, (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Status);
        await system.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleShutdownCancelsPendingWorkWithWorkerDiagnostics(bool waitingForCapacity)
    {
        var store = new InMemoryDurableQueueStore { CapacityAvailable = false };
        var logger = new TestLogger();
        var calls = 0;
        await using var provider = new ServiceCollection()
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(logger))
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("orders"), (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(WorkExecutionResult.Success());
            }, config => config.QueueDurably(TimeSpan.FromMinutes(1)).RequireApproval(TimeSpan.FromHours(1))
                .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                    limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart)))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var maker = await system.CreateSession(Identity("maker"));
        var handle = await maker.Queue.Enqueue("orders", WorkInput.Empty);
        var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
        if (waitingForCapacity)
        {
            var reviewer = await system.CreateSession(Identity("reviewer"));
            Assert.True((await reviewer.Workers.Execute(pending.Version,
                new WorkerActionRequest(WorkAction.Approve, "private"))).IsAccepted);
            await store.ReservationDenied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        await system.Stop();
        var operation = waitingForCapacity ? "dispatch retry" : "deadline";
        await TestEventually.Until(() => logger.Entries.Any(entry => entry.Level == LogLevel.Debug &&
            entry.Message.Contains(operation) && entry.Message.Contains(pending.Id.ToString()) &&
            !entry.Message.Contains("private")), "Shutdown must identify which pending operation was canceled.");
        Assert.Equal(0, calls);
        Assert.Equal(waitingForCapacity ? 1 : 0, store.Decisions.Count);
        Assert.Equal(waitingForCapacity ? WorkerState.Queued : WorkerState.Suspended, store.Recovery[pending.Id].State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LifecycleProjectionOmissionAndFailureKeepOnlyTrustedDecisionFacts(bool fail)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkApprovalRetention.For(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkApprovalRetention.For(TimeSpan.MaxValue));
        var store = new InMemoryDurableQueueStore();
        await using var provider = new ServiceCollection()
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddSingleton(new WorkQueueDurabilityRuntimeOptions
            {
                ApprovalHistory = new()
                {
                    Retention = fail ? WorkApprovalRetention.Forever : WorkApprovalRetention.For(TimeSpan.FromMinutes(5)),
                    Project = _ => fail ? throw new InvalidOperationException("private") : null,
                },
            })
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("orders"),
                (_, _, _) => throw new InvalidOperationException(), config => config.QueueDurably().RequireApproval()))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var maker = await system.CreateSession(Identity("maker"));
        var handle = await maker.Queue.Enqueue("orders", WorkInput.Empty);
        var pending = (await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5))).Worker!;
        var reviewer = await system.CreateSession(Identity("reviewer"));
        Assert.True((await reviewer.Workers.Execute(pending.Version, new WorkerActionRequest(WorkAction.Reject, "private"))).IsAccepted);
        var row = Assert.Single(store.Decisions);
        Assert.Equal(fail, row.ProjectionFailed);
        Assert.Null(row.InputJson);
        Assert.Null(row.Reason);
        Assert.Equal("[omitted]", row.Request.Details);
        Assert.Equal(fail ? (DateTimeOffset?)null : row.DecidedAt.AddMinutes(5), row.RetainUntil);
        Assert.Equal(row, Assert.Single(await reviewer.Workers.ApprovalHistory(pending.Id)));
        await system.Stop();
    }
}
