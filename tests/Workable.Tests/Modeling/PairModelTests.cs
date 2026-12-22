using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;
using static Workable.Tests.Modeling.Command;

namespace Workable.Tests.Modeling;

[Trait("Category", "WorkerLifecycle")]
public sealed class PairModelTests
{
    [Fact]
    public async Task GeneratedPairsShareCapacityAndProtectSubjects()
    {
        var first = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_FIRST_SEED") ?? "0");
        var count = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_SEEDS") ?? "100");
        var length = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_STEPS") ?? "50");
        Assert.True(first >= 0 && count > 0 && length > 0);
        var modes = Enum.GetValues<WorkConcurrencyBlockingMode>();
        for (var i = 0; i < count; i++)
        {
            var seed = checked(first + i);
            var mode = modes[seed % modes.Length];
            await Verify(mode, PairModel.Generate(mode, seed, length), seed);
        }
    }

    [Theory]
    [InlineData(WorkConcurrencyBlockingMode.WhileExecuting)]
    [InlineData(WorkConcurrencyBlockingMode.WhileExecutingOrPaused)]
    [InlineData(WorkConcurrencyBlockingMode.WhileExecutingOrFailed)]
    [InlineData(WorkConcurrencyBlockingMode.WhileExecutingPausedOrFailed)]
    public async Task FailedAndPausedOwnersCompeteWithDeferredWork(WorkConcurrencyBlockingMode mode)
        => await Verify(mode, [
            new(0, QueueAutomatic), new(1, QueueAutomatic), new(0, Pause), new(1, Start), new(0, ObserveCancellation),
            new(0, QueueManual), new(0, Cancel), new(1, QueueAutomatic),
            new(1, Fail), new(1, QueueAutomatic), new(1, Start), new(1, Succeed), new(1, QueueAutomatic),
            new(1, Purge), new(1, QueueAutomatic),
        ]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchingADeferredWorkerToManualAndBackCanStillMakeProgress(bool releaseFirst)
    {
        var release = new PairMove(0, Succeed);
        var enable = new PairMove(1, QueueAutomatic, true);
        await Verify(WorkConcurrencyBlockingMode.WhileExecuting, [
            new(0, QueueAutomatic), new(1, QueueAutomatic), new(1, QueueManual, true),
            releaseFirst ? release : enable, releaseFirst ? enable : release, new(1, Succeed),
        ]);
    }

    [Fact]
    public async Task FailureAndCancellationCleanupHoldDifferentReservations()
        => await Verify(WorkConcurrencyBlockingMode.WhileExecuting, [
            new(0, QueueAutomatic), new(1, QueueAutomatic), new(0, Fail), new(0, Start),
            new(0, QueueAutomatic), new(1, Cancel), new(1, QueueAutomatic), new(0, Start),
            new(1, ObserveCancellation), new(0, Start), new(1, QueueAutomatic), new(0, Succeed), new(1, Succeed),
        ]);

    private static async Task Verify(WorkConcurrencyBlockingMode mode, PairMove[] moves, int? seed = null)
    {
        var failure = await Replay(mode, moves);
        if (failure is null)
        {
            return;
        }

        var prefix = moves[..(failure.Index + 1)];
        var reduced = prefix;
        if (failure.Error is not TimeoutException)
        {
            for (var size = prefix.Length / 2; size > 0; size /= 2)
            {
                for (var i = 0; i + size < reduced.Length;)
                {
                    PairMove[] shorter = [.. reduced[..i], .. reduced[(i + size)..]];
                    var other = await Replay(mode, shorter, shrinking: true);
                    if (other is not null && other.Index == shorter.Length - 1 && other.Check == failure.Check &&
                        other.Error.GetType() == failure.Error.GetType())
                    {
                        reduced = shorter;
                        i = 0;
                    }
                    else
                    {
                        i++;
                    }
                }
            }
        }
        throw new XunitException($"Seed {seed?.ToString() ?? "fixed"}, {mode}, step {failure.Index + 1}, {failure.Check}\n" +
            $"Original [{string.Join(", ", prefix)}]\nReduced [{string.Join(", ", reduced)}]\n{failure.Error}");
    }

    private sealed record Failure(int Index, string Check, Exception Error);

    private static async Task<Failure?> Replay(WorkConcurrencyBlockingMode mode, PairMove[] moves, bool shrinking = false)
    {
        var model = new PairModel(mode);
        var run = new PairRunner();
        var configuration = WorkConfiguration.Default with
        {
            Coordination = new()
            {
                IsEnabled = true, Idempotency = new() { IsEnabled = true },
                Concurrency = new()
                {
                    IsEnabled = true, MaximumCapacity = 1, BlockingMode = mode,
                    OverrideBehavior = WorkConcurrencyOverrideBehavior.Strict,
                    LimitReachedBehavior = WorkConcurrencyLimitReachedBehavior.DeferStart,
                },
            },
        };
        await using var services = new ServiceCollection()
            .AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("pair", configuration: configuration), run.Execute))
            .BuildServiceProvider();
        await using var system = services.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        try
        {
            for (var i = 0; i < moves.Length; i++)
            {
                if (!model.CanIssue(moves[i]))
                {
                    Assert.True(shrinking, $"Invalid model input at step {i + 1}, {moves[i]}.");
                    return null; // Removed setup while shrinking.
                }
                try
                {
                    await run.Apply(system, configuration, model, moves[i]);
                }
                catch (Exception error) when (WorkerLifecycleExceptions.IsNonCritical(error))
                {
                    return new(i, $"{run.Check} (A {model[0].State}, B {model[1].State})", error);
                }
            }
            return null;
        }
        finally
        {
            run.Stop();
        }
    }

    private sealed class PairRunner
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
        private readonly Channel<Attempt> entered = Channel.CreateUnbounded<Attempt>();
        private readonly IWorkerHandle?[] handles = new IWorkerHandle?[2];
        private readonly Task<WorkCompletion>?[] waits = new Task<WorkCompletion>?[2];
        private readonly CancellationTokenSource shutdown = new();
        private int calls;
        private int concurrent;
        private bool overlapped;
        private Attempt? executing;
        public string Check { get; private set; } = "";

        public async Task<WorkExecutionResult> Execute(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
        {
            if (Interlocked.Increment(ref this.concurrent) > 1)
            {
                this.overlapped = true;
            }
            Interlocked.Increment(ref this.calls);
            var attempt = new Attempt(context.WorkerId, token);
            this.entered.Writer.TryWrite(attempt);
            try
            {
                return await attempt.Result.Task.WaitAsync(this.shutdown.Token);
            }
            finally
            {
                Interlocked.Decrement(ref this.concurrent);
            }
        }

        public void Stop()
        {
            this.shutdown.Cancel();
            this.shutdown.Dispose();
        }

        public async Task Apply(IWorkSystem system, WorkConfiguration configuration, PairModel model, PairMove move)
        {
            var (who, command, reconfigure) = move;
            var before = model[who];
            var priorCalls = model[0].Calls + model[1].Calls;
            var (duplicate, status) = model.Apply(move);
            this.Check = "acceptance";
            if (command is QueueManual or QueueAutomatic && !reconfigure)
            {
                var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", who.ToString()));
                var options = command == QueueManual ? WorkerOptionFixtures.DoNotStart(configuration) : null;
                var handle = await system.Queue.Enqueue("pair", input, options).WaitAsync(Timeout);
                Assert.Equal(!duplicate, handle.QueueOutcome.IsAccepted);
                if (duplicate)
                {
                    Assert.Null(handle.WorkerId);
                    Assert.Contains(handle.QueueOutcome.Messages, m => m.Code == "workable.idempotency.duplicate_subject");
                }
                else
                {
                    Assert.NotNull(handle.WorkerId);
                    Assert.NotEqual(this.handles[who]?.WorkerId, handle.WorkerId);
                    Assert.Equal(command == QueueAutomatic && model[who].State == WorkerState.Queued,
                        handle.QueueOutcome.Messages.Any(m => m.Code == "workable.concurrency.start_deferred"));
                    this.handles[who] = handle;
                    this.waits[who] = handle.WaitForCompletion();
                }
            }
            else if (status.HasValue)
            {
                this.Check = "management outcome";
                var version = new WorkerVersion(this.Id(who), before.Revision);
                var outcome = reconfigure
                    ? await system.Workers.Reconfigure(version, new WorkerReconfiguration(Start: command == QueueManual
                        ? WorkStartConfiguration.DoNotStart : WorkStartConfiguration.Default)).WaitAsync(Timeout)
                    : await system.Workers.Execute(version, command switch
                    {
                        Start => WorkAction.Start, Pause => WorkAction.Pause,
                        Cancel => WorkAction.Cancel, Purge => WorkAction.Purge,
                        _ => throw new InvalidOperationException(),
                    }).WaitAsync(Timeout);
                Assert.Equal(status.Value, outcome.Status);
                if (command == Start && outcome.IsAccepted && before.State != WorkerState.Queued)
                {
                    this.waits[who] = this.handles[who]!.WaitForCompletion();
                }
            }
            else
            {
                this.Check = "release";
                Assert.Equal(this.Id(who), this.executing!.Id);
                if (command == ObserveCancellation)
                {
                    Assert.True(this.executing.Result.TrySetCanceled(this.executing.Token));
                }
                else
                {
                    Assert.True(this.executing.Result.TrySetResult(command == Fail
                        ? WorkExecutionResult.Failure([WorkMessage.Error("pair.failed", "Failed")])
                        : WorkExecutionResult.Success()));
                }
            }

            if (before.Pending && !model[who].Pending)
            {
                this.Check = "completion";
                var completion = await this.waits[who]!.WaitAsync(Timeout);
                Assert.Equal(model[who].State, completion.Worker?.State);
                Assert.Equal(this.Id(who), completion.Worker?.Id);
            }

            var calls = model[0].Calls + model[1].Calls;
            if (calls > priorCalls)
            {
                this.Check = "slot handoff";
                this.executing = await this.entered.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            }
            for (var i = 0; i < 2; i++)
            {
                if (this.handles[i] is null)
                {
                    continue;
                }
                this.Check = $"worker {i}";
                var actual = await system.Query.Worker(this.Id(i)).WaitAsync(Timeout);
                Assert.Equal(model[i].State, actual?.State);
                if (actual is null)
                {
                    continue;
                }
                Assert.Equal(model[i].Revision, actual.Revision);
                Assert.Equal(model[i].Sequence, actual.StateSequence);
                Assert.Equal(model.Automatic(i), actual.Configuration.Start.Policy != WorkStartPolicy.DoNotStart);
                if (model[i].Pending)
                {
                    Assert.False(this.waits[i]!.IsCompleted);
                }
                if (model[i].Executing)
                {
                    Assert.Equal(this.Id(i), this.executing!.Id);
                    Assert.Equal(model[i].CleaningUp, this.executing.Token.IsCancellationRequested);
                }
            }
            this.Check = "slot ownership";
            Assert.False(this.overlapped);
            Assert.Equal(calls, Volatile.Read(ref this.calls));
            Assert.Equal(model[0].Executing || model[1].Executing ? 1 : 0, Volatile.Read(ref this.concurrent));
        }

        private WorkerId Id(int i) => this.handles[i]!.WorkerId!.Value;

        private sealed record Attempt(WorkerId Id, CancellationToken Token)
        {
            public TaskCompletionSource<WorkExecutionResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
