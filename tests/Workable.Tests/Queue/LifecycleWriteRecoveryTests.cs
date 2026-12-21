using Microsoft.Extensions.DependencyInjection;

namespace Workable.Tests;

public sealed partial class DurableQueueTests
{
    private sealed class WriteFault(WorkerState state, bool afterCommit)
    {
        public WorkRecovery? FailedWrite { get; private set; }
        public System.Collections.Concurrent.ConcurrentQueue<WorkRecovery> Writes { get; } = new();

        public void Observe(WorkQueueDurabilityLease lease, WorkRecovery next, bool committed)
        {
            if (committed)
            {
                this.Writes.Enqueue(next);
            }

            if (next.State == state && afterCommit == committed && this.FailedWrite is null)
            {
                this.FailedWrite = next;
                throw new WorkPersistenceStoreUnavailableException("Synthetic write failure", new TimeoutException());
            }
        }
    }

    [Theory]
    [InlineData(WorkerState.Retrying, false)]
    [InlineData(WorkerState.Retrying, true)]
    [InlineData(WorkerState.Waiting, false)]
    [InlineData(WorkerState.Waiting, true)]
    [InlineData(WorkerState.Running, false)]
    [InlineData(WorkerState.Running, true)]
    public async Task BoundaryWriteRecoversWithoutReplayingAnAttempt(WorkerState target, bool committed)
    {
        var fault = new WriteFault(target, committed);
        var store = new InMemoryDurableQueueStore { OnLifecycleWrite = fault.Observe };
        var retry = target != WorkerState.Waiting;
        var interval = TimeSpan.FromMilliseconds(350);
        var resumed = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var system = LifecycleSystem(store, (context, _, _) =>
        {
            var count = Interlocked.Increment(ref calls);
            if (count == 1 && retry)
            {
                context.Fail("retry", "Transient", transient: true);
            }
            if (count == 2)
            {
                resumed.TrySetResult(DateTimeOffset.UtcNow);
                if (!retry)
                {
                    context.Fail("stop", "Stop recurring");
                }
            }

            return Task.FromResult(WorkExecutionResult.Success());
        }, config =>
        {
            config.LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
            if (retry)
            {
                config.RetryTransientFailures(1, interval, TimeSpan.Zero);
            }
            else
            {
                config.UseRecurrence(WorkRecurrenceConfiguration.Every(interval) with { ContinueAfterFailure = false });
            }
        });

        await system.Start();
        try
        {
            var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
            var completion = await WaitForCompletion(handle, TimeSpan.FromSeconds(5));
            Assert.Equal(retry ? WorkCompletionStatus.Completed : WorkCompletionStatus.Failed, completion.Status);
            Assert.Equal(2, calls);
            Assert.NotNull(fault.FailedWrite);
            var delayed = Assert.Single(fault.Writes, w => w.State == (retry ? WorkerState.Retrying : WorkerState.Waiting));
            Assert.True(await resumed.Task >= delayed.DueAt);
            Assert.Equal(retry ? 1 : 0, delayed.Retry);
            var running = Assert.Single(fault.Writes, w => w.State == WorkerState.Running);
            Assert.Equal(delayed.Retry, running.Retry);
            Assert.Equal(delayed.Generation + 1, running.Generation);
            Assert.Equal(fault.FailedWrite, target == WorkerState.Running ? running : delayed);

            if (retry)
            {
                var following = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
                Assert.Equal(WorkCompletionStatus.Completed, (await WaitForCompletion(following, TimeSpan.FromSeconds(5))).Status);
                Assert.Equal(3, calls);
            }
        }
        finally
        {
            await system.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiryWriteRecoversOnceWithoutExecutingOrExposingInput(bool committed)
    {
        var fault = new WriteFault(WorkerState.Canceled, committed);
        var store = new InMemoryDurableQueueStore { OnLifecycleWrite = fault.Observe };
        var calls = 0;
        var projections = 0;
        var reads = 0;
        store.OnLifecycleRead = () =>
        {
            if (fault.FailedWrite is not null && ++reads == 1)
            {
                throw new TimeoutException("Synthetic reconciliation failure");
            }
        };
        await using var provider = new ServiceCollection()
            .AddSingleton<IWorkPersistenceStore>(store)
            .AddSingleton(new WorkQueueDurabilityRuntimeOptions
            {
                ApprovalHistory = new()
                {
                    Project = _ => { projections++; return null; },
                },
            })
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("gated"),
                (_, _, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, config => config.QueueDurably().RequireApproval(TimeSpan.FromMilliseconds(250))))
            .BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        try
        {
            var maker = await system.CreateSession(Identity("maker"));
            var handle = await maker.Queue.Enqueue("gated", WorkInput.Empty);
            var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(5))).Worker!;
            await TestEventually.Until(async () => (await system.Query.Worker(pending.Id))?.State == WorkerState.Canceled,
                "Expected automatic expiry after storage recovered.", timeout: TimeSpan.FromSeconds(3));
            Assert.Equal(0, calls);
            Assert.Equal(1, projections);
            Assert.True(reads >= 2);
            Assert.NotNull(fault.FailedWrite);
            var audit = Assert.Single(await maker.Workers.ApprovalHistory(pending.Id));
            Assert.Equal("Expired", audit.Decision);
            Assert.Equal(pending.Suspension!.Id, audit.Request.Id);
            Assert.True(audit.DecidedAt >= pending.Suspension.ExpiresAt);
            Assert.Null(audit.InputJson);
            Assert.Equal("[omitted]", audit.Request.Details);
            Assert.Equal(fault.FailedWrite, Assert.Single(fault.Writes, w => w.State == WorkerState.Canceled));
        }
        finally
        {
            await system.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public async Task BoundaryWriteLeaseLossInterruptsAndFreesCapacity(bool duringExpiry, bool conflictingWrite = false)
    {
        var rejected = false;
        var calls = 0;
        InMemoryDurableQueueStore store = null!;
        store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (lease, next, committed) =>
            {
                if (committed == conflictingWrite && !rejected && next.State == (duringExpiry ? WorkerState.Canceled : WorkerState.Retrying))
                {
                    rejected = true;
                    if (conflictingWrite)
                    {
                        store.Recovery[lease.WorkerId] = next with { WriteId = Guid.NewGuid() };
                        throw new TimeoutException("A different writer committed this generation");
                    }

                    throw new WorkQueueDurabilityLeaseLostException(lease);
                }
            },
        };
        var system = LifecycleSystem(store, (context, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                context.Fail("retry", "Transient", transient: true);
            }
            return Task.FromResult(WorkExecutionResult.Success());
        }, config =>
        {
            config.LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
            if (duringExpiry)
            {
                config.RequireApproval(TimeSpan.FromMilliseconds(200));
            }
            else
            {
                config.RetryTransientFailures(1, TimeSpan.FromSeconds(1), TimeSpan.Zero);
            }
        });
        await system.Start();
        try
        {
            var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
            var id = RequiredWorkerId(handle);
            await TestEventually.Until(async () => (await system.Query.Worker(id))?.State == WorkerState.Interrupted,
                "Expected fenced worker to release its slot.", timeout: TimeSpan.FromSeconds(3));
            Assert.True(rejected);
            Assert.Empty(store.Decisions);
            Assert.Equal(duringExpiry ? 0 : 1, calls);
            if (!duringExpiry)
            {
                Assert.Equal(WorkCompletionStatus.Interrupted, (await WaitForCompletion(handle, TimeSpan.FromSeconds(3))).Status);
                var second = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
                Assert.Equal(WorkCompletionStatus.Completed, (await WaitForCompletion(second, TimeSpan.FromSeconds(3))).Status);
            }
        }
        finally
        {
            await system.Stop();
        }
    }

    [Fact]
    public async Task BoundaryWriteBackoffStopsWithTheSystem()
    {
        var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (_, next, _) =>
            {
                if (next.State == WorkerState.Retrying)
                {
                    throw new TimeoutException("Synthetic outage");
                }
            },
            OnLifecycleRead = () =>
            {
                if (Volatile.Read(ref calls) > 0)
                {
                    verifying.TrySetResult();
                    throw new TimeoutException("Still unavailable");
                }
            },
        };
        var system = LifecycleSystem(store, (context, _, _) =>
        {
            Interlocked.Increment(ref calls);
            context.Fail("retry", "Transient", transient: true);
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.RetryTransientFailures(1, TimeSpan.FromSeconds(1), TimeSpan.Zero));
        await system.Start();
        var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
        await verifying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var completion = WaitForCompletion(handle, TimeSpan.FromSeconds(5));
        var stopped = await system.Stop().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(stopped.ForceInterruptedWorkers);
        Assert.Equal(WorkCompletionStatus.Interrupted, (await completion).Status);
        Assert.Equal(1, calls);
        Assert.Empty(store.Recovery);
    }

    [Theory]
    [InlineData("checkpoint", false)]
    [InlineData("checkpoint", true)]
    [InlineData("suspend", false)]
    [InlineData("suspend", true)]
    [InlineData("resolve", true)]
    [InlineData("clear", true)]
    public async Task LifecycleWriteAuditPreservesCheckpointAndResolutionAcrossRequeue(string boundary, bool afterCommit)
    {
        WorkRecovery? fault = null;
        var store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (_, next, committed) =>
            {
                var step = next.Checkpoint is null ? "clear" : next.State switch
                {
                    WorkerState.Suspended => "suspend",
                    WorkerState.Queued => "resolve",
                    _ => "checkpoint",
                };
                if (step == boundary && committed == afterCommit && fault is null)
                {
                    fault = next;
                    throw new TimeoutException("Synthetic " + boundary);
                }
            },
        };
        var calls = 0;
        var system = LifecycleSystem(store, async (context, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                await context.Checkpoints.Save(12, token);
                Assert.Equal(12, await context.Checkpoints.Load<int>(token));
                context.Suspend("Continue?", 13);
            }

            Assert.Equal(13, await context.Checkpoints.Load<int>(token));
            Assert.Equal("continue", context.Resolution?.Response);
            await context.Checkpoints.Clear(token);
            Assert.Null(await context.Checkpoints.Load<string>(token));
            return WorkExecutionResult.Success();
        }, config => config.EnableCheckpoints().EnableSuspensions());
        await system.Start();
        try
        {
            var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
            var first = await WaitForCompletion(handle, TimeSpan.FromSeconds(4));
            Assert.Equal(WorkCompletionStatus.Suspended, first.Status);
            var pending = first.Worker!;
            var saved = store.Recovery[pending.Id];
            Assert.Equal(pending.Suspension, saved.Suspension);
            Assert.Equal(pending.Revision, saved.Revision);
            Assert.Equal("13", saved.Checkpoint);
            Assert.Equal(2, saved.Generation);
            await system.Stop();
            store.Requeue(pending.Id);
            await system.Start();
            await system.WaitForWorkerState(pending.Id, WorkerState.Suspended);
            var reviewer = await system.CreateSession(Identity("reviewer"));
            var outcome = await reviewer.Workers.Execute(pending.Version, new WorkerActionRequest(WorkAction.Resolve, "continue"));
            Assert.True(outcome.IsAccepted);
            await TestEventually.Until(async () => (await system.Query.Worker(pending.Id))?.State == WorkerState.Completed,
                "Expected the resumed worker to clear its checkpoint and complete.", timeout: TimeSpan.FromSeconds(3));
            var resumed = store.Recovery[pending.Id];
            Assert.Equal(4, resumed.Generation);
            Assert.Null(resumed.Checkpoint);
            Assert.Null(resumed.CheckpointAt);
            Assert.Equal("continue", resumed.Resolution?.Response);
            Assert.Null(resumed.Suspension);
            Assert.Equal(2, calls);
            Assert.Empty(store.Decisions);
            Assert.NotNull(fault);
        }
        finally
        {
            await system.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleWriteAuditLeaseLossDuringExecutionInterruptsInsteadOfRetainingFailure(bool suspend)
    {
        var store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (lease, _, _) => throw new WorkQueueDurabilityLeaseLostException(lease),
        };
        var calls = 0;
        var system = LifecycleSystem(store, async (context, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                if (suspend)
                {
                    context.Suspend("Continue?", 5);
                }

                await context.Checkpoints.Save(5, token);
            }
            return WorkExecutionResult.Success();
        }, config => config.EnableCheckpoints().EnableSuspensions()
            .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
        await system.Start();
        try
        {
            var first = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
            Assert.Equal(WorkCompletionStatus.Interrupted, (await WaitForCompletion(first, TimeSpan.FromSeconds(4))).Status);
            Assert.Empty(store.Recovery);
            var next = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
            Assert.Equal(WorkCompletionStatus.Completed, (await WaitForCompletion(next, TimeSpan.FromSeconds(4))).Status);
            Assert.Equal(2, calls);
        }
        finally
        {
            await system.Stop();
        }
    }

    [Fact]
    public async Task LifecycleWriteAuditUncommittedApprovalNeedsFreshReview()
    {
        var fault = new WriteFault(WorkerState.Queued, false);
        var store = new InMemoryDurableQueueStore { OnLifecycleWrite = fault.Observe };
        var calls = 0;
        var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.RequireApproval());
        await system.Start();
        try
        {
            var maker = await system.CreateSession(Identity("maker"));
            var reviewer = await system.CreateSession(Identity("checker"));
            var handle = await maker.Queue.Enqueue("lifecycle", WorkInput.Empty);
            var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(4))).Worker!;
            var approve = new WorkerActionRequest(WorkAction.Approve, "checked");
            await Assert.ThrowsAsync<WorkPersistenceStoreUnavailableException>(() => reviewer.Workers.Execute(pending.Version, approve));
            Assert.Empty(store.Decisions);
            Assert.Equal(pending.Suspension, store.Recovery[pending.Id].Suspension);
            Assert.Equal(pending.Version, RequiredWorker(await system.Query.Worker(pending.Id)).Version);
            Assert.False((await maker.Workers.Execute(pending.Version, approve)).IsAccepted);
            var reject = new WorkerActionRequest(WorkAction.Reject, "declined");
            Assert.True((await reviewer.Workers.Execute(pending.Version, reject)).IsAccepted);
            Assert.False((await reviewer.Workers.Execute(pending.Version, approve)).IsAccepted);
            Assert.Equal("Reject", Assert.Single(store.Decisions).Decision);
            Assert.Equal(WorkerState.Canceled, store.Recovery[pending.Id].State);
            Assert.Equal(WorkerState.Canceled, RequiredWorker(await system.Query.Worker(pending.Id)).State);
            Assert.Equal(0, calls);
        }
        finally
        {
            await system.Stop();
        }
    }

    [Theory]
    [InlineData(WorkerState.Suspended, false)]
    [InlineData(WorkerState.Suspended, true)]
    [InlineData(WorkerState.Canceled, true)]
    public async Task LifecycleWriteAuditWithdrawalSurvivesRestart(WorkerState target, bool committed)
    {
        var fault = new WriteFault(target, committed);
        var store = new InMemoryDurableQueueStore { OnLifecycleWrite = fault.Observe };
        var calls = 0;
        var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.RequireApproval());
        await system.Start();
        try
        {
            var maker = await system.CreateSession(Identity("maker"));
            var handle = await maker.Queue.Enqueue("lifecycle", WorkInput.Empty);
            var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(4))).Worker!;
            Assert.Equal(pending.Suspension, store.Recovery[pending.Id].Suspension);
            Assert.True((await maker.Workers.Execute(pending.Version, WorkAction.Cancel)).IsAccepted);
            var canceled = store.Recovery[pending.Id];
            Assert.Equal(WorkerState.Canceled, canceled.State);
            Assert.Equal(2, canceled.Generation);
            Assert.Null(canceled.Suspension);
            Assert.NotNull(fault.FailedWrite);
            await system.Stop();
            store.Requeue(pending.Id);
            await system.Start();
            await system.WaitForWorkerState(pending.Id, WorkerState.Canceled);
            Assert.Equal("Withdrawn", Assert.Single(store.Decisions).Decision);
            Assert.Equal(0, calls);
        }
        finally
        {
            await system.Stop();
        }
    }

    [Fact]
    public async Task UnrelatedLeaseErrorInsideBusinessWorkCannotInterruptThisWorker()
    {
        var store = new InMemoryDurableQueueStore();
        var unrelated = new WorkQueueDurabilityLease(WorkerId.New(), "another-host", "another-lease");
        var system = LifecycleSystem(store, (_, _, _) => throw new WorkQueueDurabilityLeaseLostException(unrelated),
            config => config.EnableCheckpoints());
        await system.Start();
        try
        {
            var handle = await system.Queue.Enqueue("lifecycle", WorkInput.Empty);
            var completion = await WaitForCompletion(handle, TimeSpan.FromSeconds(4));
            Assert.Equal(WorkCompletionStatus.Failed, completion.Status);
            Assert.Equal(WorkerState.Failed, completion.Worker!.State);
        }
        finally
        {
            await system.Stop();
        }
    }

    [Fact]
    public async Task ReconfigurationCannotResumeAWorkerAfterLosingTheLease()
    {
        var store = new InMemoryDurableQueueStore
        {
            OnLifecycleWrite = (lease, next, _) =>
            {
                if (next.Configuration is not null)
                {
                    throw new WorkQueueDurabilityLeaseLostException(lease);
                }
            },
        };
        var calls = 0;
        var system = LifecycleSystem(store, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, config => config.RequireApproval());
        await system.Start();
        try
        {
            var maker = await system.CreateSession(Identity("maker"));
            var reviewer = await system.CreateSession(Identity("reviewer"));
            var handle = await maker.Queue.Enqueue("lifecycle", WorkInput.Empty);
            var pending = (await WaitForCompletion(handle, TimeSpan.FromSeconds(4))).Worker!;
            await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() =>
                system.Workers.Reconfigure(pending.Version, new WorkerReconfiguration(ProfilingEnabled: true)));
            var current = RequiredWorker(await system.Query.Worker(pending.Id));
            Assert.Equal(WorkerState.Interrupted, current.State);
            Assert.False((await reviewer.Workers.Execute(current.Version, new WorkerActionRequest(WorkAction.Approve, "checked"))).IsAccepted);
            Assert.Null(store.Recovery[pending.Id].Configuration);
            Assert.Equal(pending.Suspension, store.Recovery[pending.Id].Suspension);
            Assert.Empty(store.Decisions);
            Assert.Equal(0, calls);
        }
        finally
        {
            await system.Stop();
        }
    }
}
